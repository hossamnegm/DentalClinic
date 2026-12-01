using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.EntityFrameworkCore.Storage;

namespace DentalClinic.Modules.Booking.Features.AdminBookingSettings;

/// <summary>The three editable values plus the version the editor last loaded. The time zone is not editable.</summary>
internal sealed record BookingSettingsCommand(
    Guid StaffAccountId, int SlotIncrementMinutes, int MinimumLeadTimeMinutes, int MaximumDaysAhead, int ExpectedVersion)
{
    /// <summary>EDHR-002A: the staff session, revalidated (with the account) inside the transaction.</summary>
    public Guid SessionId { get; init; }
}

internal abstract record BookingSettingsOutcome
{
    /// <param name="Changed">False for an identical save: nothing written, no version bump, no audit entry.</param>
    public sealed record Saved(BookingPolicySettings Settings, bool Changed) : BookingSettingsOutcome;

    public sealed record VersionMismatch : BookingSettingsOutcome;

    /// <summary>Row/table missing or invalid, database unreachable, or the policy lock not obtained in time.</summary>
    public sealed record Unavailable : BookingSettingsOutcome;

    /// <summary>EDHR-002A: the session/account no longer grants booking.configure.</summary>
    public sealed record Forbidden : BookingSettingsOutcome;
}

/// <summary>Test seams inside the policy-update transaction. Production registers <see cref="NoOpBookingSettingsObserver"/>.</summary>
internal interface IBookingSettingsObserver
{
    /// <summary>The exclusive policy lock is held; the row has not been read.</summary>
    Task AfterLockAsync(CancellationToken cancellationToken);

    /// <summary>The new values and the audit entry are written; COMMIT has not run.</summary>
    Task BeforeCommitAsync(CancellationToken cancellationToken);
}

internal sealed class NoOpBookingSettingsObserver : IBookingSettingsObserver
{
    public Task AfterLockAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task BeforeCommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Admin edit of the clinic booking policy (MVP-012, DEC-024). ONE PostgreSQL transaction (READ COMMITTED) that:
/// <list type="number">
/// <item>sets a bounded <c>lock_timeout</c> and revalidates the caller's access (EDHR-002A: account row share-locked
///   until commit, before the business lock);</item>
/// <item>takes the global policy lock EXCLUSIVELY (<see cref="BookingPolicyLock"/>):
///   it waits for in-flight booking / staff booking / reschedule transactions (shared holders) to commit and blocks new
///   ones until this edit commits or rolls back. It takes no appointment, calendar or doctor schedule lock;</item>
/// <item>locks the policy row (<c>FOR UPDATE</c>) and reads it fresh; compares <c>expectedVersion</c> (412 if stale);</item>
/// <item>an identical save changes nothing (no version bump, no audit entry);</item>
/// <item>otherwise updates the three values, version + 1, time and the server-derived staff id, and appends one
///   audit entry, then commits. DB triggers refuse an update without exactly +1 version or without its audit entry.</item>
/// </list>
/// Two admins saving the same version are serialized by the lock: the first commits, the second re-reads the new
/// version and gets 412. A lost response is never retried blindly: the client reloads first (its old expectedVersion
/// would be refused anyway).
/// </summary>
internal sealed partial class BookingSettingsHandler(
    BookingDbContext db, IBookingSettingsObserver observer, IStaffAccessGuard guard, TimeProvider clock, ILogger<BookingSettingsHandler> logger)
{
    /// <summary>A policy edit never waits indefinitely behind booking transactions.</summary>
    internal const int LockTimeoutSeconds = 5;

    public async Task<BookingSettingsOutcome> SaveAsync(BookingSettingsCommand command, CancellationToken cancellationToken)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.ExecuteSqlRawAsync($"SET LOCAL lock_timeout = '{LockTimeoutSeconds}s'", cancellationToken);
            var access = await guard.RevalidateAsync(command.StaffAccountId, command.SessionId, transaction.GetDbTransaction(), cancellationToken);
            if (access?.Has(StaffPermissions.BookingConfigure) != true)
            {
                return new BookingSettingsOutcome.Forbidden();
            }

            await BookingPolicyLock.AcquireExclusiveAsync(db.Database, cancellationToken);
            await observer.AfterLockAsync(cancellationToken);

            var row = await db.BookingPolicy
                .FromSqlRaw("SELECT * FROM booking.booking_policy WHERE id = 1 FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken);
            if (row is null || !BookingPolicyStore.Validate(row).IsConfigured)
            {
                LogInvalidRow(logger);
                return new BookingSettingsOutcome.Unavailable();
            }

            if (row.Version != command.ExpectedVersion)
            {
                return new BookingSettingsOutcome.VersionMismatch();
            }

            if (row.Matches(command.SlotIncrementMinutes, command.MinimumLeadTimeMinutes, command.MaximumDaysAhead))
            {
                return new BookingSettingsOutcome.Saved(row, Changed: false); // rollback: nothing to write
            }

            var audit = row.Change(
                command.SlotIncrementMinutes, command.MinimumLeadTimeMinutes, command.MaximumDaysAhead, command.StaffAccountId,
                clock.GetUtcNow().UtcDateTime);
            db.BookingPolicyHistory.Add(audit);
            await db.SaveChangesAsync(cancellationToken);
            await observer.BeforeCommitAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            LogChanged(logger, audit.FromVersion, audit.ToVersion, command.StaffAccountId);
            return new BookingSettingsOutcome.Saved(row, Changed: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && BookingPolicyStore.IsUnavailable(ex))
        {
            LogUnavailable(logger, ex.GetType().Name, CreateAppointment.CreateAppointmentHandler.FindPostgres(ex)?.SqlState);
            return new BookingSettingsOutcome.Unavailable();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Booking policy changed from version {FromVersion} to {ToVersion} by staff account {StaffAccountId}.")]
    private static partial void LogChanged(ILogger logger, int fromVersion, int toVersion, Guid staffAccountId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The booking policy row is missing or invalid; the policy cannot be edited.")]
    private static partial void LogInvalidRow(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The booking policy is unavailable ({ExceptionType}, SQLSTATE {SqlState}).")]
    private static partial void LogUnavailable(ILogger logger, string exceptionType, string? sqlState);
}
