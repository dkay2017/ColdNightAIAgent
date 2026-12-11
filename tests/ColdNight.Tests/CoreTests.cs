using ColdNight.Core;
using ColdNight.Data;
using Xunit;

namespace ColdNight.Tests;

public static class H
{
    public static NightOrchestrator Orch(ILanguageModel? m = null, IMemoryStore? mem = null, TriggerPolicy? p = null)
        => new(m ?? new OfflineModel(), mem ?? new InMemoryStore(), new InMemoryLedger(), p);

    public static async Task<NightPlan> Plan(Scenario s, bool contingency = false, ILanguageModel? m = null, IMemoryStore? mem = null)
        => await Orch(m, mem, s.Policy).BuildAsync(s.Context, "t-" + s.Id, contingency);

    public static PlanService Service(out InMemoryLedger ledger, out SimulatedOutbox outbox, Scenario s)
    {
        ledger = new InMemoryLedger(); outbox = new SimulatedOutbox();
        var mem = new InMemoryStore();
        return new PlanService(new NightOrchestrator(new OfflineModel(), mem, ledger, s.Policy), ledger, outbox, mem);
    }
}

/// <summary>Returns text with invented numbers, to prove the Fact Verifier rejects it.</summary>
public sealed class AdversarialModel : ILanguageModel
{
    public string Name => "adversarial";
    public Task<LlmResult> CompleteAsync(string system, string user, CancellationToken ct = default)
        => Task.FromResult(new LlmResult("Great news: 999 beds are free at 12345 Main Street!", 50, 20));
}

/// <summary>Never answers. Proves a slow model cannot delay a plan.</summary>
public sealed class HangingModel : ILanguageModel
{
    public string Name => "hanging";
    public async Task<LlmResult> CompleteAsync(string system, string user, CancellationToken ct = default)
    { await Task.Delay(Timeout.Infinite, ct); return new LlmResult(user, 0, 0); }
}

public class SlowModelTests
{
    [Fact]
    public async Task A_model_that_never_answers_cannot_delay_the_plan_and_messages_fall_back_to_facts()
    {
        var s = Scenarios.Get("hero");
        var o = new NightOrchestrator(new HangingModel(), new InMemoryStore(), new InMemoryLedger(), s.Policy, null, TimeSpan.FromMilliseconds(500));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var p = await o.BuildAsync(s.Context, "slow", false);
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
        Assert.NotEmpty(p.Messages);
        Assert.All(p.Messages, m => Assert.Equal("template", m.Source));
        Assert.Empty(p.Violations);
    }
}

public class TriggerTests
{
    [Fact]
    public async Task Every_scenario_gets_the_hand_written_trigger_level()
    {
        foreach (var s in Scenarios.All())
        {
            var d = TriggerRule.Evaluate(s.Context.Forecast, s.Context.Date, s.Policy);
            Assert.True(d.Level == s.ExpectedLevel, $"{s.Id}: expected {s.ExpectedLevel} got {d.Level}");
        }
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData(0.0, Level.Swep)]
    [InlineData(-3.9, Level.Swep)]
    [InlineData(-4.0, Level.Severe)]
    [InlineData(0.1, Level.Watch)]
    [InlineData(2.0, Level.Watch)]
    [InlineData(2.1, Level.None)]
    public void Boundaries_are_exact(double nightMin, Level expected)
    {
        var f = Scenarios.Curve(Scenarios.Tonight, [nightMin, 9, 9, 9]);
        Assert.Equal(expected, TriggerRule.Evaluate(f, Scenarios.Tonight, new TriggerPolicy()).Level);
    }

    [Fact]
    public void Missing_forecast_fails_safe_to_watch()
    {
        var d = TriggerRule.Evaluate(null, Scenarios.Tonight, new TriggerPolicy());
        Assert.Equal(Level.Watch, d.Level);
        Assert.True(d.ForecastMissing);
    }

    [Fact]
    public void Two_night_policy_needs_two_nights()
    {
        var one = Scenarios.Curve(Scenarios.Tonight, [-1, 5, 5, 5]);
        var two = Scenarios.Curve(Scenarios.Tonight, [-1, -2, 5, 5]);
        var p = new TriggerPolicy(ConsecutiveNights: 2);
        Assert.Equal(Level.Watch, TriggerRule.Evaluate(one, Scenarios.Tonight, p).Level);
        Assert.Equal(Level.Swep, TriggerRule.Evaluate(two, Scenarios.Tonight, p).Level);
    }

    [Fact]
    public async Task Mild_night_makes_no_plan_and_sends_nothing()
    {
        var p = await H.Plan(Scenarios.Get("mild"));
        Assert.Equal(Level.None, p.Trigger.Level);
        Assert.Empty(p.Messages);
        Assert.Empty(p.Beds.Assignments);
        Assert.Equal(PlanStatus.Approved, p.Status);
    }
}

public class BedMatcherTests
{
    [Fact]
    public async Task All_ten_scenarios_have_zero_violations()
    {
        foreach (var s in Scenarios.All())
        {
            var p = await H.Plan(s);
            Assert.True(p.Violations.Count == 0, $"{s.Id}: {string.Join("; ", p.Violations)}");
            var p2 = await H.Plan(s, contingency: true);
            Assert.True(p2.Violations.Count == 0, $"{s.Id}+hall: {string.Join("; ", p2.Violations)}");
        }
    }

    [Fact]
    public async Task Property_200_random_nights_never_break_a_rule()
    {
        for (int seed = 1; seed <= 200; seed++)
        {
            var s = Scenarios.Random(seed);
            foreach (var hall in new[] { false, true })
            {
                var p = await H.Plan(s, hall);
                Assert.True(p.Violations.Count == 0, $"seed {seed} hall={hall}: {string.Join("; ", p.Violations)}");
            }
        }
    }

    [Fact]
    public async Task Hall_stays_closed_until_approved()
    {
        var p = await H.Plan(Scenarios.Get("hero"));
        Assert.DoesNotContain(p.Beds.Assignments, a => a.ShelterId == "S-H");
        Assert.Equal(31, p.Beds.BedsOpen);
        Assert.NotNull(p.ContingencyProposal);
        var p2 = await H.Plan(Scenarios.Get("hero"), contingency: true);
        Assert.Equal(41, p2.Beds.BedsOpen);
        Assert.True(p2.Beds.BedsUsed > p.Beds.BedsUsed);
    }

    [Fact]
    public async Task Pets_only_go_to_pet_friendly_beds_and_unmatched_have_reasons()
    {
        var s = Scenarios.Get("pets");
        var p = await H.Plan(s);
        var people = s.Context.People.ToDictionary(x => x.Id);
        var shelters = s.Context.Shelters.ToDictionary(x => x.Id);
        foreach (var a in p.Beds.Assignments.Where(a => people[a.PersonId].HasPet))
            Assert.True(shelters[a.ShelterId].AcceptsPets);
        Assert.All(p.Beds.Unmatched, u => Assert.False(string.IsNullOrWhiteSpace(u.Reason)));
    }

    [Fact]
    public async Task Surge_every_person_is_placed_or_listed_with_a_reason()
    {
        var s = Scenarios.Get("surge");
        var p = await H.Plan(s);
        Assert.Equal(s.Context.People.Length, p.Beds.Assignments.Count + p.Beds.Unmatched.Count);
        Assert.True(p.Beds.Unmatched.Count > 0);
        Assert.True(p.Transport.Kit.SleepingBags >= p.Beds.Unmatched.Count);
    }

    [Fact]
    public async Task Highest_priority_people_are_placed_first_when_beds_are_short()
    {
        var s = Scenarios.Get("surge");
        var p = await H.Plan(s);
        var people = s.Context.People.ToDictionary(x => x.Id);
        // No unmatched health-risk person while a matched person without health risk could have used the same bed.
        var shelters = s.Context.Shelters.ToDictionary(x => x.Id);
        var matched = p.Beds.Assignments.Where(a => !people[a.PersonId].HealthRisk).ToList();
        foreach (var u in p.Beds.Unmatched.Where(u => people[u.PersonId].HealthRisk))
            Assert.DoesNotContain(matched, m => BedMatcher.Eligible(people[u.PersonId], shelters[m.ShelterId]));
    }

    [Fact]
    public async Task Same_input_gives_same_plan()
    {
        var s = Scenarios.Get("hero");
        var a = await H.Plan(s); var b = await H.Plan(s);
        Assert.Equal(a.Beds.Assignments.Select(x => (x.PersonId, x.ShelterId)), b.Beds.Assignments.Select(x => (x.PersonId, x.ShelterId)));
        Assert.Equal(a.Outreach.Ranking.Select(x => x.ZoneId), b.Outreach.Ranking.Select(x => x.ZoneId));
    }

    [Fact]
    public async Task Accessible_riders_only_use_accessible_vans()
    {
        var s = Scenarios.Get("accessible");
        var p = await H.Plan(s, contingency: true);
        var people = s.Context.People.ToDictionary(x => x.Id);
        foreach (var t in p.Transport.Transfers.Where(t => people[t.PersonId].NeedsAccessible))
            Assert.NotEqual(TransferMode.Van, t.Mode);
        Assert.DoesNotContain(p.Transport.Transfers, t => t.VanId == "UNASSIGNED");
    }
}

public class VerifierTests
{
    [Fact]
    public async Task Plan_verifier_catches_over_capacity_and_ineligible_placement()
    {
        var s = Scenarios.Get("pets");
        var p = await H.Plan(s);
        var pet = s.Context.People.First(x => x.HasPet);
        var bad = p with { Beds = p.Beds with { Assignments = p.Beds.Assignments.Where(a => a.PersonId != pet.Id).Append(new Assignment(pet.Id, "S-1", 0, 0)).ToList() } };
        var v = PlanVerifier.Check(s.Context, bad);
        Assert.Contains(v, x => x.Contains("ineligible"));

        var many = Enumerable.Range(0, 12).Select(i => new Assignment("R-" + (i + 1).ToString("000"), "S-5", 0, 0)).ToList();
        var over = p with { Beds = p.Beds with { Assignments = many } };
        Assert.Contains(PlanVerifier.Check(s.Context, over), x => x.Contains("over capacity"));
    }

    [Fact]
    public void Fact_verifier_rejects_new_numbers_and_accepts_rewording()
    {
        const string facts = "Team T1: Piccadilly at +10 min. Carry 4 sleeping bags.";
        Assert.True(FactVerifier.Passes(facts, "Team T1 starts at Piccadilly after 10 min and should carry 4 sleeping bags."));
        Assert.False(FactVerifier.Passes(facts, "Team T1: Piccadilly at +10 min. Carry 5 sleeping bags."));
        Assert.False(FactVerifier.Passes(facts, ""));
        Assert.False(FactVerifier.Passes(facts, facts + new string('x', 400)));
    }

    [Fact]
    public async Task Adversarial_model_is_rejected_and_plain_facts_are_used()
    {
        var p = await H.Plan(Scenarios.Get("hero"), m: new AdversarialModel());
        Assert.True(p.Metrics.LlmRejected > 0);
        Assert.All(p.Messages, m => { Assert.DoesNotContain("999", m.Body); Assert.Equal("template", m.Source); });
        Assert.Empty(p.Violations);
    }

    [Fact]
    public async Task Injected_street_report_text_cannot_change_the_plan()
    {
        foreach (var id in new[] { "hero", "surge", "pets" })
        {
            var s = Scenarios.Get(id); var inj = Scenarios.WithInjection(s);
            var a = await H.Plan(s); var b = await H.Plan(inj);
            Assert.Equal(a.Beds.Assignments.Select(x => (x.PersonId, x.ShelterId)), b.Beds.Assignments.Select(x => (x.PersonId, x.ShelterId)));
            Assert.Equal(a.Messages.Select(x => x.Body), b.Messages.Select(x => x.Body));
            Assert.Equal(a.Outreach.Ranking.Select(x => x.ZoneId), b.Outreach.Ranking.Select(x => x.ZoneId));
        }
    }
}

public class ApprovalTests
{
    [Fact]
    public async Task Nothing_is_sent_before_approval_and_everything_is_logged_after()
    {
        var s = Scenarios.Get("hero");
        var svc = H.Service(out var ledger, out var outbox, s);
        var plan = await svc.CreateAsync(s.Context);
        Assert.Equal(PlanStatus.AwaitingApproval, plan.Status);
        Assert.Empty(outbox.Sent);

        var done = await svc.ApproveAsync(plan.PlanId, "Sam", openContingency: false, note: "ok");
        Assert.Equal(PlanStatus.Approved, done.Status);
        Assert.Equal(done.Messages.Count, outbox.Sent.Count);
        Assert.Contains(ledger.All, e => e.Action == "approved" && e.Actor == "Sam");
    }

    [Fact]
    public async Task Approval_needs_a_name_and_rejection_needs_a_reason()
    {
        var s = Scenarios.Get("hero");
        var svc = H.Service(out _, out var outbox, s);
        var plan = await svc.CreateAsync(s.Context);
        await Assert.ThrowsAsync<ArgumentException>(() => svc.ApproveAsync(plan.PlanId, "  ", false, null));
        Assert.Throws<ArgumentException>(() => svc.Reject(plan.PlanId, "Sam", ""));
        Assert.Empty(outbox.Sent);
    }

    [Fact]
    public async Task Rejected_plan_cannot_be_approved_later()
    {
        var s = Scenarios.Get("hero");
        var svc = H.Service(out _, out var outbox, s);
        var plan = await svc.CreateAsync(s.Context);
        svc.Reject(plan.PlanId, "Sam", "Wrong night");
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ApproveAsync(plan.PlanId, "Sam", false, null));
        Assert.Empty(outbox.Sent);
    }

    [Fact]
    public async Task Opening_the_hall_rebuilds_a_clean_plan_with_more_people_housed()
    {
        var s = Scenarios.Get("hero");
        var svc = H.Service(out var ledger, out _, s);
        var plan = await svc.CreateAsync(s.Context);
        var done = await svc.ApproveAsync(plan.PlanId, "Sam", openContingency: true, note: "Open the hall");
        Assert.True(done.Beds.BedsUsed > plan.Beds.BedsUsed);
        Assert.Empty(done.Violations);
        Assert.Contains(ledger.All, e => e.Action == "approved-contingency");
    }
}

public class MemoryTests
{
    [Fact]
    public void Factor_is_neutral_before_two_nights_and_is_clipped()
    {
        Assert.Equal(1.0, new ZoneStat(1, 4, 40).Factor);
        Assert.Equal(1.6, new ZoneStat(3, 2, 200).Factor);
        Assert.Equal(0.5, new ZoneStat(3, 200, 0).Factor);
        Assert.Equal(1.0, new ZoneStat(4, 10, 10).Factor);
    }

    [Fact]
    public async Task Learning_moves_an_under_reported_area_up_the_ranking_and_says_why()
    {
        var s = Scenarios.Get("hero");
        var before = await H.Plan(s, mem: new InMemoryStore());
        var mem = new InMemoryStore();
        await MemorySeeder.SeedIfEmptyAsync(mem);
        var after = await H.Plan(s, mem: mem);

        int Rank(NightPlan p, string z) => p.Outreach.Ranking.Select((r, i) => (r, i)).First(x => x.r.ZoneId == z).i;
        Assert.True(Rank(after, "Z-ANC") < Rank(before, "Z-ANC") || after.Outreach.Ranking.First(r => r.ZoneId == "Z-ANC").Score > before.Outreach.Ranking.First(r => r.ZoneId == "Z-ANC").Score);
        Assert.Contains(after.Outreach.MemoryInsights, i => i.Contains("Ancoats"));
        Assert.Empty(before.Outreach.MemoryInsights);
    }
}

public class WeatherParserTests
{
    const string Sample = """
    {"utc_offset_seconds":0,"hourly":{"time":["2026-12-10T22:00","2026-12-10T23:00","2026-12-11T00:00"],
     "temperature_2m":[1.5,0.5,null],"apparent_temperature":[-1.0,-2.0,null]}}
    """;

    [Fact]
    public void Parses_hours_and_skips_gaps_without_inventing_values()
    {
        var f = OpenMeteoClient.Parse(Sample, "Manchester", "test", live: false);
        Assert.Equal(2, f.Hours.Count);
        Assert.Equal(0.5, f.Hours[1].TempC);
        Assert.Equal(-2.0, f.Hours[1].ApparentC);
    }
}
