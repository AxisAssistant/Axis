using System.Globalization;
using System.Text.Json;
using Axis.Core.Contracts;

namespace Axis.Core.Application;

/// <summary>Start of the current day, week (Monday) or month in the user's time zone.</summary>
public static class BudgetWindow
{
    public static DateTimeOffset StartUtc(BudgetPeriod period, DateTimeOffset nowUtc, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        var today = TimeZoneInfo.ConvertTime(nowUtc, timeZone).Date;
        var start = period switch
        {
            BudgetPeriod.Day => today,
            BudgetPeriod.Week => today.AddDays(-(((int)today.DayOfWeek + 6) % 7)),
            BudgetPeriod.Month => new DateTime(today.Year, today.Month, 1),
            _ => throw new ArgumentOutOfRangeException(nameof(period), "Only day, week and month have a start time.")
        };
        // Where a clock change skips midnight, the day starts at the first time that exists.
        while (timeZone.IsInvalidTime(start))
            start = start.AddMinutes(30);
        // Where a clock change repeats midnight, the day starts at the first of the two (the larger UTC offset).
        var offset = timeZone.IsAmbiguousTime(start)
            ? timeZone.GetAmbiguousTimeOffsets(start).Max()
            : timeZone.GetUtcOffset(start);
        return new DateTimeOffset(start, offset).ToUniversalTime();
    }
}

/// <summary>How much of one limit is used right now. <see cref="Used"/> is null for per-task limits.</summary>
public sealed record BudgetLimitStatus(BudgetLimit Limit, decimal? Used, long UnknownCostCalls, BudgetPlan? Plan);

/// <summary>
/// Checks every external AI call against the limits the user set and records the calls that go ahead.
/// A call over a limit goes ahead only when the user approves it, and the approval covers that call alone.
/// </summary>
public sealed class BudgetGate(IBudgetStore store, TimeProvider? timeProvider = null, TimeZoneInfo? timeZone = null) : IBudgetGate
{
    private readonly IBudgetStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeZoneInfo _timeZone = timeZone ?? TimeZoneInfo.Local;

    // Checking and recording happen under one lock, so two calls cannot both take the last slot of a limit.
    private readonly object _sync = new();

    public async Task<BudgetAuthorization> AuthorizeAsync(BudgetRequest request, IBudgetApproval approval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(approval);
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = Normalize(request);

        IReadOnlyList<BudgetConfirmationReason> reasons;
        lock (_sync)
        {
            reasons = EvaluateLocked(normalized, out var estimatedCost);
            if (reasons.Count == 0)
                return new BudgetAuthorization(BudgetAuthorizationOutcome.Allowed, Record(normalized, estimatedCost).Id, reasons);
        }

        // If asking fails or is cancelled, the exception leaves here: nothing is recorded and the call is not allowed.
        if (!await approval.RequestAsync(new BudgetConfirmation(normalized, reasons), cancellationToken).ConfigureAwait(false))
            return new BudgetAuthorization(BudgetAuthorizationOutcome.Denied, null, reasons);

        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            // The approval covers this one call. No limit is changed, so the next call over a limit asks again.
            return new BudgetAuthorization(
                BudgetAuthorizationOutcome.AllowedOnceByUser,
                Record(normalized, EstimateCost(normalized)).Id,
                reasons);
        }
    }

    public void RecordActualUsage(long usageId, BudgetActualUsage actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        ValidateTokens(actual.InputTokens, actual.OutputTokens);

        // The store settles the cost together with the price lookup in one transaction, so a price the user enters
        // at the same moment (which does not go through this lock) cannot be missed by both sides.
        lock (_sync)
        {
            if (_store.RecordActualUsage(usageId, actual.InputTokens, actual.OutputTokens) is null)
                throw new ArgumentException($"Usage record #{usageId} was not found.");
        }
    }

    /// <summary>
    /// Runs a change to limits, plans or prices under the same lock as limit checks and recording, so a check sees
    /// the settings either wholly before or wholly after the change, never a price from one and a limit from the
    /// other. Everything in this process that changes budget settings goes through here. It is on this class only,
    /// not on <see cref="IBudgetGate"/>: adapters and tools never get it.
    /// </summary>
    public T ChangeSettings<T>(Func<T> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_sync)
            return change();
    }

    /// <summary>The reasons a call would need confirmation right now. Empty when it would go ahead without asking.</summary>
    public IReadOnlyList<BudgetConfirmationReason> Evaluate(BudgetRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_sync)
            return EvaluateLocked(Normalize(request), out _);
    }

    public IReadOnlyList<BudgetLimitStatus> GetLimitStatuses()
    {
        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();
            var plans = _store.ListPlans();
            var statuses = new List<BudgetLimitStatus>();
            foreach (var limit in _store.ListLimits())
            {
                if (limit.Unit == BudgetUnit.PlanPercent)
                {
                    var plan = plans.FirstOrDefault(p => p.Provider == limit.Provider);
                    decimal? percent = plan is null
                        ? null
                        : _store.GetTotals(BudgetWindow.StartUtc(plan.Period, now, _timeZone), null, plan.Provider).Calls * 100m / plan.CallsAtFullUsage;
                    statuses.Add(new BudgetLimitStatus(limit, percent, 0, plan));
                }
                else if (limit.Period == BudgetPeriod.Task)
                {
                    statuses.Add(new BudgetLimitStatus(limit, null, 0, null));
                }
                else
                {
                    var totals = _store.GetTotals(BudgetWindow.StartUtc(limit.Period!.Value, now, _timeZone), null, null);
                    statuses.Add(limit.Unit == BudgetUnit.Calls
                        ? new BudgetLimitStatus(limit, totals.Calls, 0, null)
                        : new BudgetLimitStatus(limit, totals.KnownCostYen, totals.UnknownCostCalls, null));
                }
            }
            return statuses;
        }
    }

    /// <summary>Calls and cost since the start of the current day, week or month.</summary>
    public BudgetUsageTotals GetTotals(BudgetPeriod period)
    {
        lock (_sync)
            return _store.GetTotals(BudgetWindow.StartUtc(period, _timeProvider.GetUtcNow(), _timeZone), null, null);
    }

    private List<BudgetConfirmationReason> EvaluateLocked(BudgetRequest request, out decimal? estimatedCost)
    {
        var now = _timeProvider.GetUtcNow();
        var reasons = new List<BudgetConfirmationReason>();
        var price = FindPrice(request.Provider, request.Model);
        estimatedCost = EstimateCost(request, price);
        var costUnknownReported = false;

        foreach (var limit in _store.ListLimits())
        {
            if (limit.Unit == BudgetUnit.PlanPercent)
            {
                if (limit.Provider != request.Provider)
                    continue;
                var plan = _store.ListPlans().FirstOrDefault(p => p.Provider == limit.Provider);
                if (plan is null)
                {
                    // A percent limit is always saved with its plan. If the plan is gone anyway, ask rather than guess.
                    reasons.Add(new(BudgetConfirmationKind.LimitReached, limit,
                        $"Plan usage limit for {limit.Provider}: no plan is set, so usage cannot be estimated."));
                    continue;
                }
                var calls = _store.GetTotals(BudgetWindow.StartUtc(plan.Period, now, _timeZone), null, plan.Provider).Calls;
                var projected = (calls + 1) * 100m / plan.CallsAtFullUsage;
                if (projected > limit.Amount)
                    reasons.Add(new(BudgetConfirmationKind.LimitReached, limit,
                        $"Plan usage limit for {limit.Provider}: this call would bring estimated usage to {FormatNumber(projected, "0.#")}% of the " +
                        $"{PeriodName(plan.Period)} plan, over the {FormatNumber(limit.Amount, "0.#")}% limit " +
                        "(an estimate from Axis call counts, not the provider's real remaining quota)."));
                continue;
            }

            var period = limit.Period!.Value;
            if (period == BudgetPeriod.Task && request.TaskId is null)
                continue;
            var totals = period == BudgetPeriod.Task
                ? _store.GetTotals(null, request.TaskId, null)
                : _store.GetTotals(BudgetWindow.StartUtc(period, now, _timeZone), null, null);

            if (limit.Unit == BudgetUnit.Calls)
            {
                if (totals.Calls + 1 > limit.Amount)
                    reasons.Add(new(BudgetConfirmationKind.LimitReached, limit,
                        $"Call limit per {PeriodName(period)}: {totals.Calls} of {FormatNumber(limit.Amount, "0")} call(s) already used."));
                continue;
            }

            if (estimatedCost is not { } estimate)
            {
                if (!costUnknownReported)
                {
                    costUnknownReported = true;
                    var why = price is null
                        ? $"no price is set for {request.Provider} {request.Model}"
                        : "its token count is not known in advance";
                    reasons.Add(new(BudgetConfirmationKind.CostUnknown, limit,
                        $"A yen limit is set, but the cost of this call cannot be estimated beforehand ({why})."));
                }
                continue;
            }

            if (totals.UnknownCostCalls > 0)
            {
                // A call with unknown cost is not a call that cost 0 yen. Until its cost is known, the total may
                // already be over the limit, so every call in the same period asks first.
                reasons.Add(new(BudgetConfirmationKind.CostUnknown, limit,
                    $"Yen limit per {PeriodName(period)}: {totals.UnknownCostCalls} earlier call(s) in this {PeriodName(period)} have unknown cost, " +
                    $"so the {FormatYen(totals.KnownCostYen)} yen total may already be over the {FormatYen(limit.Amount)} yen limit."));
                continue;
            }

            if (totals.KnownCostYen >= limit.Amount || totals.KnownCostYen + estimate > limit.Amount)
                reasons.Add(new(BudgetConfirmationKind.LimitReached, limit,
                    $"Yen limit per {PeriodName(period)}: {FormatYen(totals.KnownCostYen)} yen used, and about {FormatYen(estimate)} yen for this call " +
                    $"would go over the {FormatYen(limit.Amount)} yen limit."));
        }

        return reasons;
    }

    private BudgetUsageRecord Record(BudgetRequest request, decimal? estimatedCost) =>
        _store.AddUsage(
            request.Provider,
            request.Model,
            request.TaskId,
            request.EstimatedInputTokens,
            request.EstimatedOutputTokens,
            estimatedCost,
            _timeProvider.GetUtcNow());

    private decimal? EstimateCost(BudgetRequest request) => EstimateCost(request, FindPrice(request.Provider, request.Model));

    private static decimal? EstimateCost(BudgetRequest request, BudgetPrice? price) =>
        price is not null && request.EstimatedInputTokens is { } input && request.EstimatedOutputTokens is { } output
            ? price.CostYen(input, output)
            : null;

    private BudgetPrice? FindPrice(string provider, string model) =>
        _store.ListPrices().FirstOrDefault(p => p.Provider == provider && p.Model == model);

    private static BudgetRequest Normalize(BudgetRequest request)
    {
        // Checked before anything is evaluated or asked, so the user is never asked about a call that cannot be recorded.
        ValidateTokens(request.EstimatedInputTokens, request.EstimatedOutputTokens);
        return request with
        {
            Provider = BudgetNames.Normalize(request.Provider, "provider"),
            Model = BudgetNames.Normalize(request.Model, "model")
        };
    }

    private static void ValidateTokens(long? inputTokens, long? outputTokens)
    {
        if (inputTokens is < 0 or > BudgetBounds.MaxTokens || outputTokens is < 0 or > BudgetBounds.MaxTokens)
            throw new ArgumentException($"Token counts must be between 0 and {BudgetBounds.MaxTokens}.");
    }

    internal static string PeriodName(BudgetPeriod period) => period switch
    {
        BudgetPeriod.Day => "day",
        BudgetPeriod.Week => "week",
        BudgetPeriod.Month => "month",
        _ => "task"
    };

    internal static string FormatYen(decimal value) => FormatNumber(value, "0.####");

    internal static string FormatNumber(decimal value, string format) => value.ToString(format, CultureInfo.InvariantCulture);
}

/// <summary>
/// Asks for a budget confirmation through the same <see cref="IUserApproval"/> as tool confirmations. In a
/// background task that puts the task into WaitingApproval, answered with /task approve or /task deny. Every word
/// shown is fixed Axis text plus numbers and validated names; nothing comes from a model.
/// </summary>
public sealed class BudgetApprovalPrompt(IUserApproval approval) : IBudgetApproval
{
    public const string ToolName = "external_ai_budget";

    private static readonly ToolDefinition PromptDefinition = new(
        ToolName,
        "Budget confirmation for one external AI call.",
        new ToolInputSchema(new Dictionary<string, ToolValueType>(), new HashSet<string>(), AllowAdditionalProperties: true),
        ToolRisk.FinancialTransaction);

    private readonly IUserApproval _approval = approval ?? throw new ArgumentNullException(nameof(approval));

    public Task<bool> RequestAsync(BudgetConfirmation confirmation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmation);
        var arguments = new Dictionary<string, object?>
        {
            ["provider"] = confirmation.Request.Provider,
            ["model"] = confirmation.Request.Model
        };
        if (confirmation.Request.TaskId is { } taskId)
            arguments["task_id"] = taskId;
        return _approval.RequestAsync(
            PromptDefinition,
            JsonSerializer.SerializeToElement(arguments),
            FormatReason(confirmation),
            cancellationToken);
    }

    public static string FormatReason(BudgetConfirmation confirmation) =>
        "External AI budget. " + string.Join(" ", confirmation.Reasons.Select(r => r.Text)) +
        " Approving allows this one call only; saved limits are not changed.";
}
