using DentalClinic.Modules.Booking.Features.CreateAppointment;
using Npgsql;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// Classification of PostgreSQL errors in the booking command (no database needed): precise SQLSTATE + constraint
/// matching, whole-transaction retries for deadlocks, and 409 only for a confirmed conflict.
/// </summary>
public sealed class BookingRetryPolicyTests
{
    private static readonly CreateAppointmentOutcome Success = new CreateAppointmentOutcome.Created(
        new AppointmentReceipt("DC-00000-00000", "confirmed", Guid.Empty, Guid.Empty, DateTime.UnixEpoch, DateTime.UnixEpoch,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 30, "Africa/Cairo"));

    [Fact]
    public async Task Deadlocks_retry_the_whole_attempt_and_can_still_succeed()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();

        var outcome = await Run(() => ++attempts < 3 ? throw Postgres(PostgresErrorCodes.DeadlockDetected) : Success, occupied: false, delays);

        Assert.Same(Success, outcome);
        Assert.Equal(3, attempts);
        Assert.Equal(2, delays.Count);
        Assert.True(delays[1] > delays[0], "backoff grows");
    }

    [Fact]
    public async Task Persistent_deadlocks_are_a_409_only_when_a_conflicting_entry_really_exists()
    {
        var attempts = 0;
        var conflict = await Run(() => { attempts++; throw Postgres(PostgresErrorCodes.DeadlockDetected); }, occupied: true);
        Assert.Equal(CreateAppointmentHandler.MaxAttempts, attempts);
        Assert.Equal(BookingFailure.SlotUnavailable, Failure(conflict));

        var transient = await Run(() => throw Postgres(PostgresErrorCodes.DeadlockDetected), occupied: false);
        Assert.Equal(BookingFailure.TemporarilyUnavailable, Failure(transient));
    }

    [Fact]
    public async Task Exclusion_violation_on_the_calendar_constraint_is_a_slot_conflict_without_retry()
    {
        var attempts = 0;

        var outcome = await Run(() => { attempts++; throw Postgres(PostgresErrorCodes.ExclusionViolation, "ex_calendar_entries_doctor_no_overlap"); }, occupied: false);

        Assert.Equal(BookingFailure.SlotUnavailable, Failure(outcome));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Unique_violation_on_the_proof_is_proof_reuse_and_on_the_key_is_answered_like_a_replay()
    {
        Assert.Equal(BookingFailure.VerificationAlreadyUsed,
            Failure(await Run(() => throw Postgres(PostgresErrorCodes.UniqueViolation, "ix_appointments_verification_proof_id"), occupied: false)));

        var replayed = await CreateAppointmentHandler.ExecuteWithRetryAsync(
            () => throw Postgres(PostgresErrorCodes.UniqueViolation, "ix_idempotency_records_key"),
            () => Task.FromResult(false),
            () => Task.FromResult<CreateAppointmentOutcome?>(Success),
            _ => Task.CompletedTask);
        Assert.Same(Success, replayed);
    }

    [Fact]
    public async Task A_reference_collision_retries_with_a_new_attempt()
    {
        var attempts = 0;

        var outcome = await Run(() => ++attempts == 1 ? throw Postgres(PostgresErrorCodes.UniqueViolation, "ix_appointments_reference") : Success, occupied: false);

        Assert.Same(Success, outcome);
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.ExclusionViolation, "ex_doctor_working_hours_no_overlap")] // a different constraint
    [InlineData(PostgresErrorCodes.UniqueViolation, "ix_something_else")]
    [InlineData(PostgresErrorCodes.SerializationFailure, null)]
    [InlineData(PostgresErrorCodes.CheckViolation, "ck_appointments_status")]
    public async Task Other_database_errors_are_not_mapped_to_conflicts(string sqlState, string? constraint)
    {
        var ex = await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => Run(() => throw Postgres(sqlState, constraint), occupied: true));
        Assert.Equal(sqlState, Assert.IsType<PostgresException>(ex.InnerException).SqlState); // propagated unchanged (500), not a 409
    }

    [Fact]
    public async Task Non_database_errors_propagate()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(() => throw new InvalidOperationException("boom"), occupied: true));
    }

    private static Task<CreateAppointmentOutcome> Run(Func<CreateAppointmentOutcome> attempt, bool occupied, List<TimeSpan>? delays = null) =>
        CreateAppointmentHandler.ExecuteWithRetryAsync(
            () => Task.FromResult(attempt()),
            () => Task.FromResult(occupied),
            () => Task.FromResult<CreateAppointmentOutcome?>(null),
            delay =>
            {
                delays?.Add(delay);
                return Task.CompletedTask;
            });

    private static BookingFailure Failure(CreateAppointmentOutcome outcome) => Assert.IsType<CreateAppointmentOutcome.Failed>(outcome).Failure;

    /// <summary>EF wraps PostgreSQL errors; the policy must find them anywhere in the chain.</summary>
    private static Exception Postgres(string sqlState, string? constraint = null) =>
        new Microsoft.EntityFrameworkCore.DbUpdateException("wrapped",
            new PostgresException("test", "ERROR", "ERROR", sqlState, constraintName: constraint));
}
