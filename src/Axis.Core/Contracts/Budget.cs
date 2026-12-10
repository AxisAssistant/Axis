using System.Text.RegularExpressions;

namespace Axis.Core.Contracts;

public enum BudgetUnit
{
    /// <summary>Number of external AI calls. Exact, because Axis counts them.</summary>
    Calls,

    /// <summary>Cost in yen, computed from token counts and the prices the user entered.</summary>
    Yen,

    /// <summary>Share of a provider plan, estimated from call counts. Never the provider's real remaining quota.</summary>
    PlanPercent
}

public enum BudgetPeriod
{
    Day,
    Week,
    Month,

    /// <summary>One background task. Calls made outside a task are not counted against per-task limits.</summary>
    Task
}

/// <summary>
/// A limit the user set. Call and yen limits have a <see cref="Period"/> and no provider; a plan-percent limit has a
/// <see cref="Provider"/> and no period (it uses the period of that provider's <see cref="BudgetPlan"/>).
/// </summary>
public sealed record BudgetLimit(BudgetUnit Unit, BudgetPeriod? Period, string? Provider, decimal Amount)
{
    public static BudgetLimit ForCalls(BudgetPeriod period, long calls) => new(BudgetUnit.Calls, period, null, calls);
    public static BudgetLimit ForYen(BudgetPeriod period, decimal yen) => new(BudgetUnit.Yen, period, null, yen);
    public static BudgetLimit ForPlanPercent(string provider, decimal percent) => new(BudgetUnit.PlanPercent, null, provider, percent);
}

/// <summary>The user's description of a provider plan: how many calls in <see cref="Period"/> count as 100%.</summary>
public sealed record BudgetPlan(string Provider, BudgetPeriod Period, long CallsAtFullUsage);

/// <summary>Prices the user entered for one model. Axis never fetches prices or exchange rates.</summary>
public sealed record BudgetPrice(string Provider, string Model, decimal InputYenPerMillionTokens, decimal OutputYenPerMillionTokens)
{
    public decimal CostYen(long inputTokens, long outputTokens) =>
        (inputTokens * InputYenPerMillionTokens + outputTokens * OutputYenPerMillionTokens) / 1_000_000m;
}

/// <summary>One external AI call. Token counts and cost are null when they are not known.</summary>
public sealed record BudgetUsageRecord(
    long Id,
    string Provider,
    string Model,
    long? TaskId,
    long? InputTokens,
    long? OutputTokens,
    decimal? CostYen,
    DateTimeOffset CreatedUtc);

public sealed record BudgetUsageTotals(long Calls, decimal KnownCostYen, long UnknownCostCalls);

/// <summary>
/// What an adapter tells the budget gate before it calls an external AI. The token estimates should be upper
/// bounds (for example prompt tokens and the output token cap); leave them null when they are not known.
/// </summary>
public sealed record BudgetRequest(
    string Provider,
    string Model,
    long? TaskId = null,
    long? EstimatedInputTokens = null,
    long? EstimatedOutputTokens = null);

public sealed record BudgetActualUsage(long? InputTokens, long? OutputTokens);

public enum BudgetConfirmationKind
{
    LimitReached,

    /// <summary>A yen limit is set, but the cost of the call cannot be estimated before it is made.</summary>
    CostUnknown
}

/// <summary><see cref="Text"/> is written by Axis from numbers and validated names only, never by a model.</summary>
public sealed record BudgetConfirmationReason(BudgetConfirmationKind Kind, BudgetLimit Limit, string Text);

public sealed record BudgetConfirmation(BudgetRequest Request, IReadOnlyList<BudgetConfirmationReason> Reasons);

/// <summary>Asks the user whether one call may go over the budget. Approving never changes a saved limit.</summary>
public interface IBudgetApproval
{
    Task<bool> RequestAsync(BudgetConfirmation confirmation, CancellationToken cancellationToken);
}

public enum BudgetAuthorizationOutcome
{
    /// <summary>Within every limit (or no limit is set).</summary>
    Allowed,

    /// <summary>Over a limit; the user allowed this one call.</summary>
    AllowedOnceByUser,

    Denied
}

public sealed record BudgetAuthorization(
    BudgetAuthorizationOutcome Outcome,
    long? UsageId,
    IReadOnlyList<BudgetConfirmationReason> Reasons)
{
    public bool IsAllowed => Outcome is BudgetAuthorizationOutcome.Allowed or BudgetAuthorizationOutcome.AllowedOnceByUser;
}

/// <summary>
/// What external AI adapters use. It can check and record usage, and deliberately has nothing that changes a
/// limit, plan or price: only the user changes those, through the /budget commands.
/// </summary>
public interface IBudgetGate
{
    /// <summary>
    /// Must be called before every external AI call. The call may be made only when the result
    /// <see cref="BudgetAuthorization.IsAllowed"/>; an allowed call is recorded here, before it is made.
    /// A recorded call is never taken back, even if the adapter then fails before reaching the provider: counting
    /// too much only causes an extra confirmation, while a way to remove records could be used to count too little.
    /// After such a failure, report (0, 0) with <see cref="RecordActualUsage"/> so no cost stays on the record.
    /// </summary>
    Task<BudgetAuthorization> AuthorizeAsync(BudgetRequest request, IBudgetApproval approval, CancellationToken cancellationToken);

    /// <summary>Replaces the estimate with what the provider reported after the call.</summary>
    void RecordActualUsage(long usageId, BudgetActualUsage actual);
}

public interface IBudgetStore
{
    IReadOnlyList<BudgetLimit> ListLimits();
    void SetLimit(BudgetLimit limit);
    bool RemoveLimit(BudgetUnit unit, BudgetPeriod? period, string? provider);

    IReadOnlyList<BudgetPlan> ListPlans();
    void SetPlan(BudgetPlan plan);

    /// <summary>Removes the plan and the plan-percent limit that depended on it.</summary>
    bool RemovePlan(string provider);

    IReadOnlyList<BudgetPrice> ListPrices();

    /// <summary>
    /// Saves the price and gives a cost to earlier calls of this model whose cost was unknown but whose token
    /// counts are known. Costs that are already recorded stay as they are.
    /// </summary>
    void SetPrice(BudgetPrice price);
    bool RemovePrice(string provider, string model);

    /// <summary>
    /// Records one call. When <paramref name="costYen"/> is null but both token counts are known, the cost is taken
    /// from the stored price if there is one, in the same transaction as the insert.
    /// </summary>
    BudgetUsageRecord AddUsage(
        string provider,
        string model,
        long? taskId,
        long? inputTokens,
        long? outputTokens,
        decimal? costYen,
        DateTimeOffset createdUtc);

    BudgetUsageRecord? GetUsage(long id);

    /// <summary>
    /// Saves the token counts reported after a call (null keeps the recorded count) and settles the cost in the same
    /// transaction as the price lookup: unchanged counts keep their recorded cost, zero tokens cost zero yen, known
    /// counts use the current price, and anything else is unknown. Returns null when the record does not exist.
    /// </summary>
    BudgetUsageRecord? RecordActualUsage(long id, long? inputTokens, long? outputTokens);

    /// <summary>Totals of the calls that match every filter given; a null filter matches everything.</summary>
    BudgetUsageTotals GetTotals(DateTimeOffset? sinceUtc, long? taskId, string? provider);
}

/// <summary>The largest values the budget accepts. They keep every cost and total well inside the range of decimal.</summary>
public static class BudgetBounds
{
    public const long MaxCalls = 1_000_000_000;
    public const decimal MaxYen = 1_000_000_000_000m;
    public const long MaxTokens = 1_000_000_000_000;
}

/// <summary>
/// Provider and model names are restricted to a small character set and lower-cased, so the same provider cannot
/// be counted under two spellings and a name can be shown in a confirmation without escaping.
/// </summary>
public static partial class BudgetNames
{
    public const string AllowedDescription = "letters, digits and . _ : / @ + - (up to 100 characters, no spaces)";

    public static bool TryNormalize(string? value, out string normalized)
    {
        normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return NamePattern().IsMatch(normalized);
    }

    public static string Normalize(string? value, string what)
    {
        if (!TryNormalize(value, out var normalized))
            throw new ArgumentException($"The {what} name may contain only {AllowedDescription}.");
        return normalized;
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._:/@+\-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
