using Npgsql;

namespace DentalClinic.Api.Tests.Database;

/// <summary>
/// Shared helpers for real-PostgreSQL Clinic and Booking tests. Rows are inserted with raw SQL where a test must prove the
/// <b>database</b> enforces a rule even when application validation is bypassed.
/// </summary>
[Collection(PostgresDatabaseCollection.Name)]
public abstract class DatabaseTestBase(PostgresDatabaseFixture database)
{
    protected PostgresDatabaseFixture Database { get; } = database;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Skips when no database is configured; otherwise empties the Clinic and Booking tables.</summary>
    protected async Task ArrangeEmptyDatabaseAsync()
    {
        Database.SkipIfUnavailable();
        await Database.ResetAsync();
    }

    protected async Task<NpgsqlConnection> OpenConnectionAsync()
    {
        var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    protected async Task<int> ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenConnectionAsync();
        return await ExecuteAsync(connection, sql, parameters);
    }

    protected static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Row count of a table; unqualified names are in schema <c>clinic</c>.</summary>
    protected async Task<long> CountAsync(string table)
    {
        await using var connection = await OpenConnectionAsync();
        var qualified = table.Contains('.', StringComparison.Ordinal) ? table : $"clinic.{table}";
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {qualified}", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    protected async Task<Guid> InsertDoctorAsync(string name = "Doctor", bool isActive = true)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            "INSERT INTO clinic.doctors (id, name, is_active) VALUES (@id, @name, @active)",
            ("id", id), ("name", name), ("active", isActive));
        return id;
    }

    protected async Task<Guid> InsertServiceAsync(string name = "Service", int duration = 30, int buffer = 0, decimal? price = null, bool isActive = true)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            "INSERT INTO clinic.services (id, name, duration_minutes, buffer_minutes, price, is_active) VALUES (@id, @name, @duration, @buffer, @price, @active)",
            ("id", id), ("name", name), ("duration", duration), ("buffer", buffer), ("price", price), ("active", isActive));
        return id;
    }

    protected Task<int> LinkAsync(Guid doctorId, Guid serviceId) =>
        ExecuteAsync(
            "INSERT INTO clinic.doctor_services (doctor_id, service_id) VALUES (@d, @s)",
            ("d", doctorId), ("s", serviceId));

    protected Task<int> InsertWorkingHoursAsync(Guid doctorId, int weekday, string start, string end) =>
        ExecuteAsync(
            "INSERT INTO clinic.doctor_working_hours (id, doctor_id, weekday, start_local_time, end_local_time) VALUES (@id, @d, @w, @s, @e)",
            ("id", Guid.CreateVersion7()), ("d", doctorId), ("w", (short)weekday), ("s", TimeOnly.Parse(start)), ("e", TimeOnly.Parse(end)));

    protected Task<int> InsertClosureAsync(Guid doctorId, DateOnly date, string? start = null, string? end = null) =>
        ExecuteAsync(
            "INSERT INTO clinic.doctor_schedule_exceptions (id, doctor_id, local_date, kind, start_local_time, end_local_time) VALUES (@id, @d, @date, 'closed', @s, @e)",
            ("id", Guid.CreateVersion7()), ("d", doctorId), ("date", date),
            ("s", start is null ? null : TimeOnly.Parse(start)), ("e", end is null ? null : TimeOnly.Parse(end)));

    /// <summary>Inserts a booking.calendar_entries row with raw SQL (bypassing application validation).</summary>
    protected async Task<Guid> InsertCalendarEntryAsync(
        Guid doctorId, DateTime startUtc, DateTime endUtc, string kind = "block", bool isActive = true, NpgsqlConnection? connection = null)
    {
        var id = Guid.CreateVersion7();
        const string sql =
            "INSERT INTO booking.calendar_entries (id, doctor_id, kind, start_at_utc, end_at_utc, is_active, created_at_utc, updated_at_utc) " +
            "VALUES (@id, @d, @kind, @s, @e, @active, now(), now())";
        (string, object?)[] parameters = [("id", id), ("d", doctorId), ("kind", kind), ("s", startUtc), ("e", endUtc), ("active", isActive)];
        if (connection is null)
        {
            await ExecuteAsync(sql, parameters);
        }
        else
        {
            await ExecuteAsync(connection, sql, parameters);
        }

        return id;
    }

    /// <summary>UTC <see cref="DateTime"/> from an ISO-8601 instant such as <c>2030-01-07T08:00:00Z</c>.</summary>
    protected static DateTime Utc(string iso) =>
        DateTime.Parse(iso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

    /// <summary>Proves the second transaction is genuinely waiting on the first (not merely scheduled later).</summary>
    protected async Task WaitUntilBlockedOnLockAsync(int backendPid)
    {
        await using var monitor = await OpenConnectionAsync();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await using var command = new NpgsqlCommand("SELECT wait_event_type FROM pg_stat_activity WHERE pid = @pid", monitor);
            command.Parameters.AddWithValue("pid", backendPid);
            if (await command.ExecuteScalarAsync(Ct) is "Lock")
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail($"Backend {backendPid} never blocked on a lock.");
    }

    protected static async Task<List<string>> QueryStringsAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    /// <summary>The PostgreSQL error anywhere in an exception chain (EF and its execution strategy wrap it).</summary>
    protected static PostgresException? FindPostgresException(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres;
            }
        }

        return null;
    }

    /// <summary>
    /// Outcome label of one racing insert that lost. A loser is refused by the exclusion constraint (23P01) or,
    /// when several waiters on the same GiST index entries collide, aborted by PostgreSQL's deadlock detector
    /// (40P01). Either way it did not commit, so the invariant holds; callers that write must handle both.
    /// </summary>
    protected static string RaceLoserOutcome(PostgresException postgres) =>
        postgres.SqlState == PostgresErrorCodes.DeadlockDetected ? postgres.SqlState : $"{postgres.SqlState}:{postgres.ConstraintName}";

    /// <summary>Asserts that <paramref name="act"/> fails with the given PostgreSQL SQLSTATE and constraint name.</summary>
    protected static async Task<PostgresException> AssertRejectedAsync(string sqlState, string constraintName, Func<Task> act)
    {
        var exception = await Record.ExceptionAsync(act);
        var postgres = FindPostgresException(exception);
        Assert.True(postgres is not null, $"Expected PostgreSQL error {sqlState} ({constraintName}) but got: {exception?.GetType().Name ?? "no exception"}");
        Assert.Equal(sqlState, postgres.SqlState);
        Assert.Equal(constraintName, postgres.ConstraintName);
        return postgres;
    }
}
