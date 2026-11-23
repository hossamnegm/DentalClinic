using Npgsql;

namespace DentalClinic.Api.Tests.Clinic;

/// <summary>
/// Shared helpers for real-PostgreSQL Clinic tests. Rows are inserted with raw SQL where a test must prove the
/// <b>database</b> enforces a rule even when application validation is bypassed.
/// </summary>
[Collection(ClinicDatabaseCollection.Name)]
public abstract class ClinicDatabaseTestBase(ClinicDatabaseFixture database)
{
    protected ClinicDatabaseFixture Database { get; } = database;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Skips when no database is configured; otherwise empties the Clinic tables.</summary>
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

    protected async Task<long> CountAsync(string table)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM clinic.{table}", connection);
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

    /// <summary>Asserts that <paramref name="act"/> fails with the given PostgreSQL SQLSTATE and constraint name.</summary>
    protected static async Task<PostgresException> AssertRejectedAsync(string sqlState, string constraintName, Func<Task> act)
    {
        var exception = await Record.ExceptionAsync(act);
        var postgres = exception as PostgresException ?? exception?.InnerException as PostgresException;
        Assert.True(postgres is not null, $"Expected PostgreSQL error {sqlState} ({constraintName}) but got: {exception?.GetType().Name ?? "no exception"}");
        Assert.Equal(sqlState, postgres.SqlState);
        Assert.Equal(constraintName, postgres.ConstraintName);
        return postgres;
    }
}
