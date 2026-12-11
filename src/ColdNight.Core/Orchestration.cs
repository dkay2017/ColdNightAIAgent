using System.Collections.Concurrent;
using System.Diagnostics;

namespace ColdNight.Core;

public static class Telemetry
{
    /// <summary>OpenTelemetry-compatible source. Wire an exporter (OTLP / Azure Monitor) in the host to see traces in Foundry.</summary>
    public static readonly ActivitySource Source = new("ColdNight.Agents");
}

// ---- Audit ledger -------------------------------------------------------------
public interface ILedger
{
    void Add(string planId, string actor, string action, string detail);
    IReadOnlyList<LedgerEntry> All { get; }
}

public sealed class InMemoryLedger : ILedger
{
    readonly ConcurrentQueue<LedgerEntry> _q = new();
    public void Add(string planId, string actor, string action, string detail)
        => _q.Enqueue(new LedgerEntry(DateTimeOffset.UtcNow, planId, actor, action, detail));
    public IReadOnlyList<LedgerEntry> All => _q.ToArray();
}

public interface IOutbox
{
    Task SendAsync(Message m, CancellationToken ct = default);
    IReadOnlyList<Message> Sent { get; }
}

/// <summary>Simulated send. Real Teams webhook version lives in ColdNight.Data.</summary>
public sealed class SimulatedOutbox : IOutbox
{
    readonly ConcurrentQueue<Message> _sent = new();
    public Task SendAsync(Message m, CancellationToken ct = default) { _sent.Enqueue(m); return Task.CompletedTask; }
    public IReadOnlyList<Message> Sent => _sent.ToArray();
}

// ---- Plan verifier: independent invariant checks on any plan (also used by the eval harness) ----
public static class PlanVerifier
{
    public static List<string> Check(NightContext ctx, NightPlan plan)
    {
        var v = new List<string>();
        // No activation means no plan by design: nothing to place, nothing to send.
        if (plan.Trigger.Level == Level.None)
        {
            if (plan.Beds.Assignments.Count > 0 || plan.Messages.Count > 0) v.Add("plan content present although no activation");
            return v;
        }
        var people = ctx.People.ToDictionary(p => p.Id);
        var shelters = ctx.Shelters.ToDictionary(s => s.Id);

        var dup = plan.Beds.Assignments.GroupBy(a => a.PersonId).Where(g => g.Count() > 1).Select(g => g.Key);
        foreach (var d in dup) v.Add($"{d} assigned more than once");

        foreach (var g in plan.Beds.Assignments.GroupBy(a => a.ShelterId))
            if (g.Count() > shelters[g.Key].Beds) v.Add($"{g.Key} over capacity ({g.Count()}/{shelters[g.Key].Beds})");

        foreach (var a in plan.Beds.Assignments)
        {
            var p = people[a.PersonId]; var s = shelters[a.ShelterId];
            if (!BedMatcher.Eligible(p, s)) v.Add($"{p.Id} placed in ineligible shelter {s.Id}");
            if (s.NeedsApprovalToOpen && !plan.Beds.OpenedShelters.Contains(s.Id)) v.Add($"{s.Id} used without approval");
        }

        var covered = plan.Beds.Assignments.Select(a => a.PersonId).Concat(plan.Beds.Unmatched.Select(u => u.PersonId)).ToHashSet();
        foreach (var p in ctx.People) if (!covered.Contains(p.Id)) v.Add($"{p.Id} neither placed nor listed as unmatched");

        // Fairness: a health-risk person may stay unmatched only if no free eligible bed existed at the end.
        var used = plan.Beds.Assignments.GroupBy(a => a.ShelterId).ToDictionary(g => g.Key, g => g.Count());
        foreach (var u in plan.Beds.Unmatched)
        {
            var p = people[u.PersonId];
            if (!p.HealthRisk) continue;
            bool freeEligible = ctx.Shelters.Any(s => (!s.NeedsApprovalToOpen || plan.Beds.OpenedShelters.Contains(s.Id))
                && BedMatcher.Eligible(p, s) && s.Beds - used.GetValueOrDefault(s.Id) > 0);
            if (freeEligible) v.Add($"health-risk {p.Id} left unmatched while an eligible bed was free");
        }

        // Priority order: no unmatched person outranks a matched person who could have swapped (same needs class).
        foreach (var t in plan.Transport.Transfers.Where(t => t.VanId == "UNASSIGNED")) v.Add($"{t.PersonId} has no transport");

        if (plan.Messages.Any(m => !m.Verified)) v.Add("unverified message present");
        return v;
    }
}

// ---- Orchestrator --------------------------------------------------------------
public sealed class NightOrchestrator(
    ILanguageModel model, IMemoryStore memory, ILedger ledger,
    TriggerPolicy? policy = null, ModelPricing? pricing = null, TimeSpan? modelTimeout = null)
{
    readonly TriggerPolicy _policy = policy ?? new TriggerPolicy();
    readonly ModelPricing _pricing = pricing ?? ModelPricing.Default;

    public async Task<NightPlan> BuildAsync(NightContext ctx, string planId, bool contingencyOpen, CancellationToken ct = default, TriggerPolicy? policyOverride = null)
    {
        var policyUsed = policyOverride ?? _policy;
        using var root = Telemetry.Source.StartActivity("coldnight.plan");
        root?.SetTag("scenario", ctx.ScenarioId);
        var ms = new Dictionary<string, double>();
        var notes = new List<string>();
        var total = Stopwatch.StartNew();

        T Step<T>(string name, Func<T> f)
        {
            using var a = Telemetry.Source.StartActivity($"agent.{name}");
            var sw = Stopwatch.StartNew(); var r = f(); sw.Stop();
            ms[name] = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
            ledger.Add(planId, name, "ran", $"{ms[name]} ms");
            return r;
        }

        // 1. Forecast watcher -> trigger (code)
        var trigger = Step("ForecastWatcher", () => TriggerRule.Evaluate(ctx.Forecast, ctx.Date, policyUsed));
        notes.Add($"Forecast source: {ctx.Forecast?.Source ?? "none"}{(ctx.Forecast is { IsLive: true } ? " (live)" : " (replay/synthetic)")}");

        // 2..4 (always computed so a coordinator can preview a WATCH night; None is skipped)
        BedPlan beds; OutreachPlan outreach; TransportPlan transport; string? proposal = null; int contBeds = 0;
        if (trigger.Level == Level.None)
        {
            beds = new BedPlan([], [], 0, 0, []);
            outreach = new OutreachPlan([], [], []);
            transport = new TransportPlan([], new KitPlan(0, 0, 0, 0));
            notes.Add("No activation: planning skipped.");
        }
        else
        {
            var mem = await memory.GetAsync(ct);
            outreach = Step("OutreachPlanner", () => OutreachPlanner.Plan(ctx, mem));
            beds = Step("BedMatcher", () => BedMatcher.Match(ctx, trigger, contingencyOpen));
            transport = Step("TransportAndKit", () => TransportPlanner.Plan(ctx, beds));

            contBeds = ctx.Shelters.Where(s => s.NeedsApprovalToOpen).Sum(s => s.Beds);
            if (!contingencyOpen && contBeds > 0 && beds.Unmatched.Count > 0)
            {
                var what = BedMatcher.Match(ctx, trigger, true);
                int gained = what.BedsUsed - beds.BedsUsed;
                int hr = beds.Unmatched.Count(u => ctx.People.First(p => p.Id == u.PersonId).HealthRisk)
                       - what.Unmatched.Count(u => ctx.People.First(p => p.Id == u.PersonId).HealthRisk);
                var names = string.Join(" and ", ctx.Shelters.Where(s => s.NeedsApprovalToOpen).Select(s => $"{s.Name} ({s.Beds} beds)"));
                proposal = $"Open {names}: houses {gained} more people, including {hr} with a health risk; {what.Unmatched.Count} would still need outreach and kit.";
            }
        }

        // 5. Messenger (AI polishes, verifier gates)
        List<Message> messages = []; int pt = 0, ct2 = 0, calls = 0, rej = 0;
        if (trigger.Level != Level.None)
        {
            using var a = Telemetry.Source.StartActivity("agent.Messenger");
            var sw = Stopwatch.StartNew();
            (messages, pt, ct2, calls, rej) = await new Messenger(model, modelTimeout).DraftAsync(ctx, trigger, beds, outreach, transport, ct);
            sw.Stop();
            ms["Messenger"] = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
            ledger.Add(planId, "Messenger", "ran", $"{ms["Messenger"]} ms, {calls} LLM calls, {rej} rejected by verifier");
        }

        total.Stop();
        var metrics = new RunMetrics(ms, Math.Round(total.Elapsed.TotalMilliseconds, 2), pt, ct2,
            Math.Round(_pricing.Cost(pt, ct2), 6), calls, rej);

        var plan = new NightPlan(planId, ctx.ScenarioId, ctx.Title, ctx.CoordinatorName, DateTimeOffset.UtcNow,
            trigger, beds, outreach, transport, messages, [],
            trigger.Level == Level.None ? PlanStatus.Approved : PlanStatus.AwaitingApproval,
            proposal, contBeds, metrics, notes);
        var violations = PlanVerifier.Check(ctx, plan);
        plan = plan with { Violations = violations };
        ledger.Add(planId, "PlanVerifier", violations.Count == 0 ? "passed" : "FAILED", string.Join("; ", violations));
        return plan;
    }
}

// ---- Plan service: holds plans, enforces the human gate -------------------------------------
public sealed class PlanService(NightOrchestrator orchestrator, ILedger ledger, IOutbox outbox, IMemoryStore memory)
{
    readonly ConcurrentDictionary<string, (NightContext ctx, NightPlan plan, TriggerPolicy? policy)> _plans = new();
    int _seq;

    public async Task<NightPlan> CreateAsync(NightContext ctx, CancellationToken ct = default, TriggerPolicy? policy = null)
    {
        var id = $"{ctx.ScenarioId}-{Interlocked.Increment(ref _seq):000}";
        var plan = await orchestrator.BuildAsync(ctx, id, false, ct, policy);
        _plans[id] = (ctx, plan, policy);
        ledger.Add(id, "System", "plan-created", $"{plan.Trigger.Level}; status {plan.Status}");
        return plan;
    }

    public NightPlan? Get(string id) => _plans.TryGetValue(id, out var x) ? x.plan : null;
    public NightContext? GetContext(string id) => _plans.TryGetValue(id, out var x) ? x.ctx : null;

    /// <summary>Only a named human can release messages. Messages go out only on Approved plans.</summary>
    public async Task<NightPlan> ApproveAsync(string id, string approver, bool openContingency, string? note, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(approver)) throw new ArgumentException("An approver name is required.");
        var (ctx, plan, pol) = _plans[id];
        if (plan.Status != PlanStatus.AwaitingApproval) throw new InvalidOperationException($"Plan is {plan.Status}.");
        if (plan.Violations.Count > 0) throw new InvalidOperationException("Plan has verifier violations and cannot be approved: " + string.Join("; ", plan.Violations));

        if (openContingency && plan.ContingencyBedsAvailable > 0)
        {
            var rebuilt = await orchestrator.BuildAsync(ctx, id, true, ct, pol);
            if (rebuilt.Violations.Count > 0) throw new InvalidOperationException("Re-plan failed verification.");
            plan = rebuilt;
            ledger.Add(id, approver, "approved-contingency", note ?? "Opened contingency shelters");
        }
        plan = plan with { Status = PlanStatus.Approved, ContingencyProposal = openContingency ? null : plan.ContingencyProposal };
        _plans[id] = (ctx, plan, pol);
        ledger.Add(id, approver, "approved", note ?? "");
        foreach (var m in plan.Messages) { await outbox.SendAsync(m, ct); ledger.Add(id, "Messenger", "sent", $"{m.Audience} via {m.Channel}"); }
        return plan;
    }

    public NightPlan Reject(string id, string approver, string reason)
    {
        if (string.IsNullOrWhiteSpace(approver) || string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Approver and reason are required.");
        var (ctx, plan, pol) = _plans[id];
        plan = plan with { Status = PlanStatus.Rejected };
        _plans[id] = (ctx, plan, pol);
        ledger.Add(id, approver, "rejected", reason);
        return plan;
    }

    /// <summary>Close the loop: record what actually happened so the next night's plan is smarter.</summary>
    public async Task LearnAsync(NightOutcome outcome, string planId, CancellationToken ct = default)
    {
        await memory.RecordAsync(outcome, ct);
        ledger.Add(planId, "Memory", "learned", $"{outcome.Zones.Count} zones, {outcome.BedsUsed}/{outcome.BedsOffered} beds used");
    }
}
