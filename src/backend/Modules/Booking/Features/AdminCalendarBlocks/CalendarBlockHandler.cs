using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DentalClinic.Modules.Booking.Features.AdminCalendarBlocks;

internal sealed record CreateBlockCommand(
    Guid StaffAccountId, string IdempotencyKey, Guid DoctorId, DateTime StartAtUtc, DateTime EndAtUtc, string Reason, string TimeZoneId)
{
    /// <summary>EDHR-002A: the staff session, revalidated (with the account) inside the transaction.</summary>
    public Guid SessionId { get; init; }

    public string? Route { get; init; }
}

internal sealed record ReleaseBlockCommand(Guid StaffAccountId, Guid BlockId, int ExpectedVersion)
{
    /// <summary>EDHR-002A: the staff session, revalidated (with the account) inside the transaction.</summary>
    public Guid SessionId { get; init; }

    public string? Route { get; init; }
}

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

    /// <summary>EDHR-002A: the session/account no longer grants calendar.blocks.manage.</summary>
    public sealed record Forbidden : BlockOutcome;

    /// <summary>EDHR-002A: the target doctor is outside the caller's block scope; answered as not found.</summary>
    public sealed record OutOfScope(Guid? BlockId) : BlockOutcome;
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
/// <para>EDHR-002A authorization, inside the same transaction and before any replay answer, in this lock order:
/// (create only) the idempotency key lock → the staff account row in SHARE mode (<see cref="IStaffAccessGuard"/>: role,
/// link, disable and revocation changes wait for this commit) → for an own-doctor scope, that doctor's
/// <see cref="ClinicScheduleLock"/> in SHARED mode (deactivation takes it exclusively) → the block rows. The access audit
/// row is written in this transaction too.</para>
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

        var access = await RevalidateAsync(scope.ServiceProvider, command.StaffAccountId, command.SessionId, transaction.GetDbTransaction(), cancellationToken);
        if (access is null)
        {
            return new BlockOutcome.Forbidden();
        }

        if (!await InScopeAsync(scope.ServiceProvider, db, access, command.DoctorId, cancellationToken))
        {
            return new BlockOutcome.OutOfScope(null);
        }

        var existing = await db.CalendarBlocks.AsNoTracking()
            .Where(b => b.CreatedByStaffId == command.StaffAccountId && b.IdempotencyKey == command.IdempotencyKey)
            .Select(b => new { b.Id, b.RequestFingerprint })
            .SingleOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            if (!CryptographicOperations.FixedTimeEquals(existing.RequestFingerprint, fingerprint))
            {
                return new BlockOutcome.Failed(BlockFailure.IdempotencyKeyConflict);
            }

            await AuditAsync(scope.ServiceProvider, command.StaffAccountId, command.SessionId, command.Route, AccessAuditActions.Create,
                existing.Id, "replay", transaction.GetDbTransaction(), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new BlockOutcome.Succeeded(existing.Id, Replayed: true);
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
        await AuditAsync(scope.ServiceProvider, command.StaffAccountId, command.SessionId, command.Route, AccessAuditActions.Create,
            block.Id, null, transaction.GetDbTransaction(), cancellationToken);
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

        var access = await RevalidateAsync(scope.ServiceProvider, command.StaffAccountId, command.SessionId, transaction.GetDbTransaction(), cancellationToken);
        if (access is null)
        {
            return new BlockOutcome.Forbidden();
        }

        // The STORED doctor decides (never request data); it never changes for a block, so it is read before the locks.
        var doctorId = await db.CalendarBlocks.AsNoTracking()
            .Where(b => b.Id == command.BlockId)
            .Select(b => (Guid?)b.DoctorId)
            .SingleOrDefaultAsync(cancellationToken);
        if (doctorId is null)
        {
            return new BlockOutcome.Failed(BlockFailure.BlockNotFound);
        }

        if (!await InScopeAsync(scope.ServiceProvider, db, access, doctorId.Value, cancellationToken))
        {
            return new BlockOutcome.OutOfScope(command.BlockId);
        }

        var block = await db.CalendarBlocks
            .FromSql($"SELECT * FROM booking.calendar_blocks WHERE id = {command.BlockId} FOR UPDATE")
            .SingleAsync(cancellationToken);

        if (block.IsReleased)
        {
            // Retry of this release, or a concurrent twin that lost the row lock: the committed state is already the
            // requested one. Answer it without a second change or history row. Any other version is stale.
            if (command.ExpectedVersion is not (1 or 2))
            {
                return new BlockOutcome.Failed(BlockFailure.VersionMismatch);
            }

            await AuditAsync(scope.ServiceProvider, command.StaffAccountId, command.SessionId, command.Route, AccessAuditActions.Release,
                block.Id, "replay", transaction.GetDbTransaction(), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new BlockOutcome.Succeeded(block.Id, Replayed: true);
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
        await AuditAsync(scope.ServiceProvider, command.StaffAccountId, command.SessionId, command.Route, AccessAuditActions.Release,
            block.Id, null, transaction.GetDbTransaction(), cancellationToken);
        await observer.BeforeCommitAsync("release", attempt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogChanged(logger, block.Id, CalendarBlockHistoryEntry.Released);
        return new BlockOutcome.Succeeded(block.Id, Replayed: false);
    }

    /// <summary>Current access, only when it still grants calendar.blocks.manage.</summary>
    private static async Task<StaffAccessSnapshot?> RevalidateAsync(
        IServiceProvider services, Guid staffAccountId, Guid sessionId, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var access = await services.GetRequiredService<IStaffAccessGuard>().RevalidateAsync(staffAccountId, sessionId, transaction, cancellationToken);
        return access?.Has(StaffPermissions.CalendarBlocksManage) == true ? access : null;
    }

    private static async Task<bool> InScopeAsync(
        IServiceProvider services, BookingDbContext db, StaffAccessSnapshot access, Guid doctorId, CancellationToken cancellationToken)
    {
        if (!access.HasGlobalCalendarBlockScope)
        {
            if (access.OwnCalendarBlockDoctorId != doctorId)
            {
                return false;
            }

            // The doctor must stay active until this commit.
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock_shared(hashtextextended({ClinicScheduleLock.KeyFor(doctorId)}, 0))", cancellationToken);
        }

        var scope = await CalendarBlockScope.ResolveAsync(access, services.GetRequiredService<IClinicDoctorStatusReader>(), cancellationToken);
        return scope.Allows(doctorId);
    }

    private static Task AuditAsync(
        IServiceProvider services, Guid staffAccountId, Guid sessionId, string? route, string action, Guid blockId, string? detail,
        DbTransaction transaction, CancellationToken cancellationToken) =>
        services.GetRequiredService<IAccessAudit>().RecordAsync(
            new AccessAuditEntry(staffAccountId, sessionId, StaffPermissions.CalendarBlocksManage, action, AccessAuditResources.CalendarBlock,
                blockId, AccessAuditOutcomes.Allowed, route, detail),
            transaction, cancellationToken);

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
