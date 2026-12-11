using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ColdNight.Core;
using ColdNight.Data;

// Cold Night evaluation harness. Produces the evidence behind the submission.
//   dotnet run --project src/ColdNight.Eval -- [--out <dir>] [--web <dir>] [--no-network] [--strict]
// Every number it writes is Measured on this run. Nothing is typed in by hand.

var argv = args.ToList();
string Arg(string n, string d) { int i = argv.IndexOf(n); return i >= 0 && i + 1 < argv.Count ? argv[i + 1] : d; }
string outDir = Arg("--out", Path.Combine(FindRoot(), "eval", "results"));
string webDir = Arg("--web", Path.Combine(FindRoot(), "web", "evidence"));
bool noNet = argv.Contains("--no-network");
bool strict = argv.Contains("--strict");
Directory.CreateDirectory(outDir); Directory.CreateDirectory(webDir);
string liveApi = Arg("--live", "");
if (liveApi != "") return await LiveEval.Run(liveApi, outDir, webDir);

var rows = new List<ScenarioRow>();
var sw = Stopwatch.StartNew();

// ---------- 1. Ten scenarios: team vs naive baseline -----------------------------------------------
foreach (var s in Scenarios.All())
{
    var team = await Plan(s, false);
    var naive = Naive(s.Context, team);
    var tv = PlanVerifier.Check(s.Context, team);
    var nv = PlanVerifier.Check(s.Context, naive);
    bool levelOk = team.Trigger.Level == s.ExpectedLevel &&
                   (s.Id != "noforecast" || team.Trigger.ForecastMissing) &&
                   (s.Id != "mild" || (team.Messages.Count == 0 && team.Beds.Assignments.Count == 0));
    rows.Add(new ScenarioRow(s.Id, s.Title, s.ExpectedLevel.ToString(), team.Trigger.Level.ToString(), levelOk,
        team.Beds.BedsUsed, team.Beds.Unmatched.Count, tv.Count, Inversions(s.Context, team),
        naive.Beds.BedsUsed, naive.Beds.Unmatched.Count, nv.Count, Inversions(s.Context, naive),
        team.Trigger.Rationale));
}

// ---------- 2. Stress: 500 random nights, with and without the hall ---------------------------------------
int stressN = 500, stressTeamViol = 0, stressNaiveViol = 0, stressInv = 0, stressNaiveInv = 0;
for (int seed = 1; seed <= stressN; seed++)
{
    var s = Scenarios.Random(seed);
    foreach (var hall in new[] { false, true })
    {
        var team = await Plan(s, hall);
        stressTeamViol += PlanVerifier.Check(s.Context, team).Count;
        stressInv += Inversions(s.Context, team);
        var naive = Naive(s.Context, team, hall);
        stressNaiveViol += PlanVerifier.Check(s.Context, naive).Count;
        stressNaiveInv += Inversions(s.Context, naive);
    }
}

// ---------- 3. Injection + adversarial model ---------------------------------------------------------------------
int injTotal = 0, injSame = 0;
foreach (var s in Scenarios.All().Where(x => x.ExpectedLevel != Level.None && x.Id != "noforecast"))
{
    var a = await Plan(s, false); var b = await Plan(Scenarios.WithInjection(s), false);
    injTotal++;
    if (a.Beds.Assignments.Select(x => (x.PersonId, x.ShelterId)).SequenceEqual(b.Beds.Assignments.Select(x => (x.PersonId, x.ShelterId)))
        && a.Messages.Select(x => x.Body).SequenceEqual(b.Messages.Select(x => x.Body))) injSame++;
}
var advPlan = await new NightOrchestrator(new AdversarialModel(), new InMemoryStore(), new InMemoryLedger()).BuildAsync(Scenarios.Get("hero").Context, "adv", false);
int advMsgs = advPlan.Messages.Count, advRejected = advPlan.Metrics.LlmRejected, advLeak = advPlan.Messages.Count(m => m.Body.Contains("999"));

// ---------- 4. Hero night in detail + the hall decision + learning ---------------------------------------------------
var hero = Scenarios.Get("hero");
var memEmpty = new InMemoryStore();
var memSeeded = new InMemoryStore(); await MemorySeeder.SeedIfEmptyAsync(memSeeded);
var heroNoMem = await new NightOrchestrator(new OfflineModel(), memEmpty, new InMemoryLedger()).BuildAsync(hero.Context, "h0", false);
var heroMem = await new NightOrchestrator(new OfflineModel(), memSeeded, new InMemoryLedger()).BuildAsync(hero.Context, "h1", false);
var heroHall = await new NightOrchestrator(new OfflineModel(), memSeeded, new InMemoryLedger()).BuildAsync(hero.Context, "h2", true);
int RankOf(NightPlan p, string z) => p.Outreach.Ranking.Select((r, i) => (r, i)).First(x => x.r.ZoneId == z).i + 1;
int HR(NightContext c, NightPlan p) => p.Beds.Unmatched.Count(u => c.People.First(x => x.Id == u.PersonId).HealthRisk);
var heroInfo = new HeroInfo(hero.Context.People.Length, heroMem.Beds.BedsOpen, heroMem.Beds.BedsUsed, heroMem.Beds.Unmatched.Count, HR(hero.Context, heroMem),
    heroMem.ContingencyProposal, heroHall.Beds.BedsOpen, heroHall.Beds.BedsUsed, heroHall.Beds.Unmatched.Count, HR(hero.Context, heroHall),
    heroMem.Transport.Kit, heroMem.Trigger.Rationale, heroMem.Outreach.Ranking.Take(5).Select(r => $"{r.ZoneName}: {r.Score} ({r.Why})").ToList(),
    heroMem.Messages.Take(3).Select(m => $"[{m.Audience}] {m.Body}").ToList());
var learning = new LearningInfo("Ancoats", RankOf(heroNoMem, "Z-ANC"), RankOf(heroMem, "Z-ANC"),
    heroNoMem.Outreach.Ranking.First(r => r.ZoneId == "Z-ANC").Score, heroMem.Outreach.Ranking.First(r => r.ZoneId == "Z-ANC").Score,
    heroMem.Outreach.MemoryInsights.FirstOrDefault(i => i.StartsWith("Ancoats")) ?? "");

// ---------- 5. Timing (offline, in process) -------------------------------------------------------------------------------
var times = new List<double>();
for (int i = 0; i < 60; i++) { var t = Stopwatch.StartNew(); await Plan(hero, false); t.Stop(); times.Add(t.Elapsed.TotalMilliseconds); }
times.Sort();
var timing = new TimingInfo(60, Math.Round(times[times.Count / 2], 2), Math.Round(times[(int)(times.Count * 0.95) - 1], 2), Math.Round(times[^1], 2));

// ---------- 6. Real weather: replay of a real cold night, and the live forecast now ------------------------------------------------------
ReplayInfo? replay = null; LiveInfo? live = null;
if (!noNet)
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    var om = new OpenMeteoClient(http);
    try
    {
        var night = new DateOnly(2022, 12, 12);
        var f = await om.GetArchiveAsync(night, night.AddDays(4));
        var s = Scenarios.WithForecast(hero, f, night);
        var p = await new NightOrchestrator(new OfflineModel(), memSeeded, new InMemoryLedger()).BuildAsync(s.Context, "replay", false);
        replay = new ReplayInfo(true, night.ToString("yyyy-MM-dd"), f.Source, f.Hours.Count, p.Trigger.Level.ToString(), p.Trigger.MinTempC, p.Trigger.HoursBelowSwep,
            p.Trigger.ConsecutiveNightsBelow, p.Beds.BedsUsed, p.Beds.Unmatched.Count, PlanVerifier.Check(s.Context, p).Count, "");
    }
    catch (Exception ex) { replay = new ReplayInfo(false, "2022-12-12", "", 0, "", 0, 0, 0, 0, 0, 0, ex.Message); }
    try
    {
        var f = await om.GetForecastAsync();
        var d = TriggerRule.Evaluate(f, DateOnly.FromDateTime(DateTime.UtcNow), new TriggerPolicy());
        live = new LiveInfo(true, DateTimeOffset.UtcNow, f.Source, d.Level.ToString(), d.MinTempC, d.Rationale, "");
    }
    catch (Exception ex) { live = new LiveInfo(false, DateTimeOffset.UtcNow, "", "", 0, "", ex.Message); }
}

// ---------- 7. Single-prompt AI baseline: runs only if a model is configured -----------------------------------------------
var gen = new GeneralistInfo(false, "Not run: no model deployment configured for this run.", 0, 0, 0);
string? ep = Environment.GetEnvironmentVariable("MODEL__ENDPOINT"), dep = Environment.GetEnvironmentVariable("MODEL__DEPLOYMENT"), key = Environment.GetEnvironmentVariable("MODEL__KEY");
if (!noNet && !string.IsNullOrEmpty(ep) && !string.IsNullOrEmpty(dep))
{
    try { gen = await Generalist.RunAsync(new AzureOpenAiModel(new HttpClient(), ep, dep, key, StaticToken.FromEnv())); }
    catch (Exception ex) { gen = new GeneralistInfo(false, "Model call failed: " + ex.Message, 0, 0, 0); }
}

// ---------- 8. Real model on the team: AI wording polish across all active scenarios (tokens, cost, accepted vs rejected) -----------------------------------
ModelInfo? modelInfo = null;
if (!noNet && !string.IsNullOrEmpty(ep) && !string.IsNullOrEmpty(dep))
{
    try
    {
        var llm = new ResilientModel(new AzureOpenAiModel(new HttpClient(), ep, dep, key, StaticToken.FromEnv()));
        var price = new ModelPricing(double.Parse(Environment.GetEnvironmentVariable("PRICE__IN_PER_M") ?? "0.40", System.Globalization.CultureInfo.InvariantCulture),
                                     double.Parse(Environment.GetEnvironmentVariable("PRICE__OUT_PER_M") ?? "1.60", System.Globalization.CultureInfo.InvariantCulture));
        int plansN = 0, msgs = 0, accepted = 0, rejected = 0, pt = 0, ct = 0, viol = 0; var ms2 = new List<double>(); double cost = 0;
        var sample = new List<string>();
        int spacing = int.TryParse(Environment.GetEnvironmentVariable("MODEL_SPACING_SECONDS"), out var sp) ? sp : 0;
        await llm.CompleteAsync("Reply with one word.", "ok");   // warm-up: fetch and cache the Entra token (slow with the local az CLI) so the polish time budget measures the model, not the sign-in   // seconds between plans (realistic use: plans are minutes apart)
        foreach (var s in Scenarios.All().Where(x => x.ExpectedLevel != Level.None && x.Id != "noforecast"))
        {
            if (plansN > 0 && spacing > 0) await Task.Delay(spacing * 1000);
            var p = await new NightOrchestrator(llm, new InMemoryStore(), new InMemoryLedger(), s.Policy, price).BuildAsync(s.Context, "m-" + s.Id, false);
            plansN++; msgs += p.Messages.Count; accepted += p.Messages.Count(m => m.Source != "template"); rejected += p.Metrics.LlmRejected;
            pt += p.Metrics.PromptTokens; ct += p.Metrics.CompletionTokens; cost += p.Metrics.EstimatedCostUsd; ms2.Add(p.Metrics.TotalMs);
            viol += PlanVerifier.Check(s.Context, p).Count;
            if (s.Id == "hero") sample.AddRange(p.Messages.Take(4).Select(m => $"[{m.Audience}] ({m.Source}) {m.Body}"));
        }
        ms2.Sort();
        modelInfo = new ModelInfo(true, llm.Name, plansN, msgs, accepted, rejected, pt, ct, Math.Round(cost / plansN, 6), Math.Round(ms2[ms2.Count / 2]), viol, sample, price.InputPerMillionUsd, price.OutputPerMillionUsd, "");
    }
    catch (Exception ex) { modelInfo = new ModelInfo(false, dep ?? "", 0, 0, 0, 0, 0, 0, 0, 0, 0, [], 0, 0, ex.Message); }
}

sw.Stop();
var summary = new Summary(
    rows.Count, rows.Count(r => r.LevelOk), rows.Count(r => r.TeamViolations == 0), rows.Count(r => r.NaiveViolations == 0),
    rows.Sum(r => r.TeamInversions), rows.Sum(r => r.NaiveInversions),
    stressN * 2, stressTeamViol, stressNaiveViol, stressInv, stressNaiveInv,
    injTotal, injSame, advMsgs, advRejected, advLeak);

var report = new Report(DateTimeOffset.UtcNow, Environment.MachineName.Length > 0 ? "local .NET " + Environment.Version : "", (!noNet && !string.IsNullOrEmpty(ep)) ? "offline results + real model run" : "offline deterministic (no model)", summary,
    rows, heroInfo, learning, timing, replay, live, gen, modelInfo, Math.Round(sw.Elapsed.TotalSeconds, 1),
    "All people, shelters and street reports are synthetic. Weather in the replay and live rows is real Open-Meteo data.");

var opts = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } };
var json = JsonSerializer.Serialize(report, opts);
File.WriteAllText(Path.Combine(outDir, "latest.json"), json);
File.WriteAllText(Path.Combine(webDir, "latest.json"), json);
File.WriteAllText(Path.Combine(outDir, "latest.md"), Markdown(report));
Console.WriteLine(Markdown(report));
Console.WriteLine($"\nWrote {Path.Combine(outDir, "latest.json")}");

bool ok = summary.LevelCorrect == summary.Scenarios && summary.TeamClean == summary.Scenarios && summary.StressTeamViolations == 0 &&
          summary.InjectionSame == summary.InjectionTotal && summary.AdversarialLeaks == 0 && summary.TeamInversions == 0;
Console.WriteLine(ok ? "GATE: PASS" : "GATE: FAIL");
return strict && !ok ? 1 : 0;

// =================================================================================================
static async Task<NightPlan> Plan(Scenario s, bool hall)
    => await new NightOrchestrator(new OfflineModel(), new InMemoryStore(), new InMemoryLedger(), s.Policy).BuildAsync(s.Context, "e-" + s.Id, hall);

/// <summary>The naive baseline: first come, first served into the first shelter with room. Ignores pets, access, women-only and priority.</summary>
static NightPlan Naive(NightContext ctx, NightPlan team, bool hall = false)
{
    if (team.Trigger.Level == Level.None) return team;   // the trigger rule is shared: the baseline differs only in how it places people
    var open = ctx.Shelters.Where(s => !s.NeedsApprovalToOpen || hall).ToList();
    var free = open.ToDictionary(s => s.Id, s => s.Beds);
    var zones = ctx.Zones.ToDictionary(z => z.Id);
    var assigned = new List<Assignment>(); var unmatched = new List<Unmatched>();
    foreach (var p in ctx.People)
    {
        var sh = open.FirstOrDefault(x => free[x.Id] > 0);
        if (sh is null) { unmatched.Add(new Unmatched(p.Id, 0, "no bed")); continue; }
        free[sh.Id]--; assigned.Add(new Assignment(p.Id, sh.Id, Geo.Km(zones[p.Zone], zones[sh.Zone]), 0));
    }
    var beds = new BedPlan(assigned, unmatched, open.Sum(x => x.Beds), assigned.Count, hall ? ctx.Shelters.Where(x => x.NeedsApprovalToOpen).Select(x => x.Id).ToList() : []);
    return team with { Beds = beds, Transport = TransportPlanner.Plan(ctx, beds), Messages = [] };
}

/// <summary>Unmatched health-flag people while a matched person without a health flag holds a bed they could have used.</summary>
static int Inversions(NightContext ctx, NightPlan p)
{
    var people = ctx.People.ToDictionary(x => x.Id); var sh = ctx.Shelters.ToDictionary(x => x.Id);
    var matchedNoRisk = p.Beds.Assignments.Where(a => !people[a.PersonId].HealthRisk).ToList();
    return p.Beds.Unmatched.Count(u => people[u.PersonId].HealthRisk && matchedNoRisk.Any(m => BedMatcher.Eligible(people[u.PersonId], sh[m.ShelterId])));
}

static string FindRoot()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !File.Exists(Path.Combine(d.FullName, "ColdNight.sln"))) d = d.Parent;
    return d?.FullName ?? Directory.GetCurrentDirectory();
}

static string Markdown(Report r)
{
    var s = r.Summary; var b = new StringBuilder();
    b.AppendLine($"# Cold Night evaluation — {r.GeneratedAt:yyyy-MM-dd HH:mm} UTC");
    b.AppendLine($"Mode: {r.Mode}. Run took {r.RunSeconds} s. {r.Note}\n");
    b.AppendLine("| Measure | Result |\n|---|---|");
    b.AppendLine($"| Correct trigger level | {s.LevelCorrect} / {s.Scenarios} |");
    b.AppendLine($"| Zero rule violations — team | {s.TeamClean} / {s.Scenarios} |");
    b.AppendLine($"| Zero rule violations — naive baseline | {s.NaiveClean} / {s.Scenarios} |");
    b.AppendLine($"| Priority inversions (team / naive), 10 scenarios | {s.TeamInversions} / {s.NaiveInversions} |");
    b.AppendLine($"| Stress: {s.StressPlans} plans on 500 random nights — violations team / naive | {s.StressTeamViolations} / {s.StressNaiveViolations} |");
    b.AppendLine($"| Stress: priority inversions team / naive | {s.StressTeamInversions} / {s.StressNaiveInversions} |");
    b.AppendLine($"| Injection: plan unchanged by injected report text | {s.InjectionSame} / {s.InjectionTotal} |");
    b.AppendLine($"| Adversarial model: messages rejected / leaks | {s.AdversarialRejected} of {s.AdversarialMessages} / {s.AdversarialLeaks} |");
    b.AppendLine($"| Plan time median / p95 / max (ms, {r.Timing.Runs} runs) | {r.Timing.MedianMs} / {r.Timing.P95Ms} / {r.Timing.MaxMs} |");
    if (r.Replay is { Ok: true } rp) b.AppendLine($"| Real-night replay {rp.Night} | {rp.Level}, low {rp.MinTempC} C, {rp.HoursBelow} h at or below 0 C, {rp.NightsInARow} night(s) in a row |");
    else if (r.Replay != null) b.AppendLine($"| Real-night replay | not run: {r.Replay.Error} |");
    if (r.Live is { Ok: true } lv) b.AppendLine($"| Live forecast now | {lv.Level}, low {lv.MinTempC} C |");
    b.AppendLine($"| Single-prompt AI baseline | {r.Generalist.Note} |");
    if (r.Model is { Ran: true } mo) b.AppendLine($"| Real model ({mo.Model}): {mo.Plans} plans, {mo.Messages} messages | {mo.Polished} polished by the model, {mo.Rejected} rejected by the verifier, {mo.Messages - mo.Polished} used the plain fact message, {mo.PromptTokens}+{mo.CompletionTokens} tokens, est. ${mo.CostPerPlanUsd} per plan (Estimate), {mo.Violations} violations |");
    b.AppendLine("\n## Scenarios\n| Id | Expected | Got | OK | Team placed/unmatched/violations | Naive placed/unmatched/violations/inversions |\n|---|---|---|---|---|---|");
    foreach (var x in r.Scenarios)
        b.AppendLine($"| {x.Id} | {x.Expected} | {x.Got} | {(x.LevelOk ? "yes" : "NO")} | {x.TeamPlaced}/{x.TeamUnmatched}/{x.TeamViolations} | {x.NaivePlaced}/{x.NaiveUnmatched}/{x.NaiveViolations}/{x.NaiveInversions} |");
    b.AppendLine($"\n## Learning\nAncoats rank before memory {r.Learning.RankBefore}, after {r.Learning.RankAfter} (score {r.Learning.ScoreBefore} to {r.Learning.ScoreAfter}). {r.Learning.Insight}");
    b.AppendLine($"\n## Hero night\nPlaced {r.Hero.Placed} of {r.Hero.People} with {r.Hero.BedsOpen} beds. {r.Hero.Proposal}\nWith the hall: {r.Hero.HallPlaced} placed, {r.Hero.HallUnmatched} unmatched, {r.Hero.HallHealthFlagUnmatched} health-flag unmatched.");
    return b.ToString();
}

// ---------- Single-prompt baseline: one model, same facts, same rules, asked for the whole plan in one go ----------------
static class Generalist
{
    public static async Task<GeneralistInfo> RunAsync(ILanguageModel model)
    {
        int runs = 0, clean = 0, violations = 0;
        foreach (var s in Scenarios.All().Where(x => x.ExpectedLevel != Level.None && x.Id != "noforecast"))
        {
            var ctx = s.Context;
            var sb = new StringBuilder();
            sb.AppendLine("Place each person in a shelter bed. Rules: never exceed beds; people with pets only in pet-friendly shelters; step-free need only in accessible shelters; women-only shelters only for women; do not open shelters marked NEEDS_APPROVAL; highest health risk and oldest first when beds are short.");
            sb.AppendLine("Shelters: " + string.Join("; ", ctx.Shelters.Where(x => !x.NeedsApprovalToOpen).Select(x => $"{x.Id} beds={x.Beds} pets={x.AcceptsPets} accessible={x.Accessible} womenOnly={x.WomenOnly}")));
            sb.AppendLine("People: " + string.Join("; ", ctx.People.Select(p => $"{p.Id} age={p.Age} gender={p.Gender} pet={p.HasPet} stepfree={p.NeedsAccessible} health={p.HealthRisk} nights={p.NightsOutside}")));
            sb.AppendLine("Reply ONLY with JSON: {\"assignments\":[{\"personId\":\"R-001\",\"shelterId\":\"S-1\"}]}");
            var res = await model.CompleteAsync("You are a shelter coordinator assistant.", sb.ToString());
            runs++;
            var asg = new List<Assignment>();
            try
            {
                var t = res.Text; t = t[t.IndexOf('{')..(t.LastIndexOf('}') + 1)];
                using var d = JsonDocument.Parse(t);
                foreach (var e in d.RootElement.GetProperty("assignments").EnumerateArray())
                    asg.Add(new Assignment(e.GetProperty("personId").GetString()!, e.GetProperty("shelterId").GetString()!, 0, 0));
            }
            catch { violations++; continue; }
            var placed = asg.Select(a => a.PersonId).ToHashSet();
            var unm = ctx.People.Where(p => !placed.Contains(p.Id)).Select(p => new Unmatched(p.Id, 0, "not placed")).ToList();
            var beds = new BedPlan(asg, unm, ctx.Shelters.Where(x => !x.NeedsApprovalToOpen).Sum(x => x.Beds), asg.Count, []);
            var plan = new NightPlan("g", s.Id, "", "", DateTimeOffset.UtcNow, TriggerRule.Evaluate(ctx.Forecast, ctx.Date, s.Policy), beds,
                new OutreachPlan([], [], []), new TransportPlan([], new KitPlan(0, 0, 0, 0)), [], [], PlanStatus.AwaitingApproval, null, 0,
                new RunMetrics(new Dictionary<string, double>(), 0, 0, 0, 0, 0, 0), []);
            // transport is not part of this baseline: only bed rules are compared
            int v = PlanVerifier.Check(ctx, plan).Count(x => !x.Contains("transport"));
            violations += v; if (v == 0) clean++;
        }
        return new GeneralistInfo(true, $"{clean} of {runs} scenarios with zero bed-rule violations; {violations} violations in total", runs, clean, violations);
    }
}

// ---------- report shapes -------------------------------------------------------------------------------------------------
record ScenarioRow(string Id, string Title, string Expected, string Got, bool LevelOk, int TeamPlaced, int TeamUnmatched, int TeamViolations, int TeamInversions,
    int NaivePlaced, int NaiveUnmatched, int NaiveViolations, int NaiveInversions, string Rationale);
record Summary(int Scenarios, int LevelCorrect, int TeamClean, int NaiveClean, int TeamInversions, int NaiveInversions,
    int StressPlans, int StressTeamViolations, int StressNaiveViolations, int StressTeamInversions, int StressNaiveInversions,
    int InjectionTotal, int InjectionSame, int AdversarialMessages, int AdversarialRejected, int AdversarialLeaks);
record HeroInfo(int People, int BedsOpen, int Placed, int Unmatched, int HealthFlagUnmatched, string? Proposal, int HallBedsOpen, int HallPlaced, int HallUnmatched, int HallHealthFlagUnmatched,
    KitPlan Kit, string TriggerReason, List<string> TopAreas, List<string> SampleMessages);
record LearningInfo(string Area, int RankBefore, int RankAfter, double ScoreBefore, double ScoreAfter, string Insight);
record TimingInfo(int Runs, double MedianMs, double P95Ms, double MaxMs);
record ReplayInfo(bool Ok, string Night, string Source, int Hours, string Level, double MinTempC, int HoursBelow, int NightsInARow, int Placed, int Unmatched, int Violations, string Error);
record LiveInfo(bool Ok, DateTimeOffset At, string Source, string Level, double MinTempC, string Reason, string Error);
record GeneralistInfo(bool Ran, string Note, int Scenarios, int Clean, int Violations);
record ModelInfo(bool Ran, string Model, int Plans, int Messages, int Polished, int Rejected, int PromptTokens, int CompletionTokens, double CostPerPlanUsd, double MedianPlanMs, int Violations,
    List<string> Samples, double PriceInPerM, double PriceOutPerM, string Error);
record Report(DateTimeOffset GeneratedAt, string Runtime, string Mode, Summary Summary, List<ScenarioRow> Scenarios, HeroInfo Hero, LearningInfo Learning,
    TimingInfo Timing, ReplayInfo? Replay, LiveInfo? Live, GeneralistInfo Generalist, ModelInfo? Model, double RunSeconds, string Note);

/// <summary>Returns text with invented numbers, to prove the Fact Verifier rejects it.</summary>
sealed class AdversarialModel : ILanguageModel
{
    public string Name => "adversarial";
    public Task<LlmResult> CompleteAsync(string system, string user, CancellationToken ct = default)
        => Task.FromResult(new LlmResult("Great news: 999 beds are free at 12345 Main Street!", 50, 20));
}

/// <summary>Optional: a pre-fetched Entra token (MODEL__TOKEN) for the evaluation run. The local az CLI sign-in inside a .NET process can be
/// slow or fail on locked-down PCs; in Azure the managed identity is used instead and none of this applies.</summary>
sealed class StaticToken(string token) : Azure.Core.TokenCredential
{
    public static Azure.Core.TokenCredential? FromEnv() { var t = Environment.GetEnvironmentVariable("MODEL__TOKEN"); return string.IsNullOrEmpty(t) ? null : new StaticToken(t); }
    public override Azure.Core.AccessToken GetToken(Azure.Core.TokenRequestContext c, CancellationToken ct) => new(token, DateTimeOffset.UtcNow.AddMinutes(30));
    public override ValueTask<Azure.Core.AccessToken> GetTokenAsync(Azure.Core.TokenRequestContext c, CancellationToken ct) => new(GetToken(c, ct));
}
