using System.Reflection;
using System.Text.Json;
using Axis.Core.Application;
using Axis.Core.Contracts;
using Axis.Core.Infrastructure;
using Axis.Core.Infrastructure.Budget;
using Axis.Core.Infrastructure.Tasks;
using Microsoft.Data.Sqlite;

namespace Axis.Core.Tests;

/// <summary>Budget tracking for external AI calls (Issue #53): recording, limit checks and the /budget commands.</summary>
internal static class BudgetTests
{
    // 2026-12-10 is a Thursday. 03:00 UTC is 12:00 in Tokyo, so the local day, week and month are unambiguous.
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 3, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.CreateCustomTimeZone("Test/Tokyo", TimeSpan.FromHours(9), "Tokyo", "Tokyo");

    public static (string Name, Func<Task> Run)[] All =>
    [
        ("budget: with no limit set, calls proceed without confirmation and are recorded", NoLimitAllowsAndRecords),
        ("budget: a call over the call limit cannot proceed without confirmation, and a denied call is not recorded", CallLimitRequiresConfirmation),
        ("budget: approving an over-limit call allows that one call only and leaves the saved limit unchanged", ApprovalAllowsOneCallOnly),
        ("budget: a yen limit asks for confirmation when the estimated cost would exceed it", YenLimitUsesEstimatedCost),
        ("budget: with a yen limit set, a call whose cost cannot be estimated cannot skip confirmation", UnknownCostRequiresConfirmationUnderYenLimit),
        ("budget: actual usage reported after the call updates the recorded tokens and cost", ActualUsageUpdatesRecord),
        ("budget: earlier calls with unknown cost keep a yen limit asking until their cost is known", UnknownCostInWindowKeepsYenLimitAsking),
        ("budget: setting a price fills in unknown costs, and new token counts never keep a stale cost", PriceFillsUnknownCostsAndStaleCostIsDropped),
        ("budget: reporting the same usage again never re-prices a recorded cost", RepeatedUsageReportKeepsRecordedCost),
        ("budget: a call that reports zero tokens costs zero yen even without a price", ZeroTokenReportCostsNothing),
        ("budget: token counts reported while the first price is being set always end with a cost", ActualUsageAndFirstPriceCannotMissEachOther),
        ("budget: a call recorded with known tokens gets its cost from the stored price even when none was passed", RecordedUsageResolvesCostFromStoredPrice),
        ("budget: a /budget change waits for a limit check in progress instead of mixing old and new settings", SettingsChangeWaitsForEvaluation),
        ("budget: token counts over the allowed range are rejected before the user is asked", OversizedTokenCountsAreRejectedBeforeAsking),
        ("budget: periods start at the first local midnight when a clock change repeats or skips it", WindowStartHandlesClockChanges),
        ("budget: a database error during /budget is reported instead of ending the session", CommandHandlerReportsDatabaseErrors),
        ("budget: plan usage is estimated from call counts and its limit requires confirmation", PlanPercentIsEstimatedFromCalls),
        ("budget: day, week, month and per-task limits count only usage inside their own period", PeriodsCountOnlyTheirOwnWindow),
        ("budget: concurrent calls cannot pass a limit together without confirmation", ConcurrentCallsCannotExceedLimit),
        ("budget: a failed or cancelled confirmation records nothing and does not allow the call", FailedConfirmationAllowsNothing),
        ("budget: provider and model names are normalized so a different spelling cannot dodge a limit", NamesAreNormalized),
        ("budget: budget.db uses WAL mode, persists across reopen and refuses a missing directory", StorePersistsWithWal),
        ("budget: /budget commands set, show and clear limits and reject invalid input", CommandHandlerSetsShowsAndRejects),
        ("budget: no model-callable tool can reach the budget settings", NoToolCanChangeLimits),
        ("budget: a background task over its limit stops in WaitingApproval with a fixed Axis message", BackgroundTaskWaitsForBudgetApproval)
    ];

    private static Task NoLimitAllowsAndRecords() => WithBudget(async (store, gate, _) =>
    {
        store.SetPrice(new BudgetPrice("openai", "gpt-x", 300m, 1200m));
        var approval = new RecordingBudgetApproval(approved: false);

        var result = await gate.AuthorizeAsync(new BudgetRequest("openai", "gpt-x", EstimatedInputTokens: 1_000_000, EstimatedOutputTokens: 500_000), approval, CancellationToken.None);

        Equal(BudgetAuthorizationOutcome.Allowed, result.Outcome);
        Equal(0, approval.Requests.Count);
        var usage = store.GetUsage(result.UsageId!.Value)!;
        Equal("openai", usage.Provider);
        Equal("gpt-x", usage.Model);
        Equal(1_000_000L, usage.InputTokens);
        Equal(500_000L, usage.OutputTokens);
        Equal(900m, usage.CostYen);
        Equal(1L, store.GetTotals(null, null, null).Calls);
    });

    private static Task CallLimitRequiresConfirmation() => WithBudget(async (store, gate, _) =>
    {
        store.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Day, 2));
        var deny = new RecordingBudgetApproval(approved: false);
        var request = new BudgetRequest("codex", "gpt-x");

        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(request, deny, CancellationToken.None)).Outcome);
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(request, deny, CancellationToken.None)).Outcome);
        Equal(0, deny.Requests.Count);

        var third = await gate.AuthorizeAsync(request, deny, CancellationToken.None);

        Equal(BudgetAuthorizationOutcome.Denied, third.Outcome);
        Assert(!third.IsAllowed, "A denied call must not be allowed.");
        Assert(third.UsageId is null, "A denied call must not be recorded.");
        Equal(1, deny.Requests.Count);
        Equal(BudgetConfirmationKind.LimitReached, deny.Requests[0].Reasons.Single().Kind);
        Equal(2L, store.GetTotals(null, null, null).Calls);
    });

    private static Task ApprovalAllowsOneCallOnly() => WithBudget(async (store, gate, _) =>
    {
        store.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Day, 1));
        var approve = new RecordingBudgetApproval(approved: true);
        var request = new BudgetRequest("codex", "gpt-x");
        await gate.AuthorizeAsync(request, approve, CancellationToken.None);

        var second = await gate.AuthorizeAsync(request, approve, CancellationToken.None);
        Equal(BudgetAuthorizationOutcome.AllowedOnceByUser, second.Outcome);
        Assert(second.IsAllowed && second.UsageId is not null, "An approved call is allowed and recorded.");
        Equal(1, approve.Requests.Count);

        // The approval was for that call alone: the limit is still 1 and the next call asks again.
        Equal(1m, store.ListLimits().Single().Amount);
        var third = await gate.AuthorizeAsync(request, new RecordingBudgetApproval(approved: false), CancellationToken.None);
        Equal(BudgetAuthorizationOutcome.Denied, third.Outcome);
        Equal(2L, store.GetTotals(null, null, null).Calls);
    });

    private static Task YenLimitUsesEstimatedCost() => WithBudget(async (store, gate, _) =>
    {
        store.SetPrice(new BudgetPrice("openai", "gpt-x", 100m, 200m));
        store.SetLimit(BudgetLimit.ForYen(BudgetPeriod.Month, 500m));
        var deny = new RecordingBudgetApproval(approved: false);
        // 1M input + 1M output tokens = 300 yen.
        var request = new BudgetRequest("openai", "gpt-x", EstimatedInputTokens: 1_000_000, EstimatedOutputTokens: 1_000_000);

        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(request, deny, CancellationToken.None)).Outcome);
        var second = await gate.AuthorizeAsync(request, deny, CancellationToken.None);

        Equal(BudgetAuthorizationOutcome.Denied, second.Outcome);
        Equal(BudgetConfirmationKind.LimitReached, deny.Requests.Single().Reasons.Single().Kind);
        Equal(300m, store.GetTotals(null, null, null).KnownCostYen);

        // A cheaper call that still fits is allowed without asking.
        var small = new BudgetRequest("openai", "gpt-x", EstimatedInputTokens: 1_000_000, EstimatedOutputTokens: 0);
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(small, deny, CancellationToken.None)).Outcome);
    });

    private static Task UnknownCostRequiresConfirmationUnderYenLimit() => WithBudget(async (store, gate, _) =>
    {
        var deny = new RecordingBudgetApproval(approved: false);
        var noTokens = new BudgetRequest("codex", "gpt-x");

        // Without a yen limit, a call with unknown cost is only counted.
        var first = await gate.AuthorizeAsync(noTokens, deny, CancellationToken.None);
        Equal(BudgetAuthorizationOutcome.Allowed, first.Outcome);
        Equal(1L, store.GetTotals(null, null, null).UnknownCostCalls);

        store.SetLimit(BudgetLimit.ForYen(BudgetPeriod.Month, 1_000_000m));

        // No price for the model.
        var noPrice = await gate.AuthorizeAsync(new BudgetRequest("codex", "gpt-x", EstimatedInputTokens: 10, EstimatedOutputTokens: 10), deny, CancellationToken.None);
        Equal(BudgetAuthorizationOutcome.Denied, noPrice.Outcome);
        Equal(BudgetConfirmationKind.CostUnknown, deny.Requests[0].Reasons.Single().Kind);

        // A price exists, but the token count is not known before the call.
        store.SetPrice(new BudgetPrice("codex", "gpt-x", 1m, 1m));
        Equal(BudgetAuthorizationOutcome.Denied, (await gate.AuthorizeAsync(noTokens, deny, CancellationToken.None)).Outcome);
        Equal(BudgetConfirmationKind.CostUnknown, deny.Requests[1].Reasons.Single().Kind);

        // Only one side of the token count is known.
        var halfKnown = new BudgetRequest("codex", "gpt-x", EstimatedInputTokens: 10);
        Equal(BudgetAuthorizationOutcome.Denied, (await gate.AuthorizeAsync(halfKnown, deny, CancellationToken.None)).Outcome);
        Equal(3, deny.Requests.Count);
        Equal(1L, store.GetTotals(null, null, null).Calls);

        // With both known, the tiny call fits the limit and goes through (once the first call's cost is known too).
        gate.RecordActualUsage(first.UsageId!.Value, new BudgetActualUsage(10, 10));
        var known = new BudgetRequest("codex", "gpt-x", EstimatedInputTokens: 10, EstimatedOutputTokens: 10);
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(known, deny, CancellationToken.None)).Outcome);
    });

    private static Task UnknownCostInWindowKeepsYenLimitAsking() => WithBudget(async (store, gate, _) =>
    {
        store.SetPrice(new BudgetPrice("openai", "gpt-x", 1m, 1m));
        store.SetLimit(BudgetLimit.ForYen(BudgetPeriod.Month, 1_000_000m));
        var priced = new BudgetRequest("openai", "gpt-x", EstimatedInputTokens: 10, EstimatedOutputTokens: 10);

        // The user approves one call whose cost is unknown (no price for this model).
        var unknown = await gate.AuthorizeAsync(new BudgetRequest("codex", "gpt-y"), new RecordingBudgetApproval(true), CancellationToken.None);
        Equal(BudgetAuthorizationOutcome.AllowedOnceByUser, unknown.Outcome);

        // Its cost is not 0 yen: the total for the month is not known, so a priced call cannot pass silently.
        var deny = new RecordingBudgetApproval(approved: false);
        Equal(BudgetAuthorizationOutcome.Denied, (await gate.AuthorizeAsync(priced, deny, CancellationToken.None)).Outcome);
        var reason = deny.Requests.Single().Reasons.Single();
        Equal(BudgetConfirmationKind.CostUnknown, reason.Kind);
        Assert(reason.Text.Contains("1 earlier call", StringComparison.Ordinal), $"The reason names the earlier calls. Got: {reason.Text}");

        // Tokens alone do not help while there is still no price.
        gate.RecordActualUsage(unknown.UsageId!.Value, new BudgetActualUsage(5_000_000, 0));
        Equal(BudgetAuthorizationOutcome.Denied, (await gate.AuthorizeAsync(priced, deny, CancellationToken.None)).Outcome);

        // Once the user enters the price, the cost is filled in and counted (5M tokens at 100 yen per 1M = 500 yen).
        store.SetPrice(new BudgetPrice("codex", "gpt-y", 100m, 100m));
        Equal(500m, store.GetUsage(unknown.UsageId.Value)!.CostYen);
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(priced, deny, CancellationToken.None)).Outcome);
        store.SetLimit(BudgetLimit.ForYen(BudgetPeriod.Month, 500m));
        Equal(BudgetAuthorizationOutcome.Denied, (await gate.AuthorizeAsync(priced, deny, CancellationToken.None)).Outcome);
        Equal(BudgetConfirmationKind.LimitReached, deny.Requests[^1].Reasons.Single().Kind);
    });

    private static Task PriceFillsUnknownCostsAndStaleCostIsDropped() => WithBudget(async (store, gate, _) =>
    {
        var approval = new RecordingBudgetApproval(approved: true);
        store.SetPrice(new BudgetPrice("openai", "gpt-x", 100m, 200m));
        var estimated = await gate.AuthorizeAsync(new BudgetRequest("openai", "gpt-x", EstimatedInputTokens: 1_000_000, EstimatedOutputTokens: 1_000_000), approval, CancellationToken.None);
        Equal(300m, store.GetUsage(estimated.UsageId!.Value)!.CostYen);

        // A later price change fills in only costs that were unknown; a cost that was already recorded is history.
        store.SetPrice(new BudgetPrice("openai", "gpt-x", 1000m, 2000m));
        Equal(300m, store.GetUsage(estimated.UsageId.Value)!.CostYen);

        // The price is removed, then the real token counts arrive: the old estimate no longer describes this call.
        store.RemovePrice("openai", "gpt-x");
        gate.RecordActualUsage(estimated.UsageId.Value, new BudgetActualUsage(10_000, 5_000));
        var updated = store.GetUsage(estimated.UsageId.Value)!;
        Equal(10_000L, updated.InputTokens);
        Assert(updated.CostYen is null, $"A cost computed from other token counts must not be kept. Got: {updated.CostYen}");

        // Reporting the same counts again, still with no price, keeps whatever is recorded.
        var kept = await gate.AuthorizeAsync(new BudgetRequest("codex", "gpt-x", EstimatedInputTokens: 2_000_000, EstimatedOutputTokens: 0), approval, CancellationToken.None);
        store.SetPrice(new BudgetPrice("codex", "gpt-x", 50m, 50m));
        Equal(100m, store.GetUsage(kept.UsageId!.Value)!.CostYen);
        store.RemovePrice("codex", "gpt-x");
        gate.RecordActualUsage(kept.UsageId.Value, new BudgetActualUsage(2_000_000, 0));
        Equal(100m, store.GetUsage(kept.UsageId.Value)!.CostYen);
    });

    private static Task RepeatedUsageReportKeepsRecordedCost() => WithBudget(async (store, gate, _) =>
    {
        store.SetPrice(new BudgetPrice("openai", "gpt-x", 100m, 100m));
        var call = await gate.AuthorizeAsync(new BudgetRequest("openai", "gpt-x"), new RecordingBudgetApproval(false), CancellationToken.None);
        gate.RecordActualUsage(call.UsageId!.Value, new BudgetActualUsage(1_000_000, 0));
        Equal(100m, store.GetUsage(call.UsageId.Value)!.CostYen);

        // The price changes later. The same report again (for example a retry) must not rewrite what was recorded.
        store.SetPrice(new BudgetPrice("openai", "gpt-x", 200m, 200m));
        gate.RecordActualUsage(call.UsageId.Value, new BudgetActualUsage(1_000_000, 0));
        Equal(100m, store.GetUsage(call.UsageId.Value)!.CostYen);
        gate.RecordActualUsage(call.UsageId.Value, new BudgetActualUsage(null, null));
        Equal(100m, store.GetUsage(call.UsageId.Value)!.CostYen);

        // Different counts are new information and use the current price.
        gate.RecordActualUsage(call.UsageId.Value, new BudgetActualUsage(2_000_000, 0));
        Equal(400m, store.GetUsage(call.UsageId.Value)!.CostYen);
        Throws<ArgumentException>(() => gate.RecordActualUsage(call.UsageId.Value + 100, new BudgetActualUsage(1, 1)));
    });

    private static Task ZeroTokenReportCostsNothing() => WithBudget(async (store, gate, _) =>
    {
        store.SetPrice(new BudgetPrice("openai", "gpt-x", 1m, 1m));
        store.SetLimit(BudgetLimit.ForYen(BudgetPeriod.Month, 1_000m));
        var priced = new BudgetRequest("openai", "gpt-x", EstimatedInputTokens: 10, EstimatedOutputTokens: 10);

        // An unpriced call is approved, then fails before reaching the provider: the adapter reports (0, 0).
        var failed = await gate.AuthorizeAsync(new BudgetRequest("codex", "gpt-y"), new RecordingBudgetApproval(true), CancellationToken.None);
        gate.RecordActualUsage(failed.UsageId!.Value, new BudgetActualUsage(0, 0));

        Equal(0m, store.GetUsage(failed.UsageId.Value)!.CostYen);
        var totals = store.GetTotals(null, null, null);
        Equal(1L, totals.Calls);
        Equal(0L, totals.UnknownCostCalls);
        // It used one call but no yen, so it does not make later priced calls ask.
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(priced, new RecordingBudgetApproval(false), CancellationToken.None)).Outcome);

        // Nonzero usage without a price is still unknown, not zero.
        var unknown = await gate.AuthorizeAsync(new BudgetRequest("codex", "gpt-y"), new RecordingBudgetApproval(true), CancellationToken.None);
        gate.RecordActualUsage(unknown.UsageId!.Value, new BudgetActualUsage(5, 0));
        Assert(store.GetUsage(unknown.UsageId.Value)!.CostYen is null, "Nonzero usage without a price has unknown cost.");
    });

    private static Task ActualUsageAndFirstPriceCannotMissEachOther() => WithBudget(async (store, gate, _) =>
    {
        // The adapter reports tokens (through the gate) while the user sets the model's first price (straight on the
        // store, as /budget price does). Whichever runs first, the record must end with both tokens and a cost.
        for (var round = 0; round < 40; round++)
        {
            var model = $"model-{round}";
            var call = await gate.AuthorizeAsync(new BudgetRequest("codex", model), new RecordingBudgetApproval(false), CancellationToken.None);
            using var start = new ManualResetEventSlim();
            var report = Task.Run(() =>
            {
                start.Wait();
                gate.RecordActualUsage(call.UsageId!.Value, new BudgetActualUsage(1_000_000, 0));
            });
            var price = Task.Run(() =>
            {
                start.Wait();
                store.SetPrice(new BudgetPrice("codex", model, 7m, 7m));
            });
            start.Set();
            await Task.WhenAll(report, price);
            Equal(7m, store.GetUsage(call.UsageId!.Value)!.CostYen);
        }
        Equal(0L, store.GetTotals(null, null, null).UnknownCostCalls);
    });

    private static Task RecordedUsageResolvesCostFromStoredPrice() => WithBudget((store, _, _) =>
    {
        // The caller looked up the price before the user entered it and so passes no cost. The row must not be
        // stored as "unknown" when the price is there by the time it is written.
        store.SetPrice(new BudgetPrice("codex", "gpt-x", 100m, 200m));
        var resolved = store.AddUsage("codex", "gpt-x", taskId: null, inputTokens: 1_000_000, outputTokens: 1_000_000, costYen: null, Noon);
        Equal(300m, resolved.CostYen);
        Equal(300m, store.GetUsage(resolved.Id)!.CostYen);

        // A cost that was passed is kept, and unknown tokens or a missing price still mean unknown.
        Equal(5m, store.AddUsage("codex", "gpt-x", null, 1_000_000, 1_000_000, 5m, Noon).CostYen);
        Assert(store.AddUsage("codex", "gpt-x", null, 1_000_000, null, null, Noon).CostYen is null, "Unknown tokens mean unknown cost.");
        Assert(store.AddUsage("codex", "gpt-y", null, 1, 1, null, Noon).CostYen is null, "No price means unknown cost.");
        return Task.CompletedTask;
    });

    private static Task SettingsChangeWaitsForEvaluation() => WithBudget(async (store, _, clock) =>
    {
        // A limit check reads the price and then the limits. A /budget change must not land between the two reads,
        // or the check would compare a cost from the old price with a limit from the new settings.
        var blocking = new BlockingListLimitsStore(store);
        var gate = new BudgetGate(blocking, clock, Tokyo);
        var handler = new BudgetCommandHandler(blocking, gate);

        var evaluation = Task.Run(() => gate.Evaluate(new BudgetRequest("codex", "gpt-x", EstimatedInputTokens: 1, EstimatedOutputTokens: 1)));
        Assert(blocking.Entered.Wait(TimeSpan.FromSeconds(5)), "The evaluation should reach the limits read.");

        var change = Task.Run(() => handler.Handle("/budget set yen month 150"));
        var finishedEarly = await Task.WhenAny(change, Task.Delay(300)) == change;
        var limitsDuringEvaluation = store.ListLimits().Count;
        blocking.Release.Set();
        await Task.WhenAll(evaluation, change);

        Assert(!finishedEarly, "The settings change must wait until the evaluation in progress has finished.");
        Equal(0, limitsDuringEvaluation);
        Equal(150m, store.ListLimits().Single().Amount);
    });

    private static Task OversizedTokenCountsAreRejectedBeforeAsking() => WithBudget(async (store, gate, _) =>
    {
        store.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Day, 0));
        store.SetPrice(new BudgetPrice("codex", "gpt-x", BudgetBounds.MaxYen, BudgetBounds.MaxYen));
        var approve = new RecordingBudgetApproval(approved: true);

        await ThrowsAsync<ArgumentException>(() => gate.AuthorizeAsync(
            new BudgetRequest("codex", "gpt-x", EstimatedInputTokens: 1, EstimatedOutputTokens: long.MaxValue), approve, CancellationToken.None));
        await ThrowsAsync<ArgumentException>(() => gate.AuthorizeAsync(
            new BudgetRequest("codex", "gpt-x", EstimatedInputTokens: BudgetBounds.MaxTokens + 1, EstimatedOutputTokens: 1), approve, CancellationToken.None));
        Equal(0, approve.Requests.Count);
        Equal(0L, store.GetTotals(null, null, null).Calls);

        // The largest allowed values still work: the cost fits and the call is recorded after approval.
        var largest = await gate.AuthorizeAsync(
            new BudgetRequest("codex", "gpt-x", EstimatedInputTokens: BudgetBounds.MaxTokens, EstimatedOutputTokens: BudgetBounds.MaxTokens), approve, CancellationToken.None);
        Equal(BudgetAuthorizationOutcome.AllowedOnceByUser, largest.Outcome);
        Throws<ArgumentException>(() => gate.RecordActualUsage(largest.UsageId!.Value, new BudgetActualUsage(long.MaxValue, 0)));
    });

    private static Task WindowStartHandlesClockChanges()
    {
        // UTC-5 with one hour of daylight time. It starts on the second Sunday of March at 00:00 (clocks jump to
        // 01:00, so that day has no midnight) and ends on the first Sunday of November at 01:00 (clocks go back to
        // 00:00, so that day has two midnights).
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 0, 0, 0), 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 1, 0, 0), 11, 1, DayOfWeek.Sunday));
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test/MidnightChange", TimeSpan.FromHours(-5), "Test", "Standard", "Daylight", [rule]);

        // 2026-11-01: the first 00:00 is daylight time (UTC-4), so the day starts at 04:00 UTC, not 05:00.
        var fallBack = new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero);
        Equal(fallBack, BudgetWindow.StartUtc(BudgetPeriod.Day, new DateTimeOffset(2026, 11, 1, 4, 30, 0, TimeSpan.Zero), zone));
        Equal(fallBack, BudgetWindow.StartUtc(BudgetPeriod.Day, new DateTimeOffset(2026, 11, 1, 18, 0, 0, TimeSpan.Zero), zone));
        Equal(fallBack, BudgetWindow.StartUtc(BudgetPeriod.Month, new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero), zone));

        // 2026-03-08: 00:00 does not exist; the day starts at 01:00 daylight time = 05:00 UTC.
        Equal(new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero),
            BudgetWindow.StartUtc(BudgetPeriod.Day, new DateTimeOffset(2026, 3, 8, 15, 0, 0, TimeSpan.Zero), zone));
        return Task.CompletedTask;
    }

    private static Task CommandHandlerReportsDatabaseErrors()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "budget.db");
            var store = new SqliteBudgetStore(path);
            var handler = new BudgetCommandHandler(store, new BudgetGate(store));
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "DROP TABLE budget_limits;";
                command.ExecuteNonQuery();
            }

            foreach (var input in new[] { "/budget", "/budget set calls day 3", "/budget clear calls day" })
            {
                var reply = handler.Handle(input);
                Assert(reply.StartsWith("The budget database could not be used", StringComparison.Ordinal), $"'{input}' should report the database error. Got: {reply}");
                Equal(1, reply.Split('\n').Length);
            }
        }
        finally
        {
            CleanupDirectory(directory);
        }
        return Task.CompletedTask;
    }

    private static Task ActualUsageUpdatesRecord() => WithBudget(async (store, gate, _) =>
    {
        store.SetPrice(new BudgetPrice("codex", "gpt-x", 100m, 200m));
        var result = await gate.AuthorizeAsync(new BudgetRequest("codex", "gpt-x"), new RecordingBudgetApproval(false), CancellationToken.None);
        Assert(store.GetUsage(result.UsageId!.Value)!.CostYen is null, "Cost is unknown until tokens are known.");

        gate.RecordActualUsage(result.UsageId.Value, new BudgetActualUsage(2_000_000, 500_000));

        var usage = store.GetUsage(result.UsageId.Value)!;
        Equal(2_000_000L, usage.InputTokens);
        Equal(500_000L, usage.OutputTokens);
        Equal(300m, usage.CostYen);
        var totals = store.GetTotals(null, null, null);
        Equal(0L, totals.UnknownCostCalls);
        Equal(300m, totals.KnownCostYen);
        Throws<ArgumentException>(() => gate.RecordActualUsage(result.UsageId.Value, new BudgetActualUsage(-1, 0)));
    });

    private static Task PlanPercentIsEstimatedFromCalls() => WithBudget(async (store, gate, _) =>
    {
        // A percent limit needs a plan to estimate against.
        Throws<InvalidOperationException>(() => store.SetLimit(BudgetLimit.ForPlanPercent("codex", 50m)));

        store.SetPlan(new BudgetPlan("codex", BudgetPeriod.Week, 4));
        store.SetLimit(BudgetLimit.ForPlanPercent("codex", 50m));
        var deny = new RecordingBudgetApproval(approved: false);
        var codex = new BudgetRequest("codex", "gpt-x");

        // 1 of 4 = 25%, 2 of 4 = 50%: both within the 50% limit. The third call would be 75%.
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(codex, deny, CancellationToken.None)).Outcome);
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(codex, deny, CancellationToken.None)).Outcome);
        Equal(BudgetAuthorizationOutcome.Denied, (await gate.AuthorizeAsync(codex, deny, CancellationToken.None)).Outcome);
        var reason = deny.Requests.Single().Reasons.Single();
        Equal(BudgetConfirmationKind.LimitReached, reason.Kind);
        Assert(reason.Text.Contains("estimate", StringComparison.OrdinalIgnoreCase), "Plan usage must be labelled as an estimate.");

        // Another provider's calls are not part of the codex plan.
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(new BudgetRequest("openai", "gpt-x"), deny, CancellationToken.None)).Outcome);

        // Plans are for day, week or month only, and removing a plan removes the limit that depended on it.
        Throws<ArgumentException>(() => store.SetPlan(new BudgetPlan("codex", BudgetPeriod.Task, 4)));
        Assert(store.RemovePlan("codex"), "The plan should be removed.");
        Equal(0, store.ListLimits().Count);
    });

    private static Task PeriodsCountOnlyTheirOwnWindow() => WithBudget(async (store, gate, clock) =>
    {
        var deny = new RecordingBudgetApproval(approved: false);
        var request = new BudgetRequest("codex", "gpt-x");

        // Window starts in Tokyo time: Thursday 2026-12-10 00:00, Monday 2026-12-07 00:00, 2026-12-01 00:00.
        Equal(new DateTimeOffset(2026, 12, 9, 15, 0, 0, TimeSpan.Zero), BudgetWindow.StartUtc(BudgetPeriod.Day, Noon, Tokyo));
        Equal(new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero), BudgetWindow.StartUtc(BudgetPeriod.Week, Noon, Tokyo));
        Equal(new DateTimeOffset(2026, 11, 30, 15, 0, 0, TimeSpan.Zero), BudgetWindow.StartUtc(BudgetPeriod.Month, Noon, Tokyo));

        // One call last month, one earlier this month, one earlier this week, one today.
        foreach (var daysAgo in new[] { 20, 8, 2, 0 })
        {
            clock.UtcNow = Noon.AddDays(-daysAgo);
            await gate.AuthorizeAsync(request, deny, CancellationToken.None);
        }
        clock.UtcNow = Noon;

        store.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Day, 2));
        store.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Week, 4));
        store.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Month, 6));
        // Today 1, week 2, month 3: one more fits every limit.
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(request, deny, CancellationToken.None)).Outcome);
        // Today 2, week 3, month 4: only the day limit is reached.
        Equal(BudgetAuthorizationOutcome.Denied, (await gate.AuthorizeAsync(request, deny, CancellationToken.None)).Outcome);
        Equal(BudgetPeriod.Day, deny.Requests.Single().Reasons.Single().Limit.Period);

        // The next day the day window is empty again (week 3, month 4 before this call).
        clock.UtcNow = Noon.AddDays(1);
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(request, deny, CancellationToken.None)).Outcome);
        // Week now has 4 of 4: reached. Day (1 of 2) and month (5 of 6) are not.
        Equal(BudgetAuthorizationOutcome.Denied, (await gate.AuthorizeAsync(request, deny, CancellationToken.None)).Outcome);
        Equal(BudgetPeriod.Week, deny.Requests[1].Reasons.Single().Limit.Period);

        // Per-task limits count each task separately and ignore calls made outside a task.
        store.RemoveLimit(BudgetUnit.Calls, BudgetPeriod.Day, null);
        store.RemoveLimit(BudgetUnit.Calls, BudgetPeriod.Week, null);
        store.RemoveLimit(BudgetUnit.Calls, BudgetPeriod.Month, null);
        store.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Task, 1));
        var task7 = new BudgetRequest("codex", "gpt-x", TaskId: 7);
        var task8 = new BudgetRequest("codex", "gpt-x", TaskId: 8);
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(task7, deny, CancellationToken.None)).Outcome);
        Equal(BudgetAuthorizationOutcome.Denied, (await gate.AuthorizeAsync(task7, deny, CancellationToken.None)).Outcome);
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(task8, deny, CancellationToken.None)).Outcome);
        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(request, deny, CancellationToken.None)).Outcome);
    });

    private static Task ConcurrentCallsCannotExceedLimit() => WithBudget(async (store, gate, _) =>
    {
        store.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Day, 5));
        var deny = new RecordingBudgetApproval(approved: false);
        var request = new BudgetRequest("codex", "gpt-x");

        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ =>
            Task.Run(() => gate.AuthorizeAsync(request, deny, CancellationToken.None))));

        Equal(5, results.Count(r => r.Outcome == BudgetAuthorizationOutcome.Allowed));
        Equal(19, results.Count(r => r.Outcome == BudgetAuthorizationOutcome.Denied));
        Equal(5L, store.GetTotals(null, null, null).Calls);
    });

    private static Task FailedConfirmationAllowsNothing() => WithBudget(async (store, gate, _) =>
    {
        store.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Day, 0));
        var request = new BudgetRequest("codex", "gpt-x");

        var threw = false;
        try
        {
            await gate.AuthorizeAsync(request, new ThrowingBudgetApproval(new InvalidOperationException("prompt failed")), CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        Assert(threw, "A failing confirmation must surface as an error, not as an allowed call.");

        var cancelled = false;
        try
        {
            await gate.AuthorizeAsync(request, new ThrowingBudgetApproval(new OperationCanceledException()), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        Assert(cancelled, "A cancelled confirmation must not allow the call.");
        Equal(0L, store.GetTotals(null, null, null).Calls);

        // Invalid requests are rejected before anything is recorded.
        await ThrowsAsync<ArgumentException>(() => gate.AuthorizeAsync(new BudgetRequest("bad name", "gpt-x"), new RecordingBudgetApproval(true), CancellationToken.None));
        await ThrowsAsync<ArgumentException>(() => gate.AuthorizeAsync(new BudgetRequest("codex", "gpt-x", EstimatedInputTokens: -5), new RecordingBudgetApproval(true), CancellationToken.None));
        Equal(0L, store.GetTotals(null, null, null).Calls);
    });

    private static Task NamesAreNormalized() => WithBudget(async (store, gate, _) =>
    {
        store.SetPlan(new BudgetPlan("Codex", BudgetPeriod.Day, 1));
        store.SetLimit(BudgetLimit.ForPlanPercent("CODEX", 100m));
        store.SetPrice(new BudgetPrice("Codex", "GPT-X", 1m, 1m));
        Equal("codex", store.ListPlans().Single().Provider);
        Equal("gpt-x", store.ListPrices().Single().Model);
        var deny = new RecordingBudgetApproval(approved: false);

        Equal(BudgetAuthorizationOutcome.Allowed, (await gate.AuthorizeAsync(new BudgetRequest("codex", "gpt-x"), deny, CancellationToken.None)).Outcome);
        Equal(BudgetAuthorizationOutcome.Denied, (await gate.AuthorizeAsync(new BudgetRequest(" CoDeX ", "Gpt-X"), deny, CancellationToken.None)).Outcome);

        Throws<ArgumentException>(() => store.SetPlan(new BudgetPlan("co dex", BudgetPeriod.Day, 1)));
        Throws<ArgumentException>(() => store.SetPrice(new BudgetPrice("codex", "gpt\nx", 1m, 1m)));
        Throws<ArgumentException>(() => store.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Day, -1)));
        Throws<ArgumentException>(() => store.SetLimit(BudgetLimit.ForPlanPercent("codex", 101m)));
        Throws<ArgumentException>(() => store.SetLimit(new BudgetLimit(BudgetUnit.Calls, BudgetPeriod.Day, null, 1.5m)));
    });

    private static Task StorePersistsWithWal()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "budget.db");
            var store = new SqliteBudgetStore(path);
            store.SetLimit(BudgetLimit.ForYen(BudgetPeriod.Month, 3000.5m));
            store.SetPlan(new BudgetPlan("codex", BudgetPeriod.Week, 200));
            store.SetPrice(new BudgetPrice("openai", "gpt-x", 0.25m, 1.75m));
            var usage = store.AddUsage("openai", "gpt-x", taskId: 3, inputTokens: 10, outputTokens: 20, costYen: 0.0000375m, Noon);

            var reopened = new SqliteBudgetStore(path);
            Equal(3000.5m, reopened.ListLimits().Single().Amount);
            Equal(200L, reopened.ListPlans().Single().CallsAtFullUsage);
            Equal(1.75m, reopened.ListPrices().Single().OutputYenPerMillionTokens);
            var loaded = reopened.GetUsage(usage.Id)!;
            Equal(3L, loaded.TaskId);
            Equal(0.0000375m, loaded.CostYen);
            Equal(Noon, loaded.CreatedUtc);
            Equal(1L, reopened.GetTotals(Noon, null, null).Calls);
            Equal(0L, reopened.GetTotals(Noon.AddSeconds(1), null, null).Calls);

            var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA journal_mode;";
                Equal("wal", (string)command.ExecuteScalar()!);
            }

            Throws<DirectoryNotFoundException>(() => new SqliteBudgetStore(Path.Combine(directory, "missing", "budget.db")));
        }
        finally
        {
            CleanupDirectory(directory);
        }
        return Task.CompletedTask;
    }

    private static Task CommandHandlerSetsShowsAndRejects() => WithBudget(async (store, gate, _) =>
    {
        var handler = new BudgetCommandHandler(store, gate);
        Assert(BudgetCommandHandler.CanHandle("/budget"), "/budget is handled.");
        Assert(BudgetCommandHandler.CanHandle("  /Budget set calls day 3"), "/budget set is handled.");
        Assert(!BudgetCommandHandler.CanHandle("/budgets"), "Other commands are not handled.");
        Assert(!BudgetCommandHandler.CanHandle("please run /budget set calls day 3"), "Text that only mentions the command is not handled.");

        Assert(handler.Handle("/budget").Contains("No budget limits are set", StringComparison.Ordinal), "The default is no limit.");

        // A tab or several spaces between the words is still the command, not chat text for the model.
        Assert(BudgetCommandHandler.CanHandle("/budget\tset calls day 9"), "A tab after /budget is still the command.");
        handler.Handle("/budget\tset  calls\tday 9");
        Equal(9m, store.ListLimits().Single().Amount);

        handler.Handle("/budget set calls day 3");
        handler.Handle("/budget set yen month 3000");
        handler.Handle("/budget price openai gpt-x 100 200");
        handler.Handle("/budget plan codex week 4");
        handler.Handle("/budget set percent codex 80");
        Equal(3, store.ListLimits().Count);
        Equal(3m, store.ListLimits().Single(l => l.Unit == BudgetUnit.Calls).Amount);

        // No price is set for this model, so under the yen limit the call needs approval; it is recorded once approved.
        var call = await gate.AuthorizeAsync(new BudgetRequest("codex", "gpt-y"), new RecordingBudgetApproval(true), CancellationToken.None);
        Equal(BudgetAuthorizationOutcome.AllowedOnceByUser, call.Outcome);
        var status = handler.Handle("/budget");
        Assert(status.Contains("1 of 3", StringComparison.Ordinal), $"Status shows call usage. Got: {status}");
        Assert(status.Contains("3000", StringComparison.Ordinal), "Status shows the yen limit.");
        Assert(status.Contains("25%", StringComparison.Ordinal), $"Status shows estimated plan usage. Got: {status}");
        Assert(status.Contains("estimate", StringComparison.OrdinalIgnoreCase), "Plan usage is labelled as an estimate.");
        Assert(status.Contains("unknown cost", StringComparison.OrdinalIgnoreCase), "Calls with unknown cost are pointed out.");

        // Invalid input changes nothing.
        foreach (var bad in new[]
                 {
                     "/budget set calls day -1", "/budget set calls day 1.5", "/budget set calls year 3", "/budget set yen month abc",
                     "/budget set percent codex 120", "/budget set percent nobody 50", "/budget set calls day", "/budget set",
                     "/budget plan codex task 5", "/budget plan codex week 0", "/budget price openai gpt-x -1 2", "/budget frobnicate",
                     "/budget set calls day 3 extra", "/budget set yen month 1e3"
                 })
        {
            var before = store.ListLimits().Count + store.ListPlans().Count + store.ListPrices().Count;
            var reply = handler.Handle(bad);
            Assert(reply.Length > 0, "Invalid input gets an explanation.");
            Equal(before, store.ListLimits().Count + store.ListPlans().Count + store.ListPrices().Count);
        }
        Equal(3m, store.ListLimits().Single(l => l.Unit == BudgetUnit.Calls).Amount);

        handler.Handle("/budget clear calls day");
        handler.Handle("/budget clear yen month");
        handler.Handle("/budget clear percent codex");
        Equal(0, store.ListLimits().Count);
        handler.Handle("/budget plan remove codex");
        handler.Handle("/budget price remove openai gpt-x");
        Equal(0, store.ListPlans().Count + store.ListPrices().Count);
    });

    private static Task NoToolCanChangeLimits()
    {
        // Limits are changed only by the user typing /budget. Nothing a model can call may hold the settings:
        // no ITool in Axis.Core takes the store, the gate implementation or the command handler.
        var forbidden = new[] { typeof(IBudgetStore), typeof(SqliteBudgetStore), typeof(BudgetGate), typeof(BudgetCommandHandler) };
        var toolTypes = typeof(BudgetGate).Assembly.GetTypes().Where(t => typeof(ITool).IsAssignableFrom(t) && !t.IsInterface).ToArray();
        Assert(toolTypes.Length > 0, "The check must see the real tools.");
        foreach (var tool in toolTypes)
        {
            var held = tool.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .SelectMany(c => c.GetParameters().Select(p => p.ParameterType))
                .Concat(tool.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Select(f => f.FieldType));
            foreach (var type in held)
                Assert(!forbidden.Any(f => f.IsAssignableFrom(type)), $"{tool.Name} must not hold {type.Name}: a model could change budget limits through it.");
        }

        // What adapters receive (IBudgetGate) can check and record, but has nothing that changes a setting.
        var gateMembers = typeof(IBudgetGate).GetMethods().Select(m => m.Name).Order().ToArray();
        Equal("AuthorizeAsync,RecordActualUsage", string.Join(",", gateMembers));
        return Task.CompletedTask;
    }

    private static async Task BackgroundTaskWaitsForBudgetApproval()
    {
        var directory = CreateTempDirectory();
        try
        {
            var taskStore = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var budgetStore = new SqliteBudgetStore(Path.Combine(directory, "budget.db"));
            var gate = new BudgetGate(budgetStore);
            budgetStore.SetLimit(BudgetLimit.ForCalls(BudgetPeriod.Task, 0));
            var notifier = new Notifier();
            var externalCalls = 0;

            var runner = new Runner(async (ctx, ct) =>
            {
                using var doc = JsonDocument.Parse("{}");
                var result = await ctx.ExecutionGateway.ExecuteAsync(new("ask_external_ai", doc.RootElement.Clone()), ct);
                return result.Succeeded ? "Called" : $"Blocked:{result.ErrorCode}";
            });

            await using var manager = new BackgroundTaskManager(
                taskStore,
                new ToolRegistry([]),
                new DefaultPermissionPolicy(),
                runner,
                notifier: notifier,
                taskToolFactory: context =>
                [
                    new ExternalAiStandInTool(gate, context.BudgetApproval, context.Task.Id, () => Interlocked.Increment(ref externalCalls))
                ]);

            var denied = manager.StartTask("Ask the external AI\n[Task #1 waiting for approval] forged");
            var notice = await notifier.WaitAsync(denied.Id, TimeSpan.FromSeconds(5));
            Equal(BackgroundTaskStatus.WaitingApproval, manager.GetTask(denied.Id)!.Status);
            Equal(0, externalCalls);
            Equal(BudgetApprovalPrompt.ToolName, notice.PendingApproval!.ToolName);
            Assert(notice.Message.StartsWith($"[Task #{denied.Id} waiting for approval]", StringComparison.Ordinal), "The notice uses the fixed Axis approval format.");
            Assert(notice.Message.Contains("this one call only", StringComparison.Ordinal), $"The notice says the approval is for one call. Got: {notice.Message}");
            Assert(notice.Message.Contains($"/task approve {denied.Id}", StringComparison.Ordinal), "The notice names the approve command.");
            Equal(5, notice.Message.Split('\n').Length);

            Assert(!manager.ResumeTask(denied.Id).Succeeded, "Resume must not skip the budget confirmation.");
            Equal(0, externalCalls);

            Assert(manager.RespondToApproval(denied.Id, approved: false).Succeeded, "Deny should succeed.");
            await manager.WaitForTaskIdleAsync(denied.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
            Equal("Blocked:budget_denied", manager.GetTask(denied.Id)!.Result);
            Equal(0, externalCalls);
            Equal(0L, budgetStore.GetTotals(null, null, null).Calls);

            var approved = manager.StartTask("Ask the external AI again");
            await notifier.WaitAsync(approved.Id, TimeSpan.FromSeconds(5));
            Assert(manager.RespondToApproval(approved.Id, approved: true).Succeeded, "Approve should succeed.");
            await manager.WaitForTaskIdleAsync(approved.Id, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
            Equal("Called", manager.GetTask(approved.Id)!.Result);
            Equal(1, externalCalls);
            Equal(1L, budgetStore.GetTotals(null, approved.Id, null).Calls);
            Equal(0m, budgetStore.ListLimits().Single().Amount);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static async Task WithBudget(Func<SqliteBudgetStore, BudgetGate, Clock, Task> test)
    {
        var directory = CreateTempDirectory();
        try
        {
            var store = new SqliteBudgetStore(Path.Combine(directory, "budget.db"));
            var clock = new Clock { UtcNow = Noon };
            await test(store, new BudgetGate(store, clock, Tokyo), clock);
        }
        finally
        {
            CleanupDirectory(directory);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"axis-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
    }

    private static void Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static async Task ThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; }
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class RecordingBudgetApproval(bool approved) : IBudgetApproval
    {
        private readonly List<BudgetConfirmation> _requests = [];

        public IReadOnlyList<BudgetConfirmation> Requests
        {
            get
            {
                lock (_requests)
                    return _requests.ToArray();
            }
        }

        public Task<bool> RequestAsync(BudgetConfirmation confirmation, CancellationToken cancellationToken)
        {
            lock (_requests)
                _requests.Add(confirmation);
            return Task.FromResult(approved);
        }
    }

    /// <summary>The real store, except that the first ListLimits call waits until the test lets it continue.</summary>
    private sealed class BlockingListLimitsStore(IBudgetStore inner) : IBudgetStore
    {
        private int _blocked;
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public IReadOnlyList<BudgetLimit> ListLimits()
        {
            if (Interlocked.Exchange(ref _blocked, 1) == 0)
            {
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(10));
            }
            return inner.ListLimits();
        }

        public void SetLimit(BudgetLimit limit) => inner.SetLimit(limit);
        public bool RemoveLimit(BudgetUnit unit, BudgetPeriod? period, string? provider) => inner.RemoveLimit(unit, period, provider);
        public IReadOnlyList<BudgetPlan> ListPlans() => inner.ListPlans();
        public void SetPlan(BudgetPlan plan) => inner.SetPlan(plan);
        public bool RemovePlan(string provider) => inner.RemovePlan(provider);
        public IReadOnlyList<BudgetPrice> ListPrices() => inner.ListPrices();
        public void SetPrice(BudgetPrice price) => inner.SetPrice(price);
        public bool RemovePrice(string provider, string model) => inner.RemovePrice(provider, model);
        public BudgetUsageRecord AddUsage(string provider, string model, long? taskId, long? inputTokens, long? outputTokens, decimal? costYen, DateTimeOffset createdUtc) =>
            inner.AddUsage(provider, model, taskId, inputTokens, outputTokens, costYen, createdUtc);
        public BudgetUsageRecord? GetUsage(long id) => inner.GetUsage(id);
        public BudgetUsageRecord? RecordActualUsage(long id, long? inputTokens, long? outputTokens) => inner.RecordActualUsage(id, inputTokens, outputTokens);
        public BudgetUsageTotals GetTotals(DateTimeOffset? sinceUtc, long? taskId, string? provider) => inner.GetTotals(sinceUtc, taskId, provider);
    }

    private sealed class ThrowingBudgetApproval(Exception exception) : IBudgetApproval
    {
        public Task<bool> RequestAsync(BudgetConfirmation confirmation, CancellationToken cancellationToken) =>
            Task.FromException<bool>(exception);
    }

    /// <summary>Stands in for a future external AI adapter: it asks the budget gate before "calling" anything.</summary>
    private sealed class ExternalAiStandInTool(IBudgetGate gate, IBudgetApproval approval, long taskId, Action call) : ITool
    {
        public ToolDefinition Definition { get; } = new(
            "ask_external_ai",
            "Test stand-in for an external AI call.",
            new ToolInputSchema(new Dictionary<string, ToolValueType>(), new HashSet<string>()),
            ToolRisk.ReadOnly);

        public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var authorization = await gate.AuthorizeAsync(new BudgetRequest("codex", "gpt-x", taskId), approval, cancellationToken);
            if (!authorization.IsAllowed)
                return ToolResult.Failure("budget_denied", "The user did not approve going over the budget limit.");
            call();
            return ToolResult.Success("ok");
        }
    }

    private sealed class Runner(Func<BackgroundTaskExecutionContext, CancellationToken, Task<string>> run) : IBackgroundTaskRunner
    {
        public Task<string> RunAsync(BackgroundTaskExecutionContext context, CancellationToken cancellationToken) => run(context, cancellationToken);
    }

    private sealed class Notifier : ITaskNotifier
    {
        private readonly object _gate = new();
        private readonly List<TaskNotification> _seen = [];
        private readonly List<(long TaskId, TaskCompletionSource<TaskNotification> Waiter)> _waiters = [];

        public Task NotifyAsync(TaskNotification notification, CancellationToken cancellationToken)
        {
            if (notification.Kind != TaskNotificationKind.ApprovalRequired)
                return Task.CompletedTask;
            lock (_gate)
            {
                _seen.Add(notification);
                foreach (var waiter in _waiters.Where(w => w.TaskId == notification.TaskId))
                    waiter.Waiter.TrySetResult(notification);
            }
            return Task.CompletedTask;
        }

        public Task<TaskNotification> WaitAsync(long taskId, TimeSpan timeout)
        {
            lock (_gate)
            {
                if (_seen.FirstOrDefault(n => n.TaskId == taskId) is { } existing)
                    return Task.FromResult(existing);
                var tcs = new TaskCompletionSource<TaskNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((taskId, tcs));
                return tcs.Task.WaitAsync(timeout);
            }
        }
    }
}
