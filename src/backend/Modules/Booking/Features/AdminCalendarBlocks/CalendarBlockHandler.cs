using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DentalClinic.Modules.Booking.Features.AdminCalendarBlocks;

internal sealed record CreateBlockCommand(
    Guid StaffAccountId, string IdempotencyKey, Guid DoctorId, DateTime StartAtUtc, DateTime EndAtUtc, string Reason, string TimeZoneId);

internal sealed record ReleaseBlockCommand(Guid StaffAccountId, Guid BlockId, int ExpectedVersion);

internal enum BlockFailure
{
    IdempotencyKeyConflict,
    StartInPast,
    BlockNotFound,
    VersionMismatch,
    NotReleasable,
    SlotUnavailable,
    TemporarilyUnavailable,
}

internal abstract record BlockOutcome
{
    public sealed record Succeeded(Guid BlockId, bool Replayed) : BlockOutcome;

    public sealed record Failed(BlockFailure Failure) : BlockOutcome;
}

/// <summary>Test seam: runs inside the transaction after all writes were flushed, immediately before COMMIT.</summary>
internal interface ICalendarBlockObserver
{
    Task BeforeCommitAsync(string operation, int attempt, CancellationToken cancellationToken);
}

internal sealed class NoOpCalendarBlockObserver : ICalendarBlockObserver
{
    public Task BeforeCommitAsync(string operation, int attempt, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Staff manual calendar blocks (MVP-008, proposed DEC-021). Each attempt is ONE PostgreSQL transaction:
/// <list type="bullet">
/// <item>create: advisory lock on (staff, Idempotency-Key) → replay/conflict check → fresh-clock future check → INSERT
///   calendar entry (kind <c>block</c>) + block metadata + <c>created</c> history. The exclusion constraint
///   <c>ex_calendar_entries_doctor_no_overlap</c> is the only overlap arbiter against appointments (any status that
///   still occupies, including completed), other blocks and concurrent inserts: 23P01 → <c>booking.slot_unavailable</c>.</item>
/// <item>release: block row <c>FOR UPDATE</c>, then its entry <c>FOR UPDATE</c> → version check → deactivate the entry +
///   mark released + <c>released</c> history. Capacity returns only when this commits; a retry or a concurrent twin sees
///   the committed release and is answered without a second history row (unique (block, action)).</item>
/// </list>
/// Deadlocks (40P01) retry the whole transaction, bounded; every other error propagates (nothing partial is committed).
/// </summary>
internal sealed partial class CalendarBlockHandler(
    IServiceScopeFactory scopes, ICalendarBlockObserver observer, TimeProvider clock, ILogger<CalendarBlockHandler> logger)
{
    internal const int MaxAttempts = 3;

    public Task<BlockOutcome> CreateAsync(CreateBlockCommand command, CancellationToken cancellationToken) =>
        RetryAsync(attempt => CreateOnceAsync(command, Fingerprint(command), attempt, cancellationToken), cancellationToken);

    public Task<BlockOutcome> ReleaseAsync(ReleaseBlockCommand command, CancellationToken cancellationToken) =>
        RetryAsync(attempt => ReleaseOnceAsync(command, attempt, cancellationToken), cancellationToken);

    private async Task<BlockOutcome> RetryAsync(Func<int, Task<BlockOutcome>> once, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await once(attempt);
            }
            catch (Exception ex) when (CreateAppointmentHandler.FindPostgres(ex) is { SqlState: PostgresErrorCodes.ExclusionViolation, ConstraintName: "ex_calendar_entries_doctor_no_overlap" })
            {
                return new BlockOutcome.Failed(BlockFailure.SlotUnavailable);
            }
            catch (Exception ex) when (CreateAppointmentHandler.FindPostgres(ex) is { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                LogDeadlock(logger, attempt);
                if (attempt >= MaxAttempts)
                {
                    return new BlockOutcome.Failed(BlockFailure.TemporarilyUnavailable);
                }

                await Task.Delay(CreateAppointmentHandler.Backoff(attempt), cancellationToken);
            }
        }
    }

    private async Task<BlockOutcome> CreateOnceAsync(CreateBlockCommand command, byte[] fingerprint, int attempt, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"block-op:" + command.StaffAccountId.ToString("N") + ":" + command.IdempotencyKey}, 0))",
            cancellationToken);
        var existing = await db.CalendarBlocks.AsNoTracking()
            .Where(b => b.CreatedByStaffId == command.StaffAccountId && b.IdempotencyKey == command.IdempotencyKey)
            .Select(b => new { b.Id, b.RequestFingerprint })
            .SingleOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            return CryptographicOperations.FixedTimeEquals(existing.RequestFingerprint, fingerprint)
                ? new BlockOutcome.Succeeded(existing.Id, Replayed: true)
                : new BlockOutcome.Failed(BlockFailure.IdempotencyKeyConflict);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        if (command.StartAtUtc <= now)
        {
            return new BlockOutcome.Failed(BlockFailure.StartInPast); // no backdated blocks
        }

        var entry = new CalendarEntry(command.DoctorId, CalendarEntryKind.Block, command.StartAtUtc, command.EndAtUtc, now);
        var block = new CalendarBlock(Guid.CreateVersion7(), entry.Id, command.DoctorId, command.Reason, command.TimeZoneId,
            command.StaffAccountId, command.IdempotencyKey, fingerprint, now);
        db.CalendarEntries.Add(entry);
        db.CalendarBlocks.Add(block);
        db.CalendarBlockHistory.Add(new CalendarBlockHistoryEntry(Guid.CreateVersion7(), block.Id, CalendarBlockHistoryEntry.Created, command.StaffAccountId, 1, now));

        await db.SaveChangesAsync(cancellationToken); // 23P01 here (or while waiting on a concurrent overlapping insert)
        await observer.BeforeCommitAsync("create", attempt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogChanged(logger, block.Id, CalendarBlockHistoryEntry.Created);
        return new BlockOutcome.Succeeded(block.Id, Replayed: false);
    }

    private async Task<BlockOutcome> ReleaseOnceAsync(ReleaseBlockCommand command, int attempt, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var block = await db.CalendarBlocks
            .FromSql($"SELECT * FROM booking.calendar_blocks WHERE id = {command.BlockId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (block is null)
        {
            return new BlockOutcome.Failed(BlockFailure.BlockNotFound);
        }

        if (block.IsReleased)
        {
            // Retry of this release, or a concurrent twin that lost the row lock: the committed state is already the
            // requested one. Answer it without writing (no second history row). Any other version is stale.
            return command.ExpectedVersion is 1 or 2
                ? new BlockOutcome.Succeeded(block.Id, Replayed: true)
                : new BlockOutcome.Failed(BlockFailure.VersionMismatch);
        }

        if (block.Version != command.ExpectedVersion)
        {
            return new BlockOutcome.Failed(BlockFailure.VersionMismatch);
        }

        var entry = await db.CalendarEntries
            .FromSql($"SELECT * FROM booking.calendar_entries WHERE id = {block.CalendarEntryId} FOR UPDATE")
            .SingleAsync(cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        if (entry.EndAtUtc <= now)
        {
            return new BlockOutcome.Failed(BlockFailure.NotReleasable); // a past block is read-only history
        }

        entry.Deactivate(now);
        block.Release(command.StaffAccountId, now);
        db.CalendarBlockHistory.Add(new CalendarBlockHistoryEntry(Guid.CreateVersion7(), block.Id, CalendarBlockHistoryEntry.Released, command.StaffAccountId, block.Version, now));

        await db.SaveChangesAsync(cancellationToken);
        await observer.BeforeCommitAsync("release", attempt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogChanged(logger, block.Id, CalendarBlockHistoryEntry.Released);
        return new BlockOutcome.Succeeded(block.Id, Replayed: false);
    }

    /// <summary>Canonical create request (the staff account is part of the key's scope, not of the fingerprint).</summary>
    internal static byte[] Fingerprint(CreateBlockCommand c) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|',
            "v1",
            c.DoctorId.ToString("N"),
            c.StartAtUtc.ToString("O", CultureInfo.InvariantCulture),
            c.EndAtUtc.ToString("O", CultureInfo.InvariantCulture),
            c.Reason)));

    [LoggerMessage(Level = LogLevel.Information, Message = "Calendar block {BlockId} {Action} by staff.")]
    private static partial void LogChanged(ILogger logger, Guid blockId, string action);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Calendar block transaction deadlocked (attempt {Attempt}); retrying the whole transaction.")]
    private static partial void LogDeadlock(ILogger logger, int attempt);
}
