using System.Text.Json;
using System.Text.Json.Serialization;
using ColdNight.Core;
using ColdNight.Data;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using OpenTelemetry.Trace;

// Cold Night API. One process: the orchestrator, the approval gate, the ledger and memory.
//   Local:  dotnet run --project src/ColdNight.App        (also serves ./web at /)
//   Azure:  Container App (see infra/). Scheduled check: the same image with `--watch`.

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals;   // a missing forecast gives NaN temperatures; they must serialize (found by the live evaluation)
});
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
builder.Services.AddHttpClient();
// Traces and metrics to Application Insights when a connection string is present (set by infra/). One span per agent, source "ColdNight.Agents".
if (!string.IsNullOrEmpty(cfg["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    builder.Services.AddOpenTelemetry().UseAzureMonitor(o => o.Credential = new Azure.Identity.DefaultAzureCredential()).WithTracing(t => t.AddSource("ColdNight.Agents"));

// ---- choose implementations from configuration --------------------------------------------------
string? cosmosEp = cfg["COSMOS:ENDPOINT"];
string? modelEp = cfg["MODEL:ENDPOINT"], modelDep = cfg["MODEL:DEPLOYMENT"], modelKey = cfg["MODEL:KEY"];
var policy = new TriggerPolicy(
    SwepThresholdC: cfg.GetValue("TRIGGER:SWEP_C", 0.0), SevereThresholdC: cfg.GetValue("TRIGGER:SEVERE_C", -4.0),
    WatchThresholdC: cfg.GetValue("TRIGGER:WATCH_C", 2.0), ConsecutiveNights: cfg.GetValue("TRIGGER:NIGHTS", 1));
var pricing = new ModelPricing(cfg.GetValue("PRICE:IN_PER_M", 0.15), cfg.GetValue("PRICE:OUT_PER_M", 0.60));

Microsoft.Azure.Cosmos.CosmosClient? cosmos = string.IsNullOrEmpty(cosmosEp) ? null : CosmosFactory.Create(cosmosEp);
builder.Services.AddSingleton<IMemoryStore>(_ => cosmos is not null ? new CosmosMemoryStore(cosmos)
    : new JsonFileMemoryStore(cfg["MEMORY_PATH"] ?? Path.Combine(AppContext.BaseDirectory, "data", "memory.json")));
builder.Services.AddSingleton<ILedger>(sp => cosmos is not null
    ? new CosmosLedger(cosmos, m => sp.GetRequiredService<ILogger<Program>>().LogWarning("{m}", m))
    : new InMemoryLedger());
builder.Services.AddSingleton<IOutbox, SimulatedOutbox>();
builder.Services.AddSingleton<ILanguageModel>(sp =>
{
    if (string.IsNullOrEmpty(modelEp) || string.IsNullOrEmpty(modelDep)) return new OfflineModel();
    var log = sp.GetRequiredService<ILogger<Program>>();
    return new ResilientModel(new AzureOpenAiModel(sp.GetRequiredService<IHttpClientFactory>().CreateClient(), modelEp, modelDep, modelKey), m => log.LogWarning("{m}", m));
});
builder.Services.AddSingleton(sp => new NightOrchestrator(sp.GetRequiredService<ILanguageModel>(), sp.GetRequiredService<IMemoryStore>(), sp.GetRequiredService<ILedger>(), policy, pricing));
builder.Services.AddSingleton(sp => new PlanService(sp.GetRequiredService<NightOrchestrator>(), sp.GetRequiredService<ILedger>(), sp.GetRequiredService<IOutbox>(), sp.GetRequiredService<IMemoryStore>()));
builder.Services.AddSingleton(sp => cosmos is null ? null! : new CosmosPlanArchive(cosmos));

var app = builder.Build();
app.UseCors();

await MemorySeeder.SeedIfEmptyAsync(app.Services.GetRequiredService<IMemoryStore>());

// ---- scheduled mode: the Container Apps Job runs `--watch` and exits ---------------------------------------
if (args.Contains("--watch"))
{
    using var http = new HttpClient();
    var f = await new OpenMeteoClient(http).GetForecastAsync();
    var d = TriggerRule.Evaluate(f, DateOnly.FromDateTime(DateTime.UtcNow), policy);
    Console.WriteLine($"WATCH {DateTimeOffset.UtcNow:u} level={d.Level} low={d.MinTempC}C :: {d.Rationale}");
    if (d.Level >= Level.Swep)
    {
        var svc = app.Services.GetRequiredService<PlanService>();
        var hero = Scenarios.WithForecast(Scenarios.Get("hero"), f, DateOnly.FromDateTime(DateTime.UtcNow));
        var plan = await svc.CreateAsync(hero.Context);
        Console.WriteLine($"PLAN {plan.PlanId} status={plan.Status} placed={plan.Beds.BedsUsed} unmatched={plan.Beds.Unmatched.Count} - waiting for coordinator approval");
    }
    return;
}

var plans = app.Services.GetRequiredService<PlanService>();
var memory = app.Services.GetRequiredService<IMemoryStore>();
var ledger = app.Services.GetRequiredService<ILedger>();
var archive = app.Services.GetService<CosmosPlanArchive>();
var model = app.Services.GetRequiredService<ILanguageModel>();
var httpf = app.Services.GetRequiredService<IHttpClientFactory>();

// ---- API -------------------------------------------------------------------------------------------------------------
app.MapGet("/api/health", () => new
{
    status = "ok", model = model.Name, store = cosmos is null ? "local" : "cosmos",
    trigger = new { policy.WatchThresholdC, policy.SwepThresholdC, policy.SevereThresholdC, policy.ConsecutiveNights },
    time = DateTimeOffset.UtcNow
});

app.MapGet("/api/scenarios", () => Scenarios.All().Select(s => new
{
    s.Id, s.Title, s.Note, expectedLevel = s.ExpectedLevel, people = s.Context.People.Length,
    beds = s.Context.Shelters.Where(x => !x.NeedsApprovalToOpen).Sum(x => x.Beds)
}));

app.MapPost("/api/plans", async (CreatePlanRequest req, CancellationToken ct) =>
{
    Scenario sc;
    try { sc = Scenarios.Get(req.ScenarioId ?? "hero"); } catch { return Results.BadRequest(new { error = "Unknown scenario" }); }
    try
    {
        if (req.Source == "live")
            sc = Scenarios.WithForecast(sc, await new OpenMeteoClient(httpf.CreateClient()).GetForecastAsync(ct: ct), DateOnly.FromDateTime(DateTime.UtcNow));
        else if (req.Source == "replay")
        {
            var night = new DateOnly(2022, 12, 12);
            sc = Scenarios.WithForecast(sc, await new OpenMeteoClient(httpf.CreateClient()).GetArchiveAsync(night, night.AddDays(4), ct: ct), night);
        }
    }
    catch (Exception ex) { return Results.Problem("Weather feed unavailable: " + ex.Message, statusCode: 502); }
    var plan = await plans.CreateAsync(sc.Context, ct, sc.Policy);
    if (archive is not null) await archive.SaveAsync(plan);
    return Results.Ok(View(plan, sc.Context));
});

app.MapGet("/api/plans/{id}", (string id) =>
    plans.Get(id) is { } p ? Results.Ok(View(p, plans.GetContext(id)!)) : Results.NotFound());

app.MapPost("/api/plans/{id}/approve", async (string id, ApproveRequest r, CancellationToken ct) =>
{
    try
    {
        var p = await plans.ApproveAsync(id, r.Approver ?? "", r.OpenContingency, r.Note, ct);
        if (archive is not null) await archive.SaveAsync(p);
        return Results.Ok(View(p, plans.GetContext(id)!));
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException) { return Results.BadRequest(new { error = ex.Message }); }
});

app.MapPost("/api/plans/{id}/reject", (string id, RejectRequest r) =>
{
    try { var p = plans.Reject(id, r.Approver ?? "", r.Reason ?? ""); return Results.Ok(View(p, plans.GetContext(id)!)); }
    catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException) { return Results.BadRequest(new { error = ex.Message }); }
});

// Close the loop: what actually happened tonight. In this demo the "truth" is the synthetic people per area.
app.MapPost("/api/plans/{id}/outcome", async (string id, CancellationToken ct) =>
{
    var p = plans.Get(id); var c = plans.GetContext(id);
    if (p is null || c is null) return Results.NotFound();
    if (p.Status != PlanStatus.Approved || p.Trigger.Level == Level.None) return Results.BadRequest(new { error = "Only an approved, activated plan can record an outcome." });
    var zones = c.Zones.Select(z => new ZoneOutcome(z.Id, c.Reports.Where(r => r.Zone == z.Id).Sum(r => r.EstimatedPeople), c.People.Count(x => x.Zone == z.Id))).ToList();
    var o = new NightOutcome(c.Date, zones, p.Beds.BedsOpen, p.Beds.BedsUsed);
    await plans.LearnAsync(o, id, ct);
    return Results.Ok(new { recorded = true, zones = zones.Count, bedsOffered = o.BedsOffered, bedsUsed = o.BedsUsed });
});

app.MapGet("/api/ledger", (string? planId) => ledger.All.Where(e => planId is null || e.PlanId == planId).OrderBy(e => e.At));

app.MapGet("/api/memory", async (CancellationToken ct) =>
{
    var m = await memory.GetAsync(ct);
    return Scenarios.Zones.Where(z => m.ContainsKey(z.Id)).Select(z => new { zone = z.Name, m[z.Id].Nights, m[z.Id].Reported, m[z.Id].Found, factor = Math.Round(m[z.Id].Factor, 2) });
});

// ---- static pages (local run): serve ./web ---------------------------------------------------------------------------------
string? web = cfg["WEB_ROOT"] ?? FindWeb();
if (web is not null && Directory.Exists(web))
{
    var fp = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(web);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fp });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = fp });
    app.MapGet("/api/evidence/latest", () =>
    {
        var f = Path.Combine(web, "evidence", "latest.json");
        return File.Exists(f) ? Results.Content(File.ReadAllText(f), "application/json") : Results.NotFound(new { error = "Run the evaluation first: scripts/evidence.ps1" });
    });
}

app.Run();

// =================================================================================================
static object View(NightPlan p, NightContext c) => new
{
    plan = p,
    context = new
    {
        c.Title, c.Date, c.CoordinatorName,
        zones = c.Zones.ToDictionary(z => z.Id, z => z.Name),
        shelters = c.Shelters.ToDictionary(s => s.Id, s => new { s.Name, s.Beds, s.AcceptsPets, s.Accessible, s.WomenOnly, s.NeedsApprovalToOpen }),
        people = c.People.ToDictionary(x => x.Id, x => new { zone = x.Zone, x.Age, x.Gender, pet = x.HasPet, stepFree = x.NeedsAccessible, healthFlag = x.HealthRisk, x.NightsOutside }),
        forecast = c.Forecast is null ? null : new { c.Forecast.Source, c.Forecast.IsLive, nights = NightLows(c) }
    }
};

static object[] NightLows(NightContext c) =>
    Enumerable.Range(0, 4).Select(i => c.Date.AddDays(i)).Select(d =>
    {
        var hrs = c.Forecast!.Hours.Where(h => TriggerRule.InNight(h.Time, d, new TriggerPolicy())).ToList();
        return hrs.Count == 0 ? null! : (object)new { night = d, lowC = hrs.Min(h => h.TempC) };
    }).Where(x => x is not null).ToArray();

static string? FindWeb()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null) { var w = Path.Combine(d.FullName, "web"); if (File.Exists(Path.Combine(d.FullName, "ColdNight.sln")) && Directory.Exists(w)) return w; d = d.Parent; }
    return null;
}

record CreatePlanRequest(string? ScenarioId, string? Source);
record ApproveRequest(string? Approver, bool OpenContingency, string? Note);
record RejectRequest(string? Approver, string? Reason);

// Makes the entry point visible to the API tests (WebApplicationFactory).
public partial class Program { }
