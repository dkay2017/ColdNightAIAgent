namespace ColdNight.Core;

public enum Level { None = 0, Watch = 1, Swep = 2, Severe = 3 }
public enum Gender { Man, Woman, NonBinary }
public enum PlanStatus { AwaitingApproval, Approved, Rejected }
public enum TransferMode { Walk, Van, AccessibleVan }

public sealed record Zone(string Id, string Name, double Lat, double Lon);

public sealed record HourlyForecast(DateTimeOffset Time, double TempC, double ApparentC);

public sealed record Forecast(string Location, IReadOnlyList<HourlyForecast> Hours, string Source, bool IsLive);

/// <summary>Council-set trigger. Councils differ, so every value is configurable. VERIFY locally (see docs/07-open-items.md).</summary>
public sealed record TriggerPolicy(
    double WatchThresholdC = 2.0,
    double SwepThresholdC = 0.0,
    double SevereThresholdC = -4.0,
    int ConsecutiveNights = 1,
    int NightStartHour = 18,
    int NightEndHour = 8);

public sealed record TriggerDecision(
    Level Level, double MinTempC, double MinApparentC, int HoursBelowSwep,
    int ConsecutiveNightsBelow, DateTimeOffset? FirstBelow, string Rationale, bool ForecastMissing = false);

public sealed record RoughSleeper(
    string Id, string Zone, int Age, Gender Gender, bool HasPet, bool NeedsAccessible,
    bool HealthRisk, int NightsOutside);

public sealed record Shelter(
    string Id, string Name, string Zone, int Beds, bool AcceptsPets, bool Accessible,
    bool WomenOnly, bool NeedsApprovalToOpen);

public sealed record StreetReport(string Zone, int EstimatedPeople, double HoursAgo, double Confidence, string Source);

public sealed record Team(string Id, string Name, int HoursAvailable);
public sealed record Van(string Id, int Capacity, bool Accessible);

/// <summary>Everything the agents need for one night. Synthetic except the forecast.</summary>
public sealed record NightContext(
    string ScenarioId, string Title, DateOnly Date, Zone[] Zones, Forecast? Forecast,
    RoughSleeper[] People, Shelter[] Shelters, StreetReport[] Reports,
    Team[] Teams, Van[] Vans, string CoordinatorName);

// ---- Agent outputs -------------------------------------------------------

public sealed record Assignment(string PersonId, string ShelterId, double DistanceKm, double Priority);
public sealed record Unmatched(string PersonId, double Priority, string Reason);

public sealed record BedPlan(
    IReadOnlyList<Assignment> Assignments, IReadOnlyList<Unmatched> Unmatched,
    int BedsOpen, int BedsUsed, IReadOnlyList<string> OpenedShelters);

public sealed record ZoneRank(string ZoneId, string ZoneName, double Score, double ExpectedPeople, double MemoryFactor, string Why);
public sealed record OutreachStop(string ZoneId, string ZoneName, int EtaMinutes);
public sealed record OutreachRoute(string TeamId, IReadOnlyList<OutreachStop> Stops);
public sealed record OutreachPlan(IReadOnlyList<ZoneRank> Ranking, IReadOnlyList<OutreachRoute> Routes, IReadOnlyList<string> MemoryInsights);

public sealed record Transfer(string PersonId, string FromZone, string ShelterId, double DistanceKm, TransferMode Mode, string VanId, int DepartMinutesAfterStart);
public sealed record KitPlan(int SleepingBags, int ThermalPacks, int HotDrinkRounds, int VanTrips);
public sealed record TransportPlan(IReadOnlyList<Transfer> Transfers, KitPlan Kit);

public sealed record Message(string Audience, string Channel, string Body, bool Verified, string Source);

public sealed record RunMetrics(
    IReadOnlyDictionary<string, double> AgentMs, double TotalMs, int PromptTokens, int CompletionTokens,
    double EstimatedCostUsd, int LlmCalls, int LlmRejected);

public sealed record NightPlan(
    string PlanId, string ScenarioId, string Title, string Coordinator, DateTimeOffset CreatedAt,
    TriggerDecision Trigger, BedPlan Beds, OutreachPlan Outreach, TransportPlan Transport,
    IReadOnlyList<Message> Messages, IReadOnlyList<string> Violations,
    PlanStatus Status, string? ContingencyProposal, int ContingencyBedsAvailable,
    RunMetrics Metrics, IReadOnlyList<string> Notes);

public sealed record LedgerEntry(DateTimeOffset At, string PlanId, string Actor, string Action, string Detail);

// ---- Learning -----------------------------------------------------------

public sealed record ZoneOutcome(string ZoneId, int Reported, int Found);
public sealed record NightOutcome(DateOnly Date, IReadOnlyList<ZoneOutcome> Zones, int BedsOffered, int BedsUsed);
