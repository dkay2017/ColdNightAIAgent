using System.Globalization;
using System.Text.Json;
using ColdNight.Core;

namespace ColdNight.Data;

/// <summary>Open-Meteo forecast and archive client (free, no key). One parser serves live forecasts and replayed real nights.</summary>
public sealed class OpenMeteoClient(HttpClient http)
{
    public const double ManchesterLat = 53.4808, ManchesterLon = -2.2426;

    public async Task<Forecast> GetForecastAsync(double lat = ManchesterLat, double lon = ManchesterLon, int days = 5, CancellationToken ct = default)
    {
        var url = string.Create(CultureInfo.InvariantCulture,
            $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&hourly=temperature_2m,apparent_temperature&forecast_days={days}&timezone=Europe%2FLondon");
        var json = await http.GetStringAsync(url, ct);
        return Parse(json, "Manchester", "Open-Meteo forecast API", live: true);
    }

    /// <summary>Real past weather, for replaying a real cold night.</summary>
    public async Task<Forecast> GetArchiveAsync(DateOnly start, DateOnly end, double lat = ManchesterLat, double lon = ManchesterLon, CancellationToken ct = default)
    {
        var url = string.Create(CultureInfo.InvariantCulture,
            $"https://archive-api.open-meteo.com/v1/archive?latitude={lat}&longitude={lon}&start_date={start:yyyy-MM-dd}&end_date={end:yyyy-MM-dd}&hourly=temperature_2m,apparent_temperature&timezone=Europe%2FLondon");
        var json = await http.GetStringAsync(url, ct);
        return Parse(json, "Manchester", $"Open-Meteo archive API ({start:yyyy-MM-dd} to {end:yyyy-MM-dd})", live: false);
    }

    public static Forecast Parse(string json, string location, string source, bool live)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        int offsetSec = root.TryGetProperty("utc_offset_seconds", out var o) ? o.GetInt32() : 0;
        var offset = TimeSpan.FromSeconds(offsetSec);
        var h = root.GetProperty("hourly");
        var times = h.GetProperty("time").EnumerateArray().ToArray();
        var temp = h.GetProperty("temperature_2m").EnumerateArray().ToArray();
        var app = h.TryGetProperty("apparent_temperature", out var a) ? a.EnumerateArray().ToArray() : temp;
        var hours = new List<HourlyForecast>();
        for (int i = 0; i < times.Length; i++)
        {
            if (temp[i].ValueKind == JsonValueKind.Null) continue;   // archive can have gaps: skip, never invent
            var t = DateTime.ParseExact(times[i].GetString()!, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
            double ap = app[i].ValueKind == JsonValueKind.Null ? temp[i].GetDouble() : app[i].GetDouble();
            hours.Add(new HourlyForecast(new DateTimeOffset(t, offset), temp[i].GetDouble(), ap));
        }
        return new Forecast(location, hours, source, live);
    }
}
