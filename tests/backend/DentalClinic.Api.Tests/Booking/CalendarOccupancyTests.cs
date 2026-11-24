using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// booking.calendar_entries invariants enforced by PostgreSQL itself (raw SQL bypasses the application):
/// valid intervals, known kinds, and no overlap between ACTIVE entries of the same doctor, also under concurrency.
/// </summary>
public sealed class CalendarOccupancyTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private const string NoOverlap = "ex_calendar_entries_doctor_no_overlap";

    private static readonly DateTime NineUtc = new(2030, 1, 7, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime TenUtc = NineUtc.AddHours(1);
    private static readonly DateTime ElevenUtc = NineUtc.AddHours(2);

    [Fact]
    public async Task End_must_be_after_start()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = Guid.CreateVersion7();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_calendar_entries_end_after_start",
            () => InsertCalendarEntryAsync(doctor, TenUtc, NineUtc));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_calendar_entries_end_after_start",
            () => InsertCalendarEntryAsync(doctor, TenUtc, TenUtc));
    }

    [Fact]
    public async Task Kind_must_be_appointment_or_block()
    {
        await ArrangeEmptyDatabaseAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_calendar_entries_kind",
            () => InsertCalendarEntryAsync(Guid.CreateVersion7(), NineUtc, TenUtc, kind: "holiday"));
    }

    [Theory]
    [InlineData("08:30", "09:30")] // overlaps the start
    [InlineData("09:30", "10:30")] // overlaps the end
    [InlineData("09:15", "09:45")] // inside
    [InlineData("08:00", "11:00")] // contains
    [InlineData("09:00", "10:00")] // identical
    public async Task Active_overlapping_entries_of_the_same_doctor_are_rejected(string start, string end)
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = Guid.CreateVersion7();
        await InsertCalendarEntryAsync(doctor, NineUtc, TenUtc, kind: "appointment");

        var rejection = await AssertRejectedAsync(PostgresErrorCodes.ExclusionViolation, NoOverlap,
            () => InsertCalendarEntryAsync(doctor, At(start), At(end)));
        Assert.Equal("calendar_entries", rejection.TableName);
    }

    [Fact]
    public async Task Adjacent_entries_are_allowed_because_intervals_are_half_open()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = Guid.CreateVersion7();

        await InsertCalendarEntryAsync(doctor, NineUtc, TenUtc, kind: "appointment");
        await InsertCalendarEntryAsync(doctor, TenUtc, ElevenUtc, kind: "block");
        await InsertCalendarEntryAsync(doctor, NineUtc.AddHours(-1), NineUtc, kind: "appointment");

        Assert.Equal(3, await CountAsync("booking.calendar_entries"));
    }

    [Fact]
    public async Task Inactive_entries_never_conflict_and_blocks_occupy_like_appointments()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = Guid.CreateVersion7();

        await InsertCalendarEntryAsync(doctor, NineUtc, TenUtc, kind: "appointment", isActive: false);
        await InsertCalendarEntryAsync(doctor, NineUtc, TenUtc, kind: "block", isActive: false);
        await InsertCalendarEntryAsync(doctor, NineUtc, TenUtc, kind: "block"); // active, overlaps only inactive history

        await AssertRejectedAsync(PostgresErrorCodes.ExclusionViolation, NoOverlap,
            () => InsertCalendarEntryAsync(doctor, NineUtc.AddMinutes(30), TenUtc.AddMinutes(30), kind: "appointment"));
    }

    [Fact]
    public async Task Reactivating_an_entry_that_now_overlaps_is_rejected()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = Guid.CreateVersion7();
        var released = await InsertCalendarEntryAsync(doctor, NineUtc, TenUtc, isActive: false);
        await InsertCalendarEntryAsync(doctor, NineUtc, TenUtc);

        await AssertRejectedAsync(PostgresErrorCodes.ExclusionViolation, NoOverlap,
            () => ExecuteAsync("UPDATE booking.calendar_entries SET is_active = true WHERE id = @id", ("id", released)));
    }

    [Fact]
    public async Task Different_doctors_may_overlap()
    {
        await ArrangeEmptyDatabaseAsync();

        await InsertCalendarEntryAsync(Guid.CreateVersion7(), NineUtc, TenUtc);
        await InsertCalendarEntryAsync(Guid.CreateVersion7(), NineUtc, TenUtc);

        Assert.Equal(2, await CountAsync("booking.calendar_entries"));
    }

    [Fact]
    public async Task Overlap_through_EF_SaveChanges_is_rejected_and_deactivation_releases_the_interval()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = Guid.CreateVersion7();
        var now = DateTime.UtcNow;

        await using (var scope = Database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
            db.CalendarEntries.Add(new CalendarEntry(doctor, CalendarEntryKind.Appointment, NineUtc, TenUtc, now));
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = Database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
            db.CalendarEntries.Add(new CalendarEntry(doctor, CalendarEntryKind.Block, NineUtc.AddMinutes(45), ElevenUtc, now));
            await AssertRejectedAsync(PostgresErrorCodes.ExclusionViolation, NoOverlap, () => db.SaveChangesAsync(Ct));
        }

        await using (var scope = Database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
            var existing = await db.CalendarEntries.SingleAsync(Ct);
            existing.Deactivate(now);
            db.CalendarEntries.Add(new CalendarEntry(doctor, CalendarEntryKind.Block, NineUtc.AddMinutes(45), ElevenUtc, now));
            await db.SaveChangesAsync(Ct); // released interval no longer occupies
        }

        Assert.Equal(2, await CountAsync("booking.calendar_entries"));
    }

    [Fact]
    public async Task Timestamps_round_trip_as_utc_instants()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = Guid.CreateVersion7();
        await InsertCalendarEntryAsync(doctor, NineUtc, TenUtc);

        await using var scope = Database.CreateScope();
        var entry = await scope.ServiceProvider.GetRequiredService<BookingDbContext>().CalendarEntries.AsNoTracking().SingleAsync(Ct);

        Assert.Equal(NineUtc, entry.StartAtUtc);
        Assert.Equal(DateTimeKind.Utc, entry.StartAtUtc.Kind);
        Assert.Equal(TenUtc, entry.EndAtUtc);
    }

    // ---- concurrency ----

    [Fact]
    public async Task Concurrent_overlapping_insert_waits_for_the_first_transaction_and_is_rejected_when_it_commits()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = Guid.CreateVersion7();

        await using var first = await OpenConnectionAsync();
        await using var firstTransaction = await first.BeginTransactionAsync(Ct);
        await InsertCalendarEntryAsync(doctor, NineUtc, TenUtc, kind: "appointment", connection: first);

        await using var second = await OpenConnectionAsync();
        var secondInsert = InsertInOwnTransactionAsync(second, doctor, NineUtc.AddMinutes(30), TenUtc.AddMinutes(30));
        await WaitUntilBlockedOnLockAsync(second.ProcessID);

        await firstTransaction.CommitAsync(Ct);

        await AssertRejectedAsync(PostgresErrorCodes.ExclusionViolation, NoOverlap, () => secondInsert);
        Assert.Equal(1, await CountAsync("booking.calendar_entries"));
    }

    [Fact]
    public async Task Concurrent_overlapping_insert_succeeds_when_the_first_transaction_rolls_back()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = Guid.CreateVersion7();

        await using var first = await OpenConnectionAsync();
        await using var firstTransaction = await first.BeginTransactionAsync(Ct);
        await InsertCalendarEntryAsync(doctor, NineUtc, TenUtc, kind: "appointment", connection: first);

        await using var second = await OpenConnectionAsync();
        var secondInsert = InsertInOwnTransactionAsync(second, doctor, NineUtc.AddMinutes(30), TenUtc.AddMinutes(30));
        await WaitUntilBlockedOnLockAsync(second.ProcessID);

        await firstTransaction.RollbackAsync(Ct);

        await secondInsert; // the database, not an earlier read, decided the outcome
        Assert.Equal(1, await CountAsync("booking.calendar_entries"));
    }

    [Fact]
    public async Task Many_parallel_overlapping_saves_through_EF_produce_exactly_one_active_entry()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = Guid.CreateVersion7();
        const int attempts = 12;
        using var start = new ManualResetEventSlim(false);

        var tasks = Enumerable.Range(0, attempts).Select(i => Task.Run(async () =>
        {
            await using var scope = Database.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
            // Every candidate contains 09:30–10:00, so all overlap each other.
            db.CalendarEntries.Add(new CalendarEntry(
                doctor, CalendarEntryKind.Appointment, NineUtc.AddMinutes(i), TenUtc.AddMinutes(i), DateTime.UtcNow));
            await db.Database.OpenConnectionAsync(Ct); // connect before the gate so saves really race
            start.Wait(Ct);
            try
            {
                await db.SaveChangesAsync(Ct);
                return (string?)null;
            }
            catch (Exception ex) when (FindPostgresException(ex) is { } pg)
            {
                return RaceLoserOutcome(pg);
            }
        })).ToList();

        await Task.Delay(200, Ct);
        start.Set();
        var outcomes = await Task.WhenAll(tasks);

        Assert.Equal(1, outcomes.Count(o => o is null));
        // Every loser is refused (23P01) or deadlock-aborted (40P01); none of them committed.
        Assert.All(outcomes.Where(o => o is not null), o => Assert.Contains(o, new[] { $"{PostgresErrorCodes.ExclusionViolation}:{NoOverlap}", PostgresErrorCodes.DeadlockDetected }));
        Assert.Equal(1, await CountAsync("booking.calendar_entries"));
    }

    [Fact]
    public async Task Parallel_inserts_for_different_doctors_all_succeed()
    {
        await ArrangeEmptyDatabaseAsync();

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            Task.Run(() => InsertCalendarEntryAsync(Guid.CreateVersion7(), NineUtc, TenUtc), Ct)));

        Assert.Equal(6, await CountAsync("booking.calendar_entries"));
    }

    [Fact]
    public void Domain_entity_rejects_invalid_intervals_before_reaching_the_database()
    {
        var now = DateTime.UtcNow;
        var doctor = Guid.CreateVersion7();

        Assert.Throws<ArgumentException>(() => new CalendarEntry(doctor, CalendarEntryKind.Block, TenUtc, NineUtc, now));
        Assert.Throws<ArgumentException>(() => new CalendarEntry(doctor, CalendarEntryKind.Block, NineUtc, NineUtc, now));
        Assert.Throws<ArgumentException>(() => new CalendarEntry(Guid.Empty, CalendarEntryKind.Block, NineUtc, TenUtc, now));
        Assert.Throws<ArgumentException>(() => new CalendarEntry(doctor, CalendarEntryKind.Block, DateTime.SpecifyKind(NineUtc, DateTimeKind.Local), TenUtc, now));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CalendarEntry(doctor, (CalendarEntryKind)99, NineUtc, TenUtc, now));
    }

    private Task InsertInOwnTransactionAsync(NpgsqlConnection connection, Guid doctorId, DateTime start, DateTime end) =>
        Task.Run(async () =>
        {
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await InsertCalendarEntryAsync(doctorId, start, end, kind: "appointment", connection: connection);
            await transaction.CommitAsync(Ct);
        });

    private static DateTime At(string utcTime) => NineUtc.Date.Add(TimeSpan.Parse(utcTime, System.Globalization.CultureInfo.InvariantCulture));
}
