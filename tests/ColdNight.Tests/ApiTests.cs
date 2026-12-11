using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ColdNight.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace ColdNight.Tests;

/// <summary>Goes through the real HTTP pipeline (routing, JSON serialisation, approval gate). Found-by-live-evaluation regression: the
/// "forecast feed down" night returned HTTP 500 because NaN temperatures cannot be serialised by default.</summary>
public class ApiTests : IClassFixture<ApiTests.Factory>
{
    public sealed class Factory : WebApplicationFactory<Program>
    {
        public Factory()
        {
            // Local, offline: no Cosmos, no model. Memory in a throw-away file.
            Environment.SetEnvironmentVariable("MEMORY_PATH", Path.Combine(Path.GetTempPath(), $"cn-test-mem-{Guid.NewGuid():N}.json"));
            Environment.SetEnvironmentVariable("COSMOS__ENDPOINT", null);
            Environment.SetEnvironmentVariable("MODEL__ENDPOINT", null);
        }
    }

    readonly HttpClient _c;
    public ApiTests(Factory f) => _c = f.CreateClient();

    [Fact]
    public async Task Every_scenario_returns_200_and_valid_json_including_forecast_down()
    {
        foreach (var s in Scenarios.All())
        {
            var res = await _c.PostAsJsonAsync("/api/plans", new { scenarioId = s.Id, source = "synthetic" });
            Assert.True(res.StatusCode == HttpStatusCode.OK, $"{s.Id} returned {(int)res.StatusCode}");
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(s.ExpectedLevel.ToString(), doc.RootElement.GetProperty("plan").GetProperty("trigger").GetProperty("level").GetString());
        }
    }

    [Fact]
    public async Task Approval_without_a_name_is_refused_over_http_and_nothing_is_approved()
    {
        var plan = await (await _c.PostAsJsonAsync("/api/plans", new { scenarioId = "hero" })).Content.ReadFromJsonAsync<JsonElement>();
        var id = plan.GetProperty("plan").GetProperty("planId").GetString();
        var bad = await _c.PostAsJsonAsync($"/api/plans/{id}/approve", new { approver = "", openContingency = true });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var again = await (await _c.GetAsync($"/api/plans/{id}")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("AwaitingApproval", again.GetProperty("plan").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Hall_approval_then_outcome_teaches_memory()
    {
        var plan = await (await _c.PostAsJsonAsync("/api/plans", new { scenarioId = "hero" })).Content.ReadFromJsonAsync<JsonElement>();
        var id = plan.GetProperty("plan").GetProperty("planId").GetString();
        var ok = await _c.PostAsJsonAsync($"/api/plans/{id}/approve", new { approver = "Test", openContingency = true, note = "t" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _c.PostAsync($"/api/plans/{id}/outcome", null)).StatusCode);
        var mem = await _c.GetFromJsonAsync<JsonElement>("/api/memory");
        Assert.True(mem.GetArrayLength() > 0);
    }
}
