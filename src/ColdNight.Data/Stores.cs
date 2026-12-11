using System.Collections.Concurrent;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using ColdNight.Core;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;

namespace ColdNight.Data;

// ============================================================================================
// Memory: local JSON file (dev) and Cosmos DB (Azure). Same interface; planning code does not care.
// ============================================================================================
public sealed class JsonFileMemoryStore(string path) : IMemoryStore
{
    readonly SemaphoreSlim _gate = new(1, 1);
    public async Task<IReadOnlyDictionary<string, ZoneStat>> GetAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return Load(); } finally { _gate.Release(); }
    }
    public async Task RecordAsync(NightOutcome o, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var d = Load().ToDictionary(k => k.Key, v => v.Value);
            foreach (var z in o.Zones)
            {
                d.TryGetValue(z.ZoneId, out var cur); cur ??= new ZoneStat(0, 0, 0);
                d[z.ZoneId] = new ZoneStat(cur.Nights + 1, cur.Reported + z.Reported, cur.Found + z.Found);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(d));
        }
        finally { _gate.Release(); }
    }
    Dictionary<string, ZoneStat> Load() => File.Exists(path)
        ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, ZoneStat>>(File.ReadAllText(path)) ?? new()
        : new();
}

public static class MemorySeeder
{
    /// <summary>Seeds four synthetic past nights, only if memory is empty.</summary>
    public static async Task SeedIfEmptyAsync(IMemoryStore store, CancellationToken ct = default)
    {
        if ((await store.GetAsync(ct)).Count > 0) return;
        foreach (var n in Scenarios.PastNights()) await store.RecordAsync(n, ct);
    }
}

// ============================================================================================
// Cosmos DB (serverless). Keyless: managed identity / developer sign-in through DefaultAzureCredential.
// NOT exercised against a live account in this build. See docs/runbooks/deploy.md.
// ============================================================================================
public static class CosmosFactory
{
    public const string Database = "coldnight";
    public static CosmosClient Create(string endpoint, TokenCredential? credential = null) =>
        new(endpoint, credential ?? new DefaultAzureCredential(), new CosmosClientOptions { ApplicationName = "ColdNight" });
}

file sealed class MemoryDoc
{
    [JsonProperty("id")] public string Id { get; set; } = "";
    public int Nights { get; set; }
    public int Reported { get; set; }
    public int Found { get; set; }
}

public sealed class CosmosMemoryStore(CosmosClient client) : IMemoryStore
{
    Container C => client.GetContainer(CosmosFactory.Database, "memory");

    public async Task<IReadOnlyDictionary<string, ZoneStat>> GetAsync(CancellationToken ct = default)
    {
        var d = new Dictionary<string, ZoneStat>();
        using var it = C.GetItemQueryIterator<MemoryDoc>("SELECT * FROM c");
        while (it.HasMoreResults)
            foreach (var m in await it.ReadNextAsync(ct)) d[m.Id] = new ZoneStat(m.Nights, m.Reported, m.Found);
        return d;
    }

    public async Task RecordAsync(NightOutcome o, CancellationToken ct = default)
    {
        var cur = await GetAsync(ct);
        foreach (var z in o.Zones)
        {
            cur.TryGetValue(z.ZoneId, out var s); s ??= new ZoneStat(0, 0, 0);
            await C.UpsertItemAsync(new MemoryDoc { Id = z.ZoneId, Nights = s.Nights + 1, Reported = s.Reported + z.Reported, Found = s.Found + z.Found },
                new PartitionKey(z.ZoneId), cancellationToken: ct);
        }
    }
}

file sealed class LedgerDoc
{
    [JsonProperty("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string PlanId { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public string Detail { get; set; } = "";
}

/// <summary>Keeps entries in memory for the dashboard and writes each one to Cosmos in the background. Append only.</summary>
public sealed class CosmosLedger(CosmosClient client, Action<string>? log = null) : ILedger
{
    readonly ConcurrentQueue<LedgerEntry> _q = new();
    public IReadOnlyList<LedgerEntry> All => _q.ToArray();

    public void Add(string planId, string actor, string action, string detail)
    {
        var e = new LedgerEntry(DateTimeOffset.UtcNow, planId, actor, action, detail);
        _q.Enqueue(e);
        _ = Task.Run(async () =>
        {
            try
            {
                await client.GetContainer(CosmosFactory.Database, "ledger").CreateItemAsync(
                    new LedgerDoc { PlanId = planId, At = e.At, Actor = actor, Action = action, Detail = detail }, new PartitionKey(planId));
            }
            catch (Exception ex) { log?.Invoke($"ledger write failed: {ex.Message}"); }
        });
    }
}

file sealed class PlanDoc
{
    [JsonProperty("id")] public string Id { get; set; } = "";
    public string Status { get; set; } = "";
    public string Json { get; set; } = "";
}

/// <summary>Saves each plan (as JSON) so approvals can be audited after a restart. Failures are logged, never thrown.</summary>
public sealed class CosmosPlanArchive(CosmosClient client, Action<string>? log = null)
{
    public async Task SaveAsync(NightPlan plan)
    {
        try
        {
            await client.GetContainer(CosmosFactory.Database, "plans").UpsertItemAsync(
                new PlanDoc { Id = plan.PlanId, Status = plan.Status.ToString(), Json = System.Text.Json.JsonSerializer.Serialize(plan) },
                new PartitionKey(plan.PlanId));
        }
        catch (Exception ex) { log?.Invoke($"plan archive failed: {ex.Message}"); }
    }
}

// ============================================================================================
// Azure OpenAI / Foundry model deployment (wording polish only). Keyless by default.
// NOT exercised against a live deployment in this build.
// ============================================================================================
public sealed class AzureOpenAiModel(HttpClient http, string endpoint, string deployment, string? apiKey = null, TokenCredential? credential = null) : ILanguageModel
{
    public string Name => $"azure-openai:{deployment}";
    readonly TokenCredential _cred = credential ?? new DefaultAzureCredential();

    /// <summary>Retries throttling (429) and server errors (5xx) with the server's Retry-After or exponential back-off, up to 5 tries.</summary>
    public async Task<LlmResult> CompleteAsync(string system, string user, CancellationToken ct = default)
    {
        var url = $"{endpoint.TrimEnd('/')}/openai/deployments/{deployment}/chat/completions?api-version=2024-10-21";
        var body = System.Text.Json.JsonSerializer.Serialize(new { messages = new object[] { new { role = "system", content = system }, new { role = "user", content = user } }, temperature = 0.2, max_tokens = 220 });
        for (int attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrEmpty(apiKey)) req.Headers.Add("api-key", apiKey);
            else
            {
                var tok = await _cred.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), ct);
                req.Headers.Authorization = new("Bearer", tok.Token);
            }
            req.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            using var res = await http.SendAsync(req, ct);
            var json = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(json);
                var text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? user;
                var u = doc.RootElement.GetProperty("usage");
                return new LlmResult(text.Trim(), u.GetProperty("prompt_tokens").GetInt32(), u.GetProperty("completion_tokens").GetInt32());
            }
            bool retryable = (int)res.StatusCode == 429 || (int)res.StatusCode >= 500;
            if (!retryable || attempt >= 5) throw new HttpRequestException($"Model call failed {(int)res.StatusCode}: {json[..Math.Min(200, json.Length)]}");
            var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
            wait += TimeSpan.FromMilliseconds(Random.Shared.Next(100, 600));   // jitter: stops throttled calls retrying in lock-step
            await Task.Delay(wait > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : wait, ct);
        }
    }
}

/// <summary>If the model call fails, the plan still works: fall back to the plain fact message (tokens 0).</summary>
public sealed class ResilientModel(ILanguageModel inner, Action<string>? log = null) : ILanguageModel
{
    public string Name => inner.Name;
    public async Task<LlmResult> CompleteAsync(string system, string user, CancellationToken ct = default)
    {
        try { return await inner.CompleteAsync(system, user, ct); }
        catch (Exception ex) { log?.Invoke($"model unavailable, using fact template: {ex.Message}"); return new LlmResult(user, 0, 0); }
    }
}
