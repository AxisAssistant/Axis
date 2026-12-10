using System.Data.Common;
using System.Globalization;
using System.Text;
using Axis.Core.Contracts;

namespace Axis.Core.Application;

/// <summary>
/// Handles the /budget commands the user types. This is the only way limits, plans and prices change: it is not a
/// tool, so a model cannot call it, and it only ever receives text read from the user's own input.
/// </summary>
public sealed class BudgetCommandHandler(IBudgetStore store, BudgetGate gate)
{
    private readonly IBudgetStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly BudgetGate _gate = gate ?? throw new ArgumentNullException(nameof(gate));

    public static bool CanHandle(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return false;
        var trimmed = input.Trim();
        return trimmed.StartsWith(CommandName, StringComparison.OrdinalIgnoreCase) &&
               (trimmed.Length == CommandName.Length || char.IsWhiteSpace(trimmed[CommandName.Length]));
    }

    public string Handle(string input)
    {
        // Split on any whitespace, so a pasted tab separates words like a space does.
        var parts = input.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        try
        {
            if (parts.Length == 1)
                return FormatStatus();

            var args = parts[2..];
            // Changes run under the gate's lock, so a limit check in progress never sees half of an edit.
            return parts[1].ToLowerInvariant() switch
            {
                "set" => _gate.ChangeSettings(() => SetLimit(args)),
                "clear" => _gate.ChangeSettings(() => ClearLimit(args)),
                "plan" => _gate.ChangeSettings(() => SetPlan(args)),
                "price" => _gate.ChangeSettings(() => SetPrice(args)),
                "help" => HelpText,
                _ => $"Unknown /budget subcommand.\n{HelpText}"
            };
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // Validation messages from the store are fixed Axis text.
            return exception.Message;
        }
        catch (DbException exception)
        {
            // A locked, full or damaged budget.db must not end the session (background tasks may be running).
            return $"The budget database could not be used: {TaskNotificationFormatter.SanitizeSingleLine(exception.Message, "unknown error")}";
        }
    }

    private string SetLimit(string[] args)
    {
        if (args.Length != 3)
            return SetUsage;

        switch (args[0].ToLowerInvariant())
        {
            case "calls":
                if (!TryParsePeriod(args[1], allowTask: true, out var callPeriod) ||
                    !long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var calls))
                    return SetUsage;
                _store.SetLimit(BudgetLimit.ForCalls(callPeriod, calls));
                return $"Call limit set: {calls} call(s) per {BudgetGate.PeriodName(callPeriod)}. Calls over it ask for confirmation first.";
            case "yen":
                if (!TryParsePeriod(args[1], allowTask: true, out var yenPeriod) || !TryParseAmount(args[2], out var yen))
                    return SetUsage;
                _store.SetLimit(BudgetLimit.ForYen(yenPeriod, yen));
                return $"Yen limit set: {BudgetGate.FormatYen(yen)} yen per {BudgetGate.PeriodName(yenPeriod)}. " +
                       "Calls whose cost cannot be estimated beforehand also ask for confirmation. Set prices with /budget price.";
            case "percent":
                if (!BudgetNames.TryNormalize(args[1], out var provider) || !TryParseAmount(args[2], out var percent))
                    return SetUsage;
                _store.SetLimit(BudgetLimit.ForPlanPercent(provider, percent));
                return $"Plan usage limit set for {provider}: {BudgetGate.FormatNumber(percent, "0.#")}% (estimated from Axis call counts).";
            default:
                return SetUsage;
        }
    }

    private string ClearLimit(string[] args)
    {
        if (args.Length != 2)
            return ClearUsage;

        bool removed;
        switch (args[0].ToLowerInvariant())
        {
            case "calls" or "yen":
                if (!TryParsePeriod(args[1], allowTask: true, out var period))
                    return ClearUsage;
                removed = _store.RemoveLimit(args[0].Equals("calls", StringComparison.OrdinalIgnoreCase) ? BudgetUnit.Calls : BudgetUnit.Yen, period, null);
                break;
            case "percent":
                if (!BudgetNames.TryNormalize(args[1], out var provider))
                    return ClearUsage;
                removed = _store.RemoveLimit(BudgetUnit.PlanPercent, null, provider);
                break;
            default:
                return ClearUsage;
        }
        return removed ? "Limit removed." : "No such limit is set.";
    }

    private string SetPlan(string[] args)
    {
        if (args.Length == 2 && args[0].Equals("remove", StringComparison.OrdinalIgnoreCase))
        {
            if (!BudgetNames.TryNormalize(args[1], out var removeProvider))
                return PlanUsage;
            return _store.RemovePlan(removeProvider)
                ? $"Plan for {removeProvider} removed, together with its usage limit if one was set."
                : $"No plan is set for {removeProvider}.";
        }

        if (args.Length != 3 ||
            !BudgetNames.TryNormalize(args[0], out var provider) ||
            !TryParsePeriod(args[1], allowTask: false, out var period) ||
            !long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var calls))
            return PlanUsage;

        _store.SetPlan(new BudgetPlan(provider, period, calls));
        return $"Plan set for {provider}: {calls} call(s) per {BudgetGate.PeriodName(period)} count as 100%. " +
               $"Set a limit with /budget set percent {provider} <percent>.";
    }

    private string SetPrice(string[] args)
    {
        if (args.Length == 3 && args[0].Equals("remove", StringComparison.OrdinalIgnoreCase))
        {
            if (!BudgetNames.TryNormalize(args[1], out var removeProvider) || !BudgetNames.TryNormalize(args[2], out var removeModel))
                return PriceUsage;
            return _store.RemovePrice(removeProvider, removeModel) ? "Price removed." : "No such price is set.";
        }

        if (args.Length != 4 ||
            !BudgetNames.TryNormalize(args[0], out var provider) ||
            !BudgetNames.TryNormalize(args[1], out var model) ||
            !TryParseAmount(args[2], out var input) ||
            !TryParseAmount(args[3], out var output))
            return PriceUsage;

        _store.SetPrice(new BudgetPrice(provider, model, input, output));
        return $"Price set for {provider} {model}: input {BudgetGate.FormatYen(input)} yen, output {BudgetGate.FormatYen(output)} yen per 1M tokens.";
    }

    private string FormatStatus()
    {
        var sb = new StringBuilder();
        var statuses = _gate.GetLimitStatuses();
        if (statuses.Count == 0)
        {
            sb.AppendLine("No budget limits are set (external AI use is unlimited). Set one with /budget set ...");
        }
        else
        {
            sb.AppendLine("Budget limits (a call over a limit asks for confirmation first):");
            foreach (var status in statuses)
                sb.AppendLine("  " + FormatLimit(status));
        }

        sb.AppendLine("Usage:");
        foreach (var (label, period) in new[] { ("today", BudgetPeriod.Day), ("this week", BudgetPeriod.Week), ("this month", BudgetPeriod.Month) })
        {
            var totals = _gate.GetTotals(period);
            var unknown = totals.UnknownCostCalls > 0 ? $" ({totals.UnknownCostCalls} call(s) with unknown cost not included)" : string.Empty;
            sb.AppendLine($"  {label}: {totals.Calls} call(s), {BudgetGate.FormatYen(totals.KnownCostYen)} yen{unknown}");
        }

        var plans = _store.ListPlans();
        if (plans.Count > 0)
        {
            sb.AppendLine("Plans:");
            foreach (var plan in plans)
                sb.AppendLine($"  {plan.Provider}: {plan.CallsAtFullUsage} call(s) per {BudgetGate.PeriodName(plan.Period)} = 100%");
        }

        var prices = _store.ListPrices();
        if (prices.Count > 0)
        {
            sb.AppendLine("Prices (yen per 1M tokens):");
            foreach (var price in prices)
                sb.AppendLine($"  {price.Provider} {price.Model}: input {BudgetGate.FormatYen(price.InputYenPerMillionTokens)}, output {BudgetGate.FormatYen(price.OutputYenPerMillionTokens)}");
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatLimit(BudgetLimitStatus status)
    {
        var limit = status.Limit;
        if (limit.Unit == BudgetUnit.PlanPercent)
        {
            var used = status.Used is { } percent ? $"about {BudgetGate.FormatNumber(percent, "0.#")}%" : "unknown";
            var planPeriod = status.Plan is { } plan ? $"{BudgetGate.PeriodName(plan.Period)} " : string.Empty;
            return $"plan usage for {limit.Provider}: {used} of the {planPeriod}plan used, limit {BudgetGate.FormatNumber(limit.Amount, "0.#")}% " +
                   "(an estimate from Axis call counts, not the provider's real remaining quota)";
        }

        var period = BudgetGate.PeriodName(limit.Period!.Value);
        if (limit.Unit == BudgetUnit.Calls)
        {
            return status.Used is { } calls
                ? $"calls per {period}: {BudgetGate.FormatNumber(calls, "0")} of {BudgetGate.FormatNumber(limit.Amount, "0")} used"
                : $"calls per {period}: limit {BudgetGate.FormatNumber(limit.Amount, "0")} (counted for each background task)";
        }

        if (status.Used is not { } yen)
            return $"yen per {period}: limit {BudgetGate.FormatYen(limit.Amount)} yen (counted for each background task)";
        var unknown = status.UnknownCostCalls > 0 ? $" ({status.UnknownCostCalls} call(s) with unknown cost not included)" : string.Empty;
        return $"yen per {period}: {BudgetGate.FormatYen(yen)} of {BudgetGate.FormatYen(limit.Amount)} yen used{unknown}";
    }

    private static bool TryParsePeriod(string text, bool allowTask, out BudgetPeriod period)
    {
        switch (text.ToLowerInvariant())
        {
            case "day":
                period = BudgetPeriod.Day;
                return true;
            case "week":
                period = BudgetPeriod.Week;
                return true;
            case "month":
                period = BudgetPeriod.Month;
                return true;
            case "task" when allowTask:
                period = BudgetPeriod.Task;
                return true;
            default:
                period = default;
                return false;
        }
    }

    /// <summary>Plain digits with an optional decimal point: no sign, exponent, or thousands separator.</summary>
    private static bool TryParseAmount(string text, out decimal amount) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);

    private const string CommandName = "/budget";

    private const string SetUsage =
        "Usage:\n" +
        "  /budget set calls <day|week|month|task> <count>\n" +
        "  /budget set yen <day|week|month|task> <amount>\n" +
        "  /budget set percent <provider> <0-100>    (needs /budget plan first)";

    private const string ClearUsage =
        "Usage:\n" +
        "  /budget clear calls <day|week|month|task>\n" +
        "  /budget clear yen <day|week|month|task>\n" +
        "  /budget clear percent <provider>";

    private const string PlanUsage =
        "Usage:\n" +
        "  /budget plan <provider> <day|week|month> <calls that count as 100%>\n" +
        "  /budget plan remove <provider>";

    private const string PriceUsage =
        "Usage:\n" +
        "  /budget price <provider> <model> <input yen per 1M tokens> <output yen per 1M tokens>\n" +
        "  /budget price remove <provider> <model>";

    private const string HelpText =
        "Budget commands (external AI use is unlimited until you set a limit):\n" +
        "  /budget                                   Show limits and usage\n" +
        "  /budget set calls <period> <count>        Limit the number of calls per day, week, month or task\n" +
        "  /budget set yen <period> <amount>         Limit the cost per day, week, month or task\n" +
        "  /budget set percent <provider> <0-100>    Limit the estimated share of a plan\n" +
        "  /budget clear calls|yen <period>          Remove a call or yen limit\n" +
        "  /budget clear percent <provider>          Remove a plan usage limit\n" +
        "  /budget plan <provider> <day|week|month> <calls>   Say how many calls count as 100% of a plan\n" +
        "  /budget plan remove <provider>\n" +
        "  /budget price <provider> <model> <input> <output>  Yen per 1M tokens, used to compute cost\n" +
        "  /budget price remove <provider> <model>";
}
