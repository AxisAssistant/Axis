using System.Globalization;
using Axis.Core.Contracts;
using Axis.Core.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Axis.Core.Infrastructure.Budget;

/// <summary>
/// SQLite-backed store (budget.db, WAL mode) for external AI usage and the limits, plans and prices the user set.
/// Amounts are stored as invariant decimal text so yen values keep their exact digits.
/// </summary>
public sealed class SqliteBudgetStore : IBudgetStore
{
    private const int CurrentSchemaVersion = 1;
    private readonly string _connectionString;

    public SqliteBudgetStore(string databasePath)
    {
        var fullPath = SqliteDatabase.PrepareDatabasePath(databasePath, "Budget");
        _connectionString = SqliteDatabase.CreateConnectionString(fullPath);
        EnsureSchema();
    }

    public IReadOnlyList<BudgetLimit> ListLimits()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT unit, period, provider, amount FROM budget_limits ORDER BY unit, period, provider;";
        using var reader = command.ExecuteReader();
        var limits = new List<BudgetLimit>();
        while (reader.Read())
        {
            var period = reader.GetString(1);
            var provider = reader.GetString(2);
            limits.Add(new BudgetLimit(
                Enum.Parse<BudgetUnit>(reader.GetString(0)),
                period.Length == 0 ? null : Enum.Parse<BudgetPeriod>(period),
                provider.Length == 0 ? null : provider,
                ParseDecimal(reader.GetString(3))));
        }
        return limits;
    }

    public void SetLimit(BudgetLimit limit)
    {
        ArgumentNullException.ThrowIfNull(limit);
        var normalized = ValidateLimit(limit);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (normalized.Unit == BudgetUnit.PlanPercent && !PlanExists(connection, transaction, normalized.Provider!))
            throw new InvalidOperationException(
                $"No plan is set for '{normalized.Provider}'. Describe the plan first (period and the number of calls that count as 100%).");

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO budget_limits (unit, period, provider, amount, updated_utc)
            VALUES ($unit, $period, $provider, $amount, $now)
            ON CONFLICT (unit, period, provider) DO UPDATE SET amount = excluded.amount, updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$unit", normalized.Unit.ToString());
        command.Parameters.AddWithValue("$period", normalized.Period?.ToString() ?? string.Empty);
        command.Parameters.AddWithValue("$provider", normalized.Provider ?? string.Empty);
        command.Parameters.AddWithValue("$amount", FormatDecimal(normalized.Amount));
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public bool RemoveLimit(BudgetUnit unit, BudgetPeriod? period, string? provider)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM budget_limits WHERE unit = $unit AND period = $period AND provider = $provider;";
        command.Parameters.AddWithValue("$unit", unit.ToString());
        command.Parameters.AddWithValue("$period", period?.ToString() ?? string.Empty);
        command.Parameters.AddWithValue("$provider", provider is null ? string.Empty : BudgetNames.Normalize(provider, "provider"));
        return command.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<BudgetPlan> ListPlans()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT provider, period, calls_at_full_usage FROM budget_plans ORDER BY provider;";
        using var reader = command.ExecuteReader();
        var plans = new List<BudgetPlan>();
        while (reader.Read())
            plans.Add(new BudgetPlan(reader.GetString(0), Enum.Parse<BudgetPeriod>(reader.GetString(1)), reader.GetInt64(2)));
        return plans;
    }

    public void SetPlan(BudgetPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var provider = BudgetNames.Normalize(plan.Provider, "provider");
        if (plan.Period is not (BudgetPeriod.Day or BudgetPeriod.Week or BudgetPeriod.Month))
            throw new ArgumentException("A plan period must be day, week or month.");
        if (plan.CallsAtFullUsage is < 1 or > BudgetBounds.MaxCalls)
            throw new ArgumentException($"The number of calls that count as 100% must be between 1 and {BudgetBounds.MaxCalls}.");

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO budget_plans (provider, period, calls_at_full_usage, updated_utc)
            VALUES ($provider, $period, $calls, $now)
            ON CONFLICT (provider) DO UPDATE SET
                period = excluded.period, calls_at_full_usage = excluded.calls_at_full_usage, updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$period", plan.Period.ToString());
        command.Parameters.AddWithValue("$calls", plan.CallsAtFullUsage);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.ExecuteNonQuery();
    }

    public bool RemovePlan(string provider)
    {
        var normalized = BudgetNames.Normalize(provider, "provider");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // The percent limit cannot be estimated without its plan, so it is removed together with it.
        command.CommandText = """
            DELETE FROM budget_limits WHERE unit = 'PlanPercent' AND provider = $provider;
            DELETE FROM budget_plans WHERE provider = $provider;
            SELECT changes();
            """;
        command.Parameters.AddWithValue("$provider", normalized);
        var removed = (long)command.ExecuteScalar()! > 0;
        transaction.Commit();
        return removed;
    }

    public IReadOnlyList<BudgetPrice> ListPrices()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT provider, model, input_yen_per_mtok, output_yen_per_mtok FROM budget_prices ORDER BY provider, model;";
        using var reader = command.ExecuteReader();
        var prices = new List<BudgetPrice>();
        while (reader.Read())
            prices.Add(new BudgetPrice(reader.GetString(0), reader.GetString(1), ParseDecimal(reader.GetString(2)), ParseDecimal(reader.GetString(3))));
        return prices;
    }

    public void SetPrice(BudgetPrice price)
    {
        ArgumentNullException.ThrowIfNull(price);
        var provider = BudgetNames.Normalize(price.Provider, "provider");
        var model = BudgetNames.Normalize(price.Model, "model");
        if (price.InputYenPerMillionTokens is < 0 or > BudgetBounds.MaxYen || price.OutputYenPerMillionTokens is < 0 or > BudgetBounds.MaxYen)
            throw new ArgumentException($"Prices must be between 0 and {BudgetBounds.MaxYen} yen per 1M tokens.");

        var normalized = new BudgetPrice(provider, model, price.InputYenPerMillionTokens, price.OutputYenPerMillionTokens);
        var now = FormatTimestamp(DateTimeOffset.UtcNow);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO budget_prices (provider, model, input_yen_per_mtok, output_yen_per_mtok, updated_utc)
            VALUES ($provider, $model, $input, $output, $now)
            ON CONFLICT (provider, model) DO UPDATE SET
                input_yen_per_mtok = excluded.input_yen_per_mtok,
                output_yen_per_mtok = excluded.output_yen_per_mtok,
                updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$model", model);
        command.Parameters.AddWithValue("$input", FormatDecimal(price.InputYenPerMillionTokens));
        command.Parameters.AddWithValue("$output", FormatDecimal(price.OutputYenPerMillionTokens));
        command.Parameters.AddWithValue("$now", now);
        command.ExecuteNonQuery();
        FillUnknownCosts(connection, transaction, normalized, now);
        transaction.Commit();
    }

    /// <summary>
    /// Calls recorded before the model had a price have no cost. Once their token counts are known, the new price
    /// gives them one, so they stop being left out of yen totals. A cost that is already recorded is never changed.
    /// </summary>
    private static void FillUnknownCosts(SqliteConnection connection, SqliteTransaction transaction, BudgetPrice price, string now)
    {
        var pending = new List<(long Id, long Input, long Output)>();
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT id, input_tokens, output_tokens FROM budget_usage
                WHERE provider = $provider AND model = $model
                  AND cost_yen IS NULL AND input_tokens IS NOT NULL AND output_tokens IS NOT NULL;
                """;
            select.Parameters.AddWithValue("$provider", price.Provider);
            select.Parameters.AddWithValue("$model", price.Model);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                pending.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        foreach (var (id, input, output) in pending)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE budget_usage SET cost_yen = $cost, updated_utc = $now WHERE id = $id;";
            update.Parameters.AddWithValue("$cost", FormatDecimal(price.CostYen(input, output)));
            update.Parameters.AddWithValue("$now", now);
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }
    }

    public bool RemovePrice(string provider, string model)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM budget_prices WHERE provider = $provider AND model = $model;";
        command.Parameters.AddWithValue("$provider", BudgetNames.Normalize(provider, "provider"));
        command.Parameters.AddWithValue("$model", BudgetNames.Normalize(model, "model"));
        return command.ExecuteNonQuery() > 0;
    }

    public BudgetUsageRecord AddUsage(
        string provider,
        string model,
        long? taskId,
        long? inputTokens,
        long? outputTokens,
        decimal? costYen,
        DateTimeOffset createdUtc)
    {
        var normalizedProvider = BudgetNames.Normalize(provider, "provider");
        var normalizedModel = BudgetNames.Normalize(model, "model");
        ValidateUsageNumbers(inputTokens, outputTokens, costYen);
        var created = createdUtc.ToUniversalTime();

        using var connection = Open();
        // A write transaction, like SetPrice: if the caller looked for a price before the user entered it, the price
        // is either visible here, or SetPrice runs after this row exists and fills it in.
        using var transaction = connection.BeginTransaction();
        if (costYen is null && inputTokens.HasValue && outputTokens.HasValue &&
            ReadPrice(connection, transaction, normalizedProvider, normalizedModel) is { } price)
            costYen = price.CostYen(inputTokens.Value, outputTokens.Value);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO budget_usage (provider, model, task_id, input_tokens, output_tokens, cost_yen, created_utc, updated_utc)
            VALUES ($provider, $model, $taskId, $input, $output, $cost, $created, $created);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$provider", normalizedProvider);
        command.Parameters.AddWithValue("$model", normalizedModel);
        command.Parameters.AddWithValue("$taskId", taskId.HasValue ? taskId.Value : DBNull.Value);
        command.Parameters.AddWithValue("$input", inputTokens.HasValue ? inputTokens.Value : DBNull.Value);
        command.Parameters.AddWithValue("$output", outputTokens.HasValue ? outputTokens.Value : DBNull.Value);
        command.Parameters.AddWithValue("$cost", costYen.HasValue ? FormatDecimal(costYen.Value) : DBNull.Value);
        command.Parameters.AddWithValue("$created", FormatTimestamp(created));
        var id = (long)command.ExecuteScalar()!;
        transaction.Commit();
        return new BudgetUsageRecord(id, normalizedProvider, normalizedModel, taskId, inputTokens, outputTokens, costYen, created);
    }

    public BudgetUsageRecord? GetUsage(long id)
    {
        using var connection = Open();
        return ReadUsage(connection, null, id);
    }

    private static BudgetUsageRecord? ReadUsage(SqliteConnection connection, SqliteTransaction? transaction, long id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, provider, model, task_id, input_tokens, output_tokens, cost_yen, created_utc
            FROM budget_usage WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new BudgetUsageRecord(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetInt64(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetInt64(5),
            reader.IsDBNull(6) ? null : ParseDecimal(reader.GetString(6)),
            ParseTimestamp(reader.GetString(7)));
    }

    public BudgetUsageRecord? RecordActualUsage(long id, long? inputTokens, long? outputTokens)
    {
        ValidateUsageNumbers(inputTokens, outputTokens, null);
        using var connection = Open();
        // One write transaction reads the record and the price and saves the result. SetPrice is a write transaction
        // too, so the two cannot interleave: either the price is seen here, or SetPrice sees these token counts.
        using var transaction = connection.BeginTransaction();
        if (ReadUsage(connection, transaction, id) is not { } usage)
            return null;

        var input = inputTokens ?? usage.InputTokens;
        var output = outputTokens ?? usage.OutputTokens;
        var unchanged = input == usage.InputTokens && output == usage.OutputTokens;
        decimal? cost;
        if (unchanged && usage.CostYen.HasValue)
            cost = usage.CostYen; // Already recorded for these counts: a later price change does not rewrite it.
        else if (input == 0 && output == 0)
            cost = 0m; // Nothing was used (for example the call never reached the provider), whatever the price.
        else if (input.HasValue && output.HasValue && ReadPrice(connection, transaction, usage.Provider, usage.Model) is { } price)
            cost = price.CostYen(input.Value, output.Value);
        else
            cost = null; // Unknown until the counts and a price are both known; SetPrice fills it in then.

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE budget_usage
            SET input_tokens = $input, output_tokens = $output, cost_yen = $cost, updated_utc = $now
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$input", input.HasValue ? input.Value : DBNull.Value);
        command.Parameters.AddWithValue("$output", output.HasValue ? output.Value : DBNull.Value);
        command.Parameters.AddWithValue("$cost", cost.HasValue ? FormatDecimal(cost.Value) : DBNull.Value);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.ExecuteNonQuery();
        transaction.Commit();
        return usage with { InputTokens = input, OutputTokens = output, CostYen = cost };
    }

    private static BudgetPrice? ReadPrice(SqliteConnection connection, SqliteTransaction transaction, string provider, string model)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT input_yen_per_mtok, output_yen_per_mtok FROM budget_prices WHERE provider = $provider AND model = $model;";
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$model", model);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new BudgetPrice(provider, model, ParseDecimal(reader.GetString(0)), ParseDecimal(reader.GetString(1)))
            : null;
    }

    public BudgetUsageTotals GetTotals(DateTimeOffset? sinceUtc, long? taskId, string? provider)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        // Timestamps are always written as UTC round-trip text of one fixed width, so text order is time order.
        command.CommandText = """
            SELECT cost_yen FROM budget_usage
            WHERE ($since IS NULL OR created_utc >= $since)
              AND ($taskId IS NULL OR task_id = $taskId)
              AND ($provider IS NULL OR provider = $provider);
            """;
        command.Parameters.AddWithValue("$since", sinceUtc.HasValue ? FormatTimestamp(sinceUtc.Value) : DBNull.Value);
        command.Parameters.AddWithValue("$taskId", taskId.HasValue ? taskId.Value : DBNull.Value);
        command.Parameters.AddWithValue("$provider", provider is null ? DBNull.Value : BudgetNames.Normalize(provider, "provider"));
        using var reader = command.ExecuteReader();
        long calls = 0, unknown = 0;
        var cost = 0m;
        while (reader.Read())
        {
            calls++;
            if (reader.IsDBNull(0))
                unknown++;
            else
                cost += ParseDecimal(reader.GetString(0));
        }
        return new BudgetUsageTotals(calls, cost, unknown);
    }

    private static BudgetLimit ValidateLimit(BudgetLimit limit)
    {
        if (!Enum.IsDefined(limit.Unit))
            throw new ArgumentException("Unknown budget unit.");

        if (limit.Unit == BudgetUnit.PlanPercent)
        {
            if (limit.Period is not null)
                throw new ArgumentException("A plan-percent limit uses the period of its plan and takes no period of its own.");
            if (limit.Amount is < 0 or > 100)
                throw new ArgumentException("A plan-percent limit must be between 0 and 100.");
            return limit with { Provider = BudgetNames.Normalize(limit.Provider, "provider") };
        }

        if (limit.Period is not { } period || !Enum.IsDefined(period))
            throw new ArgumentException("A call or yen limit needs a period: day, week, month or task.");
        if (limit.Provider is not null)
            throw new ArgumentException("Call and yen limits apply to every provider and take no provider name.");
        if (limit.Unit == BudgetUnit.Calls)
        {
            if (limit.Amount is < 0 or > BudgetBounds.MaxCalls || limit.Amount != decimal.Truncate(limit.Amount))
                throw new ArgumentException($"A call limit must be a whole number between 0 and {BudgetBounds.MaxCalls}.");
        }
        else if (limit.Amount is < 0 or > BudgetBounds.MaxYen)
        {
            throw new ArgumentException($"A yen limit must be between 0 and {BudgetBounds.MaxYen}.");
        }
        return limit;
    }

    private static void ValidateUsageNumbers(long? inputTokens, long? outputTokens, decimal? costYen)
    {
        if (inputTokens is < 0 or > BudgetBounds.MaxTokens || outputTokens is < 0 or > BudgetBounds.MaxTokens)
            throw new ArgumentException($"Token counts must be between 0 and {BudgetBounds.MaxTokens}.");
        if (costYen is < 0)
            throw new ArgumentException("A cost cannot be negative.");
    }

    private static bool PlanExists(SqliteConnection connection, SqliteTransaction transaction, string provider)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM budget_plans WHERE provider = $provider;";
        command.Parameters.AddWithValue("$provider", provider);
        return command.ExecuteScalar() is not null;
    }

    private SqliteConnection Open() => SqliteDatabase.OpenConnection(_connectionString);

    private void EnsureSchema()
    {
        using var connection = Open();
        SqliteDatabase.EnableWalMode(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version > CurrentSchemaVersion)
            throw new InvalidOperationException($"Budget database schema {version} is newer than supported schema {CurrentSchemaVersion}.");
        if (version == CurrentSchemaVersion)
            return;

        using var transaction = connection.BeginTransaction();
        using var migrate = connection.CreateCommand();
        migrate.Transaction = transaction;
        migrate.CommandText = $"""
            CREATE TABLE IF NOT EXISTS budget_limits (
                unit TEXT NOT NULL,
                period TEXT NOT NULL,
                provider TEXT NOT NULL,
                amount TEXT NOT NULL,
                updated_utc TEXT NOT NULL,
                PRIMARY KEY (unit, period, provider)
            );
            CREATE TABLE IF NOT EXISTS budget_plans (
                provider TEXT NOT NULL PRIMARY KEY,
                period TEXT NOT NULL,
                calls_at_full_usage INTEGER NOT NULL,
                updated_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS budget_prices (
                provider TEXT NOT NULL,
                model TEXT NOT NULL,
                input_yen_per_mtok TEXT NOT NULL,
                output_yen_per_mtok TEXT NOT NULL,
                updated_utc TEXT NOT NULL,
                PRIMARY KEY (provider, model)
            );
            CREATE TABLE IF NOT EXISTS budget_usage (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                provider TEXT NOT NULL,
                model TEXT NOT NULL,
                task_id INTEGER NULL,
                input_tokens INTEGER NULL,
                output_tokens INTEGER NULL,
                cost_yen TEXT NULL,
                created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_budget_usage_created_utc ON budget_usage(created_utc);
            CREATE INDEX IF NOT EXISTS ix_budget_usage_task_id ON budget_usage(task_id);
            PRAGMA user_version = {CurrentSchemaVersion};
            """;
        migrate.ExecuteNonQuery();
        transaction.Commit();
    }

    private static string FormatDecimal(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static decimal ParseDecimal(string value) => decimal.Parse(value, NumberStyles.Number, CultureInfo.InvariantCulture);

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
}
