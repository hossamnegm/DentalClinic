using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Clinic.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// Architect review P1 (time of check / time of use): every commit attempt must revalidate with CURRENT data, after
/// taking its locks and before writing occupancy; deadlock retries must not reuse stale schedule, slot, clock or proof.
/// The <see cref="IBookingAttemptObserver"/> seam runs inside the attempt, after the locks, before validation.
/// </summary>
public sealed class TransactionTimeValidationTests(PostgresDatabaseFixture database) : BookingFlowTestBase(database)
{
    private const string TenLocal = "2030-01-06T08:00:00Z"; // Sunday 10:00 Cairo

    [Fact]
    public async Task A_closure_added_after_preflight_is_seen_by_the_commit_attempt()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        var observer = new ScriptedObserver((attempt, _) => attempt == 1 ? InsertClosureAsync(doctor, new DateOnly(2030, 1, 6), "09:00", "11:00") : Task.CompletedTask);

        var response = await BookAsync(observer, doctor, service, TenLocal);

        AssertProblem(response, HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        await AssertNothingBookedAsync();
    }

    [Fact]
    public async Task A_service_deactivated_after_preflight_cannot_be_booked()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        var observer = new ScriptedObserver((_, _) => ExecuteAsync("UPDATE clinic.services SET is_active = false WHERE id = @id", ("id", service)));

        AssertProblem(await BookAsync(observer, doctor, service, TenLocal), HttpStatusCode.NotFound, "booking.service_not_found");
        await AssertNothingBookedAsync();
    }

    [Fact]
    public async Task Clock_advancing_past_the_lead_time_between_preflight_and_commit_is_enforced()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(weekday: 6, start: "12:00", end: "16:00"); // Saturday = today, now 12:00
        var clock = new ManualTimeProvider(Now);
        var observer = new ScriptedObserver((_, _) =>
        {
            clock.Advance(TimeSpan.FromMinutes(31)); // 12:31 + 60 min lead time > 13:30
            return Task.CompletedTask;
        });

        // A 60-minute proof lifetime isolates the lead-time rule (the proof is still valid after 31 minutes).
        var response = await BookAsync(observer, doctor, service, "2030-01-05T11:30:00Z", clock,
            DevSettings(("Booking:Availability:MinimumLeadTimeMinutes", "60"), ("Patients:Otp:ProofLifetimeMinutes", "60")));

        AssertProblem(response, HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        await AssertNothingBookedAsync();
    }

    [Fact]
    public async Task A_proof_expiring_between_preflight_and_commit_cannot_book()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        var clock = new ManualTimeProvider(Now);
        var observer = new ScriptedObserver((_, _) =>
        {
            clock.Advance(TimeSpan.FromMinutes(15)); // proof lifetime is 15 minutes
            return Task.CompletedTask;
        });

        AssertProblem(await BookAsync(observer, doctor, service, TenLocal, clock), HttpStatusCode.Unauthorized, "booking.verification_required");
        await AssertNothingBookedAsync();
    }

    [Fact]
    public async Task A_deadlock_retry_revalidates_against_the_schedule_as_it_is_now()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        var observer = new ScriptedObserver(async (attempt, _) =>
        {
            if (attempt == 1)
            {
                // The schedule changes while attempt 1 is in flight, then attempt 1 dies of a deadlock.
                await InsertClosureAsync(doctor, new DateOnly(2030, 1, 6), "10:00", "10:30");
                throw Deadlock();
            }
        });

        var response = await BookAsync(observer, doctor, service, TenLocal);

        AssertProblem(response, HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable"); // attempt 2 saw the closure
        Assert.Equal([1, 2], observer.Attempts);
        await AssertNothingBookedAsync();
    }

    [Fact]
    public async Task A_deadlock_retry_uses_a_fresh_clock_reading()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(weekday: 6, start: "12:00", end: "16:00");
        var clock = new ManualTimeProvider(Now);
        var observer = new ScriptedObserver((attempt, _) =>
        {
            if (attempt == 1)
            {
                clock.Advance(TimeSpan.FromMinutes(31)); // 12:31 + 60 min lead time > 13:30
                throw Deadlock();
            }

            return Task.CompletedTask;
        });

        var settings = DevSettings(("Booking:Availability:MinimumLeadTimeMinutes", "60"), ("Patients:Otp:ProofLifetimeMinutes", "60"));
        AssertProblem(await BookAsync(observer, doctor, service, "2030-01-05T11:30:00Z", clock, settings),
            HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable"); // attempt 2 used the new clock reading
        Assert.Equal([1, 2], observer.Attempts);
    }

    [Fact]
    public async Task A_deadlock_retry_still_books_when_nothing_changed()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        var observer = new ScriptedObserver((attempt, _) => attempt == 1 ? throw Deadlock() : Task.CompletedTask);

        var response = await BookAsync(observer, doctor, service, TenLocal);

        Assert.Equal(HttpStatusCode.Created, response.Status);
        Assert.Equal(1, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task A_schedule_writer_following_the_lock_contract_waits_for_an_in_flight_booking()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        var locksHeld = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var observer = new ScriptedObserver(async (_, ct) =>
        {
            locksHeld.TrySetResult();
            await release.Task.WaitAsync(ct);
        });

        await using var factory = DevFactory(configure: s => s.Replace(ServiceDescriptor.Singleton<IBookingAttemptObserver>(observer)));
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(500));
        var booking = PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), NewKey());
        await locksHeld.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // A schedule writer (future admin API / provisioning script) takes the EXCLUSIVE doctor lock.
        await using var writer = await OpenConnectionAsync();
        await using var writerTx = await writer.BeginTransactionAsync(Ct);
        var writerLock = LockExclusiveAsync(writer, doctor);
        await WaitUntilAdvisoryWaitAsync(writer.ProcessID);   // the writer is blocked by the booking's shared lock

        release.SetResult();
        var created = await booking;
        Assert.Equal(HttpStatusCode.Created, created.Status); // the booking validated and committed first

        await writerLock;                                       // only now does the writer get the lock
        await ExecuteAsync(writer, "INSERT INTO clinic.doctor_schedule_exceptions (id, doctor_id, local_date, kind) VALUES (@id, @d, '2030-01-06', 'closed')",
            ("id", Guid.CreateVersion7()), ("d", doctor));
        await writerTx.CommitAsync(Ct);
        Assert.Equal(1, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task A_booking_waits_for_a_schedule_writer_and_then_validates_against_its_change()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(501));

        // The writer holds the exclusive lock and has already changed the schedule, but not committed.
        await using var writer = await OpenConnectionAsync();
        await using var writerTx = await writer.BeginTransactionAsync(Ct);
        await LockExclusiveAsync(writer, doctor);
        await ExecuteAsync(writer, "INSERT INTO clinic.doctor_schedule_exceptions (id, doctor_id, local_date, kind) VALUES (@id, @d, '2030-01-06', 'closed')",
            ("id", Guid.CreateVersion7()), ("d", doctor));

        var booking = PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), NewKey());
        await WaitUntilAdvisoryWaitAsync(null);                // the booking waits for the writer
        Assert.False(booking.IsCompleted);

        await writerTx.CommitAsync(Ct);

        AssertProblem(await booking, HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable"); // saw the closure
        await AssertNothingBookedAsync();
    }

    // ---- helpers ----

    private async Task<(HttpStatusCode Status, JsonDocument Body)> BookAsync(
        ScriptedObserver observer, Guid doctor, Guid service, string startAtUtc, ManualTimeProvider? clock = null, Dictionary<string, string?>? settings = null)
    {
        await using var factory = DevFactory(clock ?? new ManualTimeProvider(Now), settings,
            s => s.Replace(ServiceDescriptor.Singleton<IBookingAttemptObserver>(observer)));
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(510 + Interlocked.Increment(ref phoneCounter)));
        return await PostAsync(client, "/api/appointments", Booking(doctor, service, startAtUtc, token), NewKey());
    }

    private static int phoneCounter;

    private async Task AssertNothingBookedAsync()
    {
        Assert.Equal(0, await CountAsync("booking.appointments"));
        Assert.Equal(0, await CountAsync("booking.calendar_entries"));
        Assert.Equal(0, await CountAsync("booking.idempotency_records"));
        Assert.Equal(0, await CountAsync("booking.outbox_messages"));
    }

    private static PostgresException Deadlock() => new("simulated deadlock", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);

    private static async Task LockExclusiveAsync(NpgsqlConnection connection, Guid doctor)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection);
        command.Parameters.AddWithValue("key", ClinicScheduleLock.KeyFor(doctor));
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Waits until a backend (the given one, or any other backend of this database) waits on an advisory lock.</summary>
    private async Task WaitUntilAdvisoryWaitAsync(int? pid)
    {
        await using var monitor = await OpenConnectionAsync();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND wait_event = 'advisory' AND (@pid IS NULL OR pid = @pid)",
                monitor);
            command.Parameters.Add(new NpgsqlParameter("pid", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)pid ?? DBNull.Value });
            if ((long)(await command.ExecuteScalarAsync(Ct))! > 0)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail("No backend waited on the doctor schedule advisory lock.");
    }

    private sealed class ScriptedObserver(Func<int, CancellationToken, Task> onLocksAcquired) : IBookingAttemptObserver
    {
        public List<int> Attempts { get; } = [];

        public Task OnLocksAcquiredAsync(int attempt, CancellationToken cancellationToken)
        {
            lock (Attempts)
            {
                Attempts.Add(attempt);
            }

            return onLocksAcquired(attempt, cancellationToken);
        }
    }
}
