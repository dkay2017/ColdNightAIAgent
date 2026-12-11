using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ColdNight.Core;
using ColdNight.Data;

/// <summary>Runs the same ten scenarios against the DEPLOYED API and records what came back. Evidence that the cloud copy behaves like the local one.</summary>
static class LiveEval
{
    public static async Task<int> Run(string api, string outDir, string webDir)
    {
        api = api.TrimEnd('/');
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        var rows = new List<object>(); int levelOk = 0, clean = 0, total = 0;
        var health = JsonDocument.Parse(await http.GetStringAsync(api + "/api/health")).RootElement;
        string model = health.GetProperty("model").GetString() ?? "", store = health.GetProperty("store").GetString() ?? "";

        foreach (var s in Scenarios.All())
        {
            var sw = Stopwatch.StartNew();
            var res = await http.PostAsJsonAsync(api + "/api/plans", new { scenarioId = s.Id, source = "synthetic" });
            sw.Stop();
            var plan = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("plan");
            string got = plan.GetProperty("trigger").GetProperty("level").GetString()!;
            int viol = plan.GetProperty("violations").GetArrayLength();
            var m = plan.GetProperty("metrics");
            bool ok = got == s.ExpectedLevel.ToString();
            total++; if (ok) levelOk++; if (viol == 0) clean++;
            var sources = plan.GetProperty("messages").EnumerateArray().Select(x => x.GetProperty("source").GetString()).Distinct().ToArray();
            rows.Add(new
            {
                id = s.Id, expected = s.ExpectedLevel.ToString(), got, levelOk = ok, status = plan.GetProperty("status").GetString(),
                placed = plan.GetProperty("beds").GetProperty("bedsUsed").GetInt32(), unmatched = plan.GetProperty("beds").GetProperty("unmatched").GetArrayLength(),
                violations = viol, serverMs = m.GetProperty("totalMs").GetDouble(), roundTripMs = Math.Round(sw.Elapsed.TotalMilliseconds),
                llmCalls = m.GetProperty("llmCalls").GetInt32(), llmRejected = m.GetProperty("llmRejected").GetInt32(),
                promptTokens = m.GetProperty("promptTokens").GetInt32(), completionTokens = m.GetProperty("completionTokens").GetInt32(),
                costUsd = m.GetProperty("estimatedCostUsd").GetDouble(), messageSources = sources
            });
        }

        // Hero flow on the cloud copy: nothing sent before approval, approval needs a name, approve with hall, outcome, memory, ledger.
        var hero = JsonDocument.Parse(await (await http.PostAsJsonAsync(api + "/api/plans", new { scenarioId = "hero" })).Content.ReadAsStringAsync()).RootElement.GetProperty("plan");
        string id = hero.GetProperty("planId").GetString()!; int before = hero.GetProperty("beds").GetProperty("bedsUsed").GetInt32();
        var noName = await http.PostAsJsonAsync($"{api}/api/plans/{id}/approve", new { approver = "", openContingency = true });
        var appr = JsonDocument.Parse(await (await http.PostAsJsonAsync($"{api}/api/plans/{id}/approve", new { approver = "Live evaluation", openContingency = true, note = "live eval" })).Content.ReadAsStringAsync()).RootElement.GetProperty("plan");
        var oc = await http.PostAsync($"{api}/api/plans/{id}/outcome", null);
        var ledger = JsonDocument.Parse(await http.GetStringAsync($"{api}/api/ledger?planId={id}")).RootElement;
        var memory = JsonDocument.Parse(await http.GetStringAsync($"{api}/api/memory")).RootElement;
        var flow = new
        {
            planId = id, approvalWithoutNameRefused = (int)noName.StatusCode == 400, placedBefore = before,
            placedAfterHall = appr.GetProperty("beds").GetProperty("bedsUsed").GetInt32(), status = appr.GetProperty("status").GetString(),
            outcomeRecorded = oc.IsSuccessStatusCode, ledgerEntries = ledger.GetArrayLength(), memoryAreas = memory.GetArrayLength()
        };

        // Real weather through the cloud API
        object? replay = null, live = null;
        try
        {
            var rp = JsonDocument.Parse(await (await http.PostAsJsonAsync(api + "/api/plans", new { scenarioId = "hero", source = "replay" })).Content.ReadAsStringAsync()).RootElement.GetProperty("plan");
            replay = new { level = rp.GetProperty("trigger").GetProperty("level").GetString(), minTempC = rp.GetProperty("trigger").GetProperty("minTempC").GetDouble(), placed = rp.GetProperty("beds").GetProperty("bedsUsed").GetInt32() };
            var lv = JsonDocument.Parse(await (await http.PostAsJsonAsync(api + "/api/plans", new { scenarioId = "hero", source = "live" })).Content.ReadAsStringAsync()).RootElement.GetProperty("plan");
            live = new { level = lv.GetProperty("trigger").GetProperty("level").GetString(), minTempC = lv.GetProperty("trigger").GetProperty("minTempC").GetDouble() };
        }
        catch (Exception ex) { replay = new { error = ex.Message }; }

        var report = new { generatedAt = DateTimeOffset.UtcNow, api, model, store, scenarios = rows, scenariosRun = total, levelCorrect = levelOk, zeroViolations = clean, heroFlow = flow, replay, liveForecast = live };
        var opts = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var json = JsonSerializer.Serialize(report, opts);
        Directory.CreateDirectory(outDir); Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(outDir, "live-eval.json"), json);
        File.WriteAllText(Path.Combine(webDir, "live-eval.json"), json);

        var md = new StringBuilder();
        md.AppendLine($"# Live evaluation against the deployed API — {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC\n{api}\nModel: {model} · Store: {store}\n");
        md.AppendLine($"Correct trigger level {levelOk}/{total} · zero rule violations {clean}/{total}\n");
        md.AppendLine("| Scenario | Expected | Got | Placed | Not placed | Violations | Server ms | Round trip ms | AI calls | Rejected | Tokens in/out | Msg source |\n|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (dynamic r in rows) md.AppendLine($"| {r.id} | {r.expected} | {r.got} | {r.placed} | {r.unmatched} | {r.violations} | {r.serverMs} | {r.roundTripMs} | {r.llmCalls} | {r.llmRejected} | {r.promptTokens}/{r.completionTokens} | {string.Join(",", r.messageSources)} |");
        md.AppendLine($"\nHero flow: approval without a name refused = {flow.approvalWithoutNameRefused}; placed {flow.placedBefore} → {flow.placedAfterHall} after the hall; status {flow.status}; outcome recorded = {flow.outcomeRecorded}; ledger entries {flow.ledgerEntries}; memory areas {flow.memoryAreas}.");
        File.WriteAllText(Path.Combine(outDir, "live-eval.md"), md.ToString());
        Console.WriteLine(md.ToString());
        return levelOk == total && clean == total && flow.approvalWithoutNameRefused ? 0 : 1;
    }
}
