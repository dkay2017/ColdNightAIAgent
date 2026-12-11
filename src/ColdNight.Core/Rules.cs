namespace ColdNight.Core;

/// <summary>Deterministic rules. No AI in this file: "AI reasons, code decides, a person approves".</summary>
public static class TriggerRule
{
    public static TriggerDecision Evaluate(Forecast? forecast, DateOnly tonight, TriggerPolicy policy)
    {
        if (forecast is null || forecast.Hours.Count == 0)
            return new TriggerDecision(Level.Watch, double.NaN, double.NaN, 0, 0, null,
                "Forecast unavailable. Fail-safe: treat as WATCH and ask the coordinator to decide manually.", true);

        // Night N runs from NightStartHour on day N to NightEndHour on day N+1.
        var nights = new List<(DateOnly Night, double Min, double MinApp, int HoursBelow, DateTimeOffset? First)>();
        for (int i = 0; i < 4; i++)
        {
            var day = tonight.AddDays(i);
            var hrs = forecast.Hours.Where(h => InNight(h.Time, day, policy)).ToList();
            if (hrs.Count == 0) break;
            var below = hrs.Where(h => h.TempC <= policy.SwepThresholdC).ToList();
            nights.Add((day, hrs.Min(h => h.TempC), hrs.Min(h => h.ApparentC), below.Count,
                below.Count > 0 ? below.Min(h => h.Time) : null));
        }
        if (nights.Count == 0)
            return new TriggerDecision(Level.Watch, double.NaN, double.NaN, 0, 0, null,
                "Forecast does not cover tonight. Fail-safe WATCH.", true);

        var t = nights[0];
        int consecutive = 0;
        foreach (var n in nights) { if (n.Min <= policy.SwepThresholdC) consecutive++; else break; }

        Level level;
        if (t.Min <= policy.SevereThresholdC && consecutive >= policy.ConsecutiveNights) level = Level.Severe;
        else if (consecutive >= policy.ConsecutiveNights && t.Min <= policy.SwepThresholdC) level = Level.Swep;
        else if (t.Min <= policy.WatchThresholdC || nights.Skip(1).Any(n => n.Min <= policy.SwepThresholdC)) level = Level.Watch;
        else level = Level.None;

        string why = level switch
        {
            Level.Severe => $"Tonight's low {t.Min:0.#}°C is at or below {policy.SevereThresholdC:0.#}°C (severe) with {consecutive} night(s) at or below {policy.SwepThresholdC:0.#}°C.",
            Level.Swep => $"Tonight's low {t.Min:0.#}°C is at or below {policy.SwepThresholdC:0.#}°C for {consecutive} consecutive night(s); policy needs {policy.ConsecutiveNights}.",
            Level.Watch => $"Low {t.Min:0.#}°C is near the trigger (watch at {policy.WatchThresholdC:0.#}°C, or a later night is below {policy.SwepThresholdC:0.#}°C). Not yet an emergency activation.",
            _ => $"Low {t.Min:0.#}°C is above the watch threshold. No activation."
        };
        return new TriggerDecision(level, t.Min, t.MinApp, t.HoursBelow, consecutive, t.First, why);
    }

    public static bool InNight(DateTimeOffset time, DateOnly night, TriggerPolicy p)
    {
        var start = new DateTimeOffset(night.ToDateTime(new TimeOnly(p.NightStartHour, 0)), time.Offset);
        var end = start.AddHours(24 - p.NightStartHour + p.NightEndHour);
        return time >= start && time < end;
    }
}

public static class Geo
{
    public static double Km(Zone a, Zone b)
    {
        const double R = 6371;
        double dLat = Rad(b.Lat - a.Lat), dLon = Rad(b.Lon - a.Lon);
        double h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                   Math.Cos(Rad(a.Lat)) * Math.Cos(Rad(b.Lat)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return Math.Round(2 * R * Math.Asin(Math.Sqrt(h)), 2);
    }
    static double Rad(double d) => d * Math.PI / 180;
}

public static class Priority
{
    /// <summary>Who gets a bed first. Transparent additive score, documented in docs/04-architecture.md.</summary>
    public static double Score(RoughSleeper p, TriggerDecision t)
    {
        double s = 10;
        if (p.HealthRisk) s += 100;                 // top tier: a health flag always outranks every other factor combined (max others = 60)
        if (p.Age >= 60) s += 15;
        if (p.Gender == Gender.Woman) s += 10;      // safety on the street, not frailty
        if (p.NeedsAccessible) s += 10;
        s += Math.Min(p.NightsOutside, 5) * 2;      // cumulative exposure
        if (t.Level == Level.Severe) s += 5;
        return s;
    }
}
