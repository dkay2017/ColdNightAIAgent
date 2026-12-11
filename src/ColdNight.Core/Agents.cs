using System.Text.RegularExpressions;

namespace ColdNight.Core;

// =============================================================================
// Agent 2: Outreach planner  (who/where from street reports; learns from Memory)
// =============================================================================
public sealed record ZoneStat(int Nights, int Reported, int Found)
{
    /// <summary>Smoothed found/reported ratio, clipped so one odd night cannot swing the plan.</summary>
    public double Factor => Nights < 2 ? 1.0 : Math.Clamp((Found + 2.0) / (Reported + 2.0), 0.5, 1.6);
}

public interface IMemoryStore
{
    Task<IReadOnlyDictionary<string, ZoneStat>> GetAsync(CancellationToken ct = default);
    Task RecordAsync(NightOutcome outcome, CancellationToken ct = default);
}

public sealed class InMemoryStore : IMemoryStore
{
    readonly Dictionary<string, ZoneStat> _s = new();
    public Task<IReadOnlyDictionary<string, ZoneStat>> GetAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<string, ZoneStat>>(new Dictionary<string, ZoneStat>(_s));
    public Task RecordAsync(NightOutcome o, CancellationToken ct = default)
    {
        foreach (var z in o.Zones)
        {
            _s.TryGetValue(z.ZoneId, out var cur);
            cur ??= new ZoneStat(0, 0, 0);
            _s[z.ZoneId] = new ZoneStat(cur.Nights + 1, cur.Reported + z.Reported, cur.Found + z.Found);
        }
        return Task.CompletedTask;
    }
}

public static class OutreachPlanner
{
    public const int StopMinutes = 45;
    public const double TravelKmh = 18;

    public static OutreachPlan Plan(NightContext ctx, IReadOnlyDictionary<string, ZoneStat> memory)
    {
        var zones = ctx.Zones.ToDictionary(z => z.Id);
        var ranks = new List<ZoneRank>();
        var insights = new List<string>();
        foreach (var z in ctx.Zones)
        {
            double expected = 0, wConf = 0;
            foreach (var r in ctx.Reports.Where(r => r.Zone == z.Id))
            {
                double fresh = Math.Exp(-r.HoursAgo / 24.0);   // older reports count less
                expected += r.EstimatedPeople * Math.Clamp(r.Confidence, 0, 1) * (0.4 + 0.6 * fresh);
                wConf += r.Confidence;
            }
            memory.TryGetValue(z.Id, out var st);
            double factor = st?.Factor ?? 1.0;
            double expectedAdj = Math.Round(expected * factor, 2);
            if (expected <= 0 && factor <= 1.0) continue;
            string why = $"{expected:0.#} expected from reports";
            if (st is { Nights: >= 2 } && Math.Abs(factor - 1) >= 0.1)
            {
                why += $", x{factor:0.00} memory ({st.Found} found vs {st.Reported} reported over {st.Nights} nights)";
                insights.Add($"{z.Name}: found {st.Found} vs {st.Reported} reported over {st.Nights} nights, so expected people are scaled x{factor:0.00}.");
            }
            ranks.Add(new ZoneRank(z.Id, z.Name, Math.Round(expectedAdj, 2), Math.Round(expected, 2), Math.Round(factor, 2), why));
        }
        ranks = ranks.OrderByDescending(r => r.Score).ThenBy(r => r.ZoneId, StringComparer.Ordinal).ToList();

        // Greedy: highest-scoring zone goes to the team with the most time left that can still fit it.
        var load = ctx.Teams.ToDictionary(t => t.Id, _ => 0.0);
        var last = ctx.Teams.ToDictionary(t => t.Id, _ => (Zone?)null);
        var stops = ctx.Teams.ToDictionary(t => t.Id, _ => new List<OutreachStop>());
        foreach (var r in ranks)
        {
            var z = zones[r.ZoneId];
            Team? best = null; double bestCost = double.MaxValue;
            foreach (var t in ctx.Teams)
            {
                double travel = last[t.Id] is null ? 10 : Geo.Km(last[t.Id]!, z) / TravelKmh * 60;
                double cost = load[t.Id] + travel + StopMinutes;
                if (cost <= t.HoursAvailable * 60 && cost < bestCost) { best = t; bestCost = cost; }
            }
            if (best is null) continue;
            load[best.Id] = bestCost; last[best.Id] = z;
            stops[best.Id].Add(new OutreachStop(z.Id, z.Name, (int)Math.Round(bestCost - StopMinutes)));
        }
        var routes = ctx.Teams.Select(t => new OutreachRoute(t.Id, stops[t.Id])).ToList();
        return new OutreachPlan(ranks, routes, insights);
    }
}

// =============================================================================
// Agent 3: Bed matcher  (shelters, needs, pets, access) - pure deterministic code
// =============================================================================
public static class BedMatcher
{
    public static BedPlan Match(NightContext ctx, TriggerDecision trigger, bool contingencyOpen)
    {
        var zones = ctx.Zones.ToDictionary(z => z.Id);
        var open = ctx.Shelters.Where(s => !s.NeedsApprovalToOpen || contingencyOpen).ToList();
        var free = open.ToDictionary(s => s.Id, s => s.Beds);

        var ordered = ctx.People
            .Select(p => (p, score: Priority.Score(p, trigger)))
            .OrderByDescending(x => x.score).ThenBy(x => x.p.Id, StringComparer.Ordinal).ToList();

        var assigned = new List<Assignment>();
        var unmatched = new List<Unmatched>();
        foreach (var (p, score) in ordered)
        {
            var feasible = open.Where(s => free[s.Id] > 0 && Eligible(p, s)).ToList();
            if (feasible.Count == 0)
            {
                unmatched.Add(new Unmatched(p.Id, score, WhyNot(p, open, free)));
                continue;
            }
            // Spend scarce beds (pet / accessible / women-only) only on people who need them.
            var best = feasible.OrderBy(s =>
                    Geo.Km(zones[p.Zone], zones[s.Zone])
                    + (s.AcceptsPets && !p.HasPet ? 3 : 0)
                    + (s.Accessible && !p.NeedsAccessible ? 3 : 0)
                    + (s.WomenOnly && p.Gender == Gender.Woman ? -10 : 0))   // women-only beds can only ever help women: use them first
                .ThenBy(s => s.Id, StringComparer.Ordinal).First();
            free[best.Id]--;
            assigned.Add(new Assignment(p.Id, best.Id, Geo.Km(zones[p.Zone], zones[best.Zone]), score));
        }
        var opened = ctx.Shelters.Where(s => s.NeedsApprovalToOpen && contingencyOpen).Select(s => s.Id).ToList();
        return new BedPlan(assigned, unmatched, open.Sum(s => s.Beds), assigned.Count, opened);
    }

    public static bool Eligible(RoughSleeper p, Shelter s) =>
        (!p.HasPet || s.AcceptsPets) &&
        (!p.NeedsAccessible || s.Accessible) &&
        (!s.WomenOnly || p.Gender == Gender.Woman);

    static string WhyNot(RoughSleeper p, List<Shelter> open, Dictionary<string, int> free)
    {
        if (open.Sum(s => free[s.Id]) == 0) return "All open beds are taken.";
        var reasons = new List<string>();
        if (p.HasPet && !open.Any(s => s.AcceptsPets && free[s.Id] > 0)) reasons.Add("no pet-friendly bed left");
        if (p.NeedsAccessible && !open.Any(s => s.Accessible && free[s.Id] > 0)) reasons.Add("no accessible bed left");
        return reasons.Count > 0 ? string.Join("; ", reasons) + "." : "No eligible bed left.";
    }
}

// =============================================================================
// Agent 4: Transport and kit
// =============================================================================
public static class TransportPlanner
{
    public const double WalkMaxKm = 1.0;
    public const int LoadMinutes = 10;
    public const double VanKmh = 25;

    public static TransportPlan Plan(NightContext ctx, BedPlan beds)
    {
        var zones = ctx.Zones.ToDictionary(z => z.Id);
        var people = ctx.People.ToDictionary(p => p.Id);
        var shelters = ctx.Shelters.ToDictionary(s => s.Id);
        var transfers = new List<Transfer>();
        var vanClock = ctx.Vans.ToDictionary(v => v.Id, _ => 0);
        int trips = 0;

        var needsVan = new List<(Assignment a, RoughSleeper p, bool access)>();
        foreach (var a in beds.Assignments.OrderByDescending(a => a.Priority).ThenBy(a => a.PersonId, StringComparer.Ordinal))
        {
            var p = people[a.PersonId];
            if (!p.NeedsAccessible && a.DistanceKm <= WalkMaxKm)
                transfers.Add(new Transfer(p.Id, p.Zone, a.ShelterId, a.DistanceKm, TransferMode.Walk, "-", 0));
            else needsVan.Add((a, p, p.NeedsAccessible));
        }

        // Group by shelter, then fill vans. Accessible riders need an accessible van.
        foreach (var grp in needsVan.GroupBy(x => x.a.ShelterId).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var queue = new Queue<(Assignment a, RoughSleeper p, bool access)>(
                grp.OrderByDescending(x => x.access).ThenByDescending(x => x.a.Priority));
            while (queue.Count > 0)
            {
                var van = ctx.Vans.OrderBy(v => vanClock[v.Id]).ThenBy(v => v.Id, StringComparer.Ordinal)
                    .FirstOrDefault(v => queue.Peek().access ? v.Accessible : true);
                if (van is null) { // no accessible van exists: stop rather than invent capacity
                    var skipped = queue.Dequeue();
                    transfers.Add(new Transfer(skipped.p.Id, skipped.p.Zone, skipped.a.ShelterId, skipped.a.DistanceKm, TransferMode.AccessibleVan, "UNASSIGNED", -1));
                    continue;
                }
                var load = new List<(Assignment a, RoughSleeper p, bool access)>();
                while (queue.Count > 0 && load.Count < van.Capacity && (!queue.Peek().access || van.Accessible))
                    load.Add(queue.Dequeue());
                int depart = vanClock[van.Id];
                double maxKm = load.Max(l => l.a.DistanceKm);
                vanClock[van.Id] = depart + LoadMinutes + (int)Math.Ceiling(2 * (maxKm + 1) / VanKmh * 60);
                trips++;
                foreach (var l in load)
                    transfers.Add(new Transfer(l.p.Id, l.p.Zone, l.a.ShelterId, l.a.DistanceKm,
                        l.access ? TransferMode.AccessibleVan : TransferMode.Van, van.Id, depart));
            }
        }

        int unmatched = beds.Unmatched.Count;
        var kit = new KitPlan(
            SleepingBags: unmatched + (int)Math.Ceiling(unmatched * 0.25) + 2,   // spare 25% + 2
            ThermalPacks: unmatched * 2,
            HotDrinkRounds: Math.Max(1, ctx.Teams.Length),
            VanTrips: trips);
        return new TransportPlan(transfers, kit);
    }
}

// =============================================================================
// LLM abstraction + Verifier (every number in an AI-polished message must exist in the facts)
// =============================================================================
public sealed record LlmResult(string Text, int PromptTokens, int CompletionTokens);

public interface ILanguageModel
{
    string Name { get; }
    Task<LlmResult> CompleteAsync(string system, string user, CancellationToken ct = default);
}

/// <summary>Default. No network, no cost. Returns the deterministic template unchanged.</summary>
public sealed class OfflineModel : ILanguageModel
{
    public string Name => "offline-template";
    public Task<LlmResult> CompleteAsync(string system, string user, CancellationToken ct = default)
        => Task.FromResult(new LlmResult(user, 0, 0));
}

public sealed record ModelPricing(double InputPerMillionUsd, double OutputPerMillionUsd)
{
    // Estimate: VERIFY against the Azure OpenAI price sheet before quoting cost per case.
    public static ModelPricing Default => new(0.40, 1.60);   // gpt-4.1-mini list price per 1M tokens (Estimate: verify on the Azure price sheet)
    public double Cost(int pt, int ct) => pt / 1e6 * InputPerMillionUsd + ct / 1e6 * OutputPerMillionUsd;
}

public static class FactVerifier
{
    static readonly Regex Num = new(@"\d+(?:[.,]\d+)?", RegexOptions.Compiled);

    public static HashSet<string> Numbers(string text) =>
        Num.Matches(text).Select(m => Norm(m.Value)).ToHashSet();

    static string Norm(string s) => s.Replace(',', '.').TrimStart('0') is { Length: > 0 } t ? t : "0";

    /// <summary>True when the polished text introduces no number that the facts do not already contain.</summary>
    public static bool Passes(string facts, string polished)
    {
        if (string.IsNullOrWhiteSpace(polished)) return false;
        if (polished.Length > facts.Length * 2 + 80) return false;
        return Numbers(polished).IsSubsetOf(Numbers(facts));
    }
}

// =============================================================================
// Agent 5: Messenger. Templates are the source of truth; the model may only polish wording.
// =============================================================================
/// <summary>Wording polish is optional and must never delay a plan. Messages are polished with limited concurrency (3: Azure OpenAI
/// rejects larger bursts with HTTP 429) inside ONE overall time budget (default 8 s). Anything not finished in time falls back to
/// the plain fact message.</summary>
public sealed class Messenger(ILanguageModel model, TimeSpan? polishBudget = null)
{
    readonly TimeSpan _timeout = polishBudget ?? TimeSpan.FromSeconds(8);
    const int MaxConcurrent = 3;
    const string System =
        "You polish short operational messages for a council winter-night team. " +
        "Keep every fact. Do NOT add, change or remove any number, time, name or place. " +
        "Plain, warm, calm English. Max 90 words. Output only the message.";

    public async Task<(List<Message> Messages, int PromptTokens, int CompletionTokens, int Calls, int Rejected)> DraftAsync(
        NightContext ctx, TriggerDecision t, BedPlan beds, OutreachPlan outreach, TransportPlan transport, CancellationToken ct)
    {
        var drafts = new List<(string aud, string ch, string facts)>();
        drafts.Add(("Coordinator", "Teams",
            $"{ctx.CoordinatorName}: {t.Level} tonight, low {Fmt(t.MinTempC)}°C. {beds.BedsUsed} of {ctx.People.Length} people matched to {beds.BedsOpen} beds; " +
            $"{beds.Unmatched.Count} need outreach and kit. {transport.Kit.VanTrips} van trips planned."));

        foreach (var r in outreach.Routes.Where(r => r.Stops.Count > 0))
            drafts.Add(($"Outreach team {r.TeamId}", "Teams",
                $"Team {r.TeamId}: " + string.Join(", then ", r.Stops.Select(s => $"{s.ZoneName} at +{s.EtaMinutes} min")) +
                $". Carry {Math.Max(2, transport.Kit.SleepingBags / Math.Max(1, outreach.Routes.Count))} sleeping bags."));

        foreach (var g in beds.Assignments.GroupBy(a => a.ShelterId).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var sh = ctx.Shelters.First(s => s.Id == g.Key);
            var ids = g.Select(a => a.PersonId).ToHashSet();
            int pets = ctx.People.Count(p => ids.Contains(p.Id) && p.HasPet);
            int acc = ctx.People.Count(p => ids.Contains(p.Id) && p.NeedsAccessible);
            drafts.Add(($"Shelter {sh.Name}", "Email",
                $"{sh.Name}: expect {g.Count()} guests tonight ({pets} with pets, {acc} needing step-free access). Beds open: {sh.Beds}."));
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_timeout);
        using var gate = new SemaphoreSlim(MaxConcurrent);
        var results = await Task.WhenAll(drafts.Select(async d =>
        {
            try
            {
                await gate.WaitAsync(budget.Token);
                try { return await model.CompleteAsync(System, d.facts, budget.Token); }
                finally { gate.Release(); }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return new LlmResult(d.facts, 0, 0); }   // slow, throttled or failed: plain fact message
        }));
        var outList = new List<Message>();
        int pt = 0, cpt = 0, calls = 0, rej = 0;
        for (int i = 0; i < drafts.Count; i++)
        {
            var (aud, ch, facts) = drafts[i];
            var res = results[i];
            pt += res.PromptTokens; cpt += res.CompletionTokens;
            if (res.PromptTokens + res.CompletionTokens > 0) calls++;
            bool ok = FactVerifier.Passes(facts, res.Text);
            if (!ok && (res.PromptTokens + res.CompletionTokens) > 0) rej++;
            outList.Add(new Message(aud, ch, ok ? res.Text : facts, true, ok && res.CompletionTokens > 0 ? model.Name : "template"));
        }
        return (outList, pt, cpt, calls, rej);
    }

    static string Fmt(double d) => double.IsNaN(d) ? "n/a" : d.ToString("0.#");
}
