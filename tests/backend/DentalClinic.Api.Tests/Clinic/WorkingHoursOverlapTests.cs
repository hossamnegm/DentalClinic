using DentalClinic.Modules.Clinic.Domain;
using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Clinic;

/// <summary>
/// Weekly working intervals: [start, end) within one day; no overlap for the same doctor and weekday,
/// enforced by the PostgreSQL exclusion constraint <c>ex_doctor_working_hours_no_overlap</c> — including
/// under concurrent transactions, where no read-then-write check could be relied on.
/// </summary>
public sealed class WorkingHoursOverlapTests(ClinicDatabaseFixture database) : ClinicDatabaseTestBase(database)
{
    private const string NoOverlap = "ex_doctor_working_hours_no_overlap";
    private const int Monday = (int)DayOfWeek.Monday;

    [Fact]
    public async Task Split_shift_and_adjacent_intervals_are_valid()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();

        await InsertWorkingHoursAsync(doctor, Monday, "09:00", "12:00");
        await InsertWorkingHoursAsync(doctor, Monday, "14:00", "18:00"); // split shift
        await InsertWorkingHoursAsync(doctor, Monday, "18:00", "20:00"); // adjacent: end is exclusive
        await InsertWorkingHoursAsync(doctor, Monday, "00:00", "09:00"); // adjacent on the other side

        Assert.Equal(4, await CountAsync("doctor_working_hours"));
    }

    [Theory]
    [InlineData("11:00", "13:00")] // overlaps the end
    [InlineData("08:00", "09:30")] // overlaps the start
    [InlineData("10:00", "11:00")] // inside
    [InlineData("08:00", "13:00")] // covers
    [InlineData("09:00", "12:00")] // identical
    public async Task Overlapping_interval_for_same_doctor_and_weekday_is_rejected(string start, string end)
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();
        await InsertWorkingHoursAsync(doctor, Monday, "09:00", "12:00");

        await AssertRejectedAsync(PostgresErrorCodes.ExclusionViolation, NoOverlap, () => InsertWorkingHoursAsync(doctor, Monday, start, end));
        Assert.Equal(1, await CountAsync("doctor_working_hours"));
    }

    [Fact]
    public async Task Same_times_on_another_weekday_or_for_another_doctor_are_independent()
    {
        await ArrangeEmptyDatabaseAsync();
        var first = await InsertDoctorAsync("A");
        var second = await InsertDoctorAsync("B");

        await InsertWorkingHoursAsync(first, Monday, "09:00", "12:00");
        await InsertWorkingHoursAsync(first, (int)DayOfWeek.Tuesday, "09:00", "12:00");
        await InsertWorkingHoursAsync(second, Monday, "09:00", "12:00");

        Assert.Equal(3, await CountAsync("doctor_working_hours"));
    }

    [Theory]
    [InlineData(1, "12:00", "12:00", "ck_doctor_working_hours_start_before_end")]
    [InlineData(1, "13:00", "12:00", "ck_doctor_working_hours_start_before_end")]
    [InlineData(7, "09:00", "12:00", "ck_doctor_working_hours_weekday_range")]
    [InlineData(-1, "09:00", "12:00", "ck_doctor_working_hours_weekday_range")]
    public async Task Invalid_interval_or_weekday_is_rejected(int weekday, string start, string end, string constraint)
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, constraint, () => InsertWorkingHoursAsync(doctor, weekday, start, end));
    }

    [Fact]
    public async Task Overlap_through_EF_SaveChanges_is_rejected_by_the_database()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();
        await InsertWorkingHoursAsync(doctor, Monday, "09:00", "12:00");

        await using var scope = Database.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        db.DoctorWorkingHours.Add(new DoctorWorkingHours(doctor, DayOfWeek.Monday, new(11, 0), new(13, 0)));

        var rejection = await AssertRejectedAsync(PostgresErrorCodes.ExclusionViolation, NoOverlap, () => db.SaveChangesAsync(Ct));
        Assert.Equal("doctor_working_hours", rejection.TableName);
    }

    // ---- concurrency ----

    [Fact]
    public async Task Concurrent_overlapping_insert_waits_for_the_first_transaction_and_is_rejected_when_it_commits()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();

        await using var first = await OpenConnectionAsync();
        await using var firstTransaction = await first.BeginTransactionAsync(Ct);
        await InsertWorkingHoursAsync(first, doctor, "09:00", "12:00");

        await using var second = await OpenConnectionAsync();
        var secondInsert = InsertInOwnTransactionAsync(second, doctor, "11:00", "13:00");
        await WaitUntilBlockedOnLockAsync(second.ProcessID);

        await firstTransaction.CommitAsync(Ct);

        await AssertRejectedAsync(PostgresErrorCodes.ExclusionViolation, NoOverlap, () => secondInsert);
        Assert.Equal(1, await CountAsync("doctor_working_hours"));
    }

    [Fact]
    public async Task Concurrent_overlapping_insert_succeeds_when_the_first_transaction_rolls_back()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();

        await using var first = await OpenConnectionAsync();
        await using var firstTransaction = await first.BeginTransactionAsync(Ct);
        await InsertWorkingHoursAsync(first, doctor, "09:00", "12:00");

        await using var second = await OpenConnectionAsync();
        var secondInsert = InsertInOwnTransactionAsync(second, doctor, "11:00", "13:00");
        await WaitUntilBlockedOnLockAsync(second.ProcessID);

        await firstTransaction.RollbackAsync(Ct);

        await secondInsert; // the database, not an earlier read, decided the outcome
        Assert.Equal(1, await CountAsync("doctor_working_hours"));
    }

    [Fact]
    public async Task Many_parallel_overlapping_saves_through_EF_produce_exactly_one_interval()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync();
        const int attempts = 12;
        using var start = new ManualResetEventSlim(false);

        var tasks = Enumerable.Range(0, attempts).Select(i => Task.Run(async () =>
        {
            await using var scope = Database.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            // Every candidate overlaps every other one (all contain 10:00–10:30).
            db.DoctorWorkingHours.Add(new DoctorWorkingHours(doctor, DayOfWeek.Monday, new(9, i), new(10, 30 + i)));
            await db.Database.OpenConnectionAsync(Ct); // connect before the gate so saves really race
            start.Wait(Ct);
            try
            {
                await db.SaveChangesAsync(Ct);
                return (string?)null;
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
            {
                return $"{pg.SqlState}:{pg.ConstraintName}";
            }
        })).ToList();

        await Task.Delay(200, Ct);
        start.Set();
        var outcomes = await Task.WhenAll(tasks);

        Assert.Equal(1, outcomes.Count(o => o is null));
        Assert.All(outcomes.Where(o => o is not null), o => Assert.Equal($"{PostgresErrorCodes.ExclusionViolation}:{NoOverlap}", o));
        Assert.Equal(1, await CountAsync("doctor_working_hours"));
    }

    [Fact]
    public async Task Parallel_inserts_for_different_doctors_all_succeed()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctors = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            doctors.Add(await InsertDoctorAsync($"Doctor {i}"));
        }

        await Task.WhenAll(doctors.Select(d => Task.Run(() => InsertWorkingHoursAsync(d, Monday, "09:00", "12:00"), Ct)));

        Assert.Equal(6, await CountAsync("doctor_working_hours"));
    }

    private static Task InsertWorkingHoursAsync(NpgsqlConnection connection, Guid doctorId, string start, string end) =>
        ExecuteAsync(
            connection,
            "INSERT INTO clinic.doctor_working_hours (id, doctor_id, weekday, start_local_time, end_local_time) VALUES (@id, @d, @w, @s, @e)",
            ("id", Guid.CreateVersion7()), ("d", doctorId), ("w", (short)Monday), ("s", TimeOnly.Parse(start)), ("e", TimeOnly.Parse(end)));

    private static async Task InsertInOwnTransactionAsync(NpgsqlConnection connection, Guid doctorId, string start, string end)
    {
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await InsertWorkingHoursAsync(connection, doctorId, start, end);
        await transaction.CommitAsync(Ct);
    }

    /// <summary>Proves the second transaction is genuinely waiting on the first (not merely scheduled later).</summary>
    private async Task WaitUntilBlockedOnLockAsync(int backendPid)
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
}
