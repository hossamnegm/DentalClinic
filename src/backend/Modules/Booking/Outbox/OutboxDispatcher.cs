using System.Security.Cryptography;
using System.Text.Json;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Notifications.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DentalClinic.Modules.Booking.Outbox;

/// <summary>Configuration section <c>Booking:Outbox</c> (technical settings with safe defaults).</summary>
public sealed class OutboxOptions
{
    public const string SectionName = "Booking:Outbox";

    /// <summary>Run the background dispatcher in this process. Tests disable it and dispatch explicitly.</summary>
    public bool WorkerEnabled { get; set; } = true;

    public int PollIntervalSeconds { get; set; } = 5;

    public int BatchSize { get; set; } = 20;

    /// <summary>After this many failed attempts a message becomes <c>failed</c> (dead letter, visible for operators).</summary>
    public int MaxAttempts { get; set; } = 8;

    public int BaseBackoffSeconds { get; set; } = 30;

    public int MaxBackoffSeconds { get; set; } = 3600;

    /// <summary>A claimed message whose lease expires (crashed worker) is claimed again.</summary>
    public int LeaseSeconds { get; set; } = 60;

    /// <summary>EDHR-002B: how long a message waits (60–86400 s) before another look when its record has no contact.</summary>
    public int NoRecipientDeferSeconds { get; set; } = 900;
}

/// <summary>
/// Dispatches Booking outbox messages to Notifications through <see cref="IAppointmentNotificationSender"/>.
/// <list type="bullet">
/// <item>Claim: one UPDATE … WHERE id IN (SELECT … FOR UPDATE SKIP LOCKED) marks a batch <c>processing</c> with a lease
///   and increments <c>attempts</c>. Concurrent workers never claim the same message; expired leases are reclaimed.</item>
/// <item>Result writes are fenced by <c>locked_by</c>: a worker that lost its lease cannot overwrite the new owner.</item>
/// <item>Success: <c>sent</c>. Failure: <c>pending</c> with exponential backoff and jitter, or <c>failed</c> after
///   <see cref="OutboxOptions.MaxAttempts"/>. Only the exception type is stored (messages may contain PII).</item>
/// <item>Delivery is at-least-once (a crash after sending but before marking re-sends); the message id is the
///   provider idempotency key. The appointment is never touched here: notification failures cannot undo a booking.</item>
/// <item>No transport configured (production today): nothing is claimed; messages stay <c>pending</c>.</item>
/// </list>
/// </summary>
internal sealed partial class OutboxDispatcher(
    BookingDbContext db,
    IAppointmentNotificationSender sender,
    IOptions<OutboxOptions> options,
    TimeProvider clock,
    ILogger<OutboxDispatcher> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Claims and processes one batch. Returns the number of messages handled.</summary>
    public async Task<int> DispatchBatchAsync(string workerId, CancellationToken cancellationToken)
    {
        if (!sender.IsConfigured)
        {
            return 0;
        }

        var settings = options.Value;
        var claimed = await ClaimAsync(workerId, settings, cancellationToken);
        foreach (var message in claimed)
        {
            try
            {
                if (message.Type != OutboxMessage.AppointmentConfirmedType)
                {
                    throw new NotSupportedException($"Unknown outbox message type '{message.Type}'.");
                }

                var notification = JsonSerializer.Deserialize<AppointmentConfirmedNotification>(message.Payload, Json)
                    ?? throw new InvalidOperationException("Empty outbox payload.");
                await sender.SendConfirmationAsync(notification, cancellationToken);
                await CompleteAsync(message.Id, workerId, cancellationToken);
            }
            catch (NotificationRecipientUnavailableException)
            {
                // Never reported as sent, never dead-lettered: back to pending later, with the claim's attempt returned.
                await DeferAsync(message.Id, workerId, TimeSpan.FromSeconds(settings.NoRecipientDeferSeconds), cancellationToken);
                LogDeferred(logger, message.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var dead = message.Attempts >= settings.MaxAttempts;
                await FailAsync(message.Id, workerId, dead, Backoff(message.Attempts, settings), ex.GetType().Name, cancellationToken);
                LogFailed(logger, message.Id, message.Attempts, dead, ex.GetType().Name);
            }
        }

        return claimed.Count;
    }

    /// <summary>Deletes idempotency records past their retention. Returns the number deleted.</summary>
    public async Task<int> PurgeExpiredIdempotencyRecordsAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return await db.IdempotencyRecords.Where(r => r.ExpiresAtUtc <= now).ExecuteDeleteAsync(cancellationToken)
               + await db.AdminOperations.Where(o => o.ExpiresAtUtc <= now).ExecuteDeleteAsync(cancellationToken)
               + await db.PatientOperations.Where(o => o.ExpiresAtUtc <= now).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// Types this dispatcher can deliver today. Staff-change events (MVP-006) are recorded but stay <c>pending</c>,
    /// untouched (no attempts, never dead-lettered), until a Notifications contract and policy support them.
    /// </summary>
    internal static readonly string[] SupportedTypes = [OutboxMessage.AppointmentConfirmedType];

    private async Task<List<ClaimedMessage>> ClaimAsync(string workerId, OutboxOptions settings, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE booking.outbox_messages AS m
                SET status = 'processing', locked_until_utc = @lease, locked_by = @worker, attempts = m.attempts + 1
                WHERE m.id IN (
                    SELECT id FROM booking.outbox_messages
                    WHERE type = ANY(@types)
                      AND ((status = 'pending' AND next_attempt_at_utc <= @now)
                       OR (status = 'processing' AND locked_until_utc < @now))
                    ORDER BY next_attempt_at_utc, occurred_at_utc
                    LIMIT @batch
                    FOR UPDATE SKIP LOCKED)
                RETURNING m.id, m.type, m.payload, m.attempts
                """;
            command.Parameters.AddWithValue("lease", now.AddSeconds(settings.LeaseSeconds));
            command.Parameters.AddWithValue("worker", workerId);
            command.Parameters.AddWithValue("now", now);
            command.Parameters.AddWithValue("batch", settings.BatchSize);
            command.Parameters.AddWithValue("types", SupportedTypes);

            var claimed = new List<ClaimedMessage>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add(new ClaimedMessage(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
            }

            return claimed;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private Task<int> CompleteAsync(Guid id, string workerId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return db.OutboxMessages
            .Where(m => m.Id == id && m.LockedBy == workerId && m.Status == OutboxStatus.Processing)
            .ExecuteUpdateAsync(set => set
                .SetProperty(m => m.Status, OutboxStatus.Sent)
                .SetProperty(m => m.ProcessedAtUtc, now)
                .SetProperty(m => m.LockedUntilUtc, (DateTime?)null)
                .SetProperty(m => m.LockedBy, (string?)null)
                .SetProperty(m => m.LastError, (string?)null), cancellationToken);
    }

    private Task<int> FailAsync(Guid id, string workerId, bool dead, TimeSpan backoff, string error, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return db.OutboxMessages
            .Where(m => m.Id == id && m.LockedBy == workerId && m.Status == OutboxStatus.Processing)
            .ExecuteUpdateAsync(set => set
                .SetProperty(m => m.Status, dead ? OutboxStatus.Failed : OutboxStatus.Pending)
                .SetProperty(m => m.NextAttemptAtUtc, now + backoff)
                .SetProperty(m => m.ProcessedAtUtc, dead ? (DateTime?)now : null)
                .SetProperty(m => m.LockedUntilUtc, (DateTime?)null)
                .SetProperty(m => m.LockedBy, (string?)null)
                .SetProperty(m => m.LastError, error.Length > 500 ? error[..500] : error), cancellationToken);
    }

    private Task<int> DeferAsync(Guid id, string workerId, TimeSpan delay, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return db.OutboxMessages
            .Where(m => m.Id == id && m.LockedBy == workerId && m.Status == OutboxStatus.Processing)
            .ExecuteUpdateAsync(set => set
                .SetProperty(m => m.Status, OutboxStatus.Pending)
                .SetProperty(m => m.Attempts, m => m.Attempts - 1)
                .SetProperty(m => m.NextAttemptAtUtc, now + delay)
                .SetProperty(m => m.LockedUntilUtc, (DateTime?)null)
                .SetProperty(m => m.LockedBy, (string?)null)
                .SetProperty(m => m.LastError, "no_recipient"), cancellationToken);
    }

    /// <summary>base · 2^(attempt-1), capped, plus up to 10% jitter.</summary>
    internal static TimeSpan Backoff(int attempts, OutboxOptions settings)
    {
        var exponent = Math.Clamp(attempts - 1, 0, 20);
        var seconds = Math.Min(settings.MaxBackoffSeconds, settings.BaseBackoffSeconds * Math.Pow(2, exponent));
        return TimeSpan.FromSeconds(seconds + (seconds * RandomNumberGenerator.GetInt32(0, 100) / 1000.0));
    }

    private sealed record ClaimedMessage(Guid Id, string Type, string Payload, int Attempts);

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox message {MessageId} deferred: no current contact.")]
    private static partial void LogDeferred(ILogger logger, Guid messageId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox message {MessageId} failed (attempt {Attempt}, dead letter: {Dead}): {ErrorType}.")]
    private static partial void LogFailed(ILogger logger, Guid messageId, int attempt, bool dead, string errorType);
}

/// <summary>Background loop around <see cref="OutboxDispatcher"/>. Errors are logged and never stop the host.</summary>
/// <remarks>Singleton: it resolves the dispatcher (and through it the possibly scoped transport) per iteration.</remarks>
internal sealed partial class OutboxWorker(IServiceScopeFactory scopes, IOptions<OutboxOptions> options, ILogger<OutboxWorker> logger)
    : BackgroundService
{
    private readonly string workerId = WorkerId();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.WorkerEnabled)
        {
            return;
        }

        await using (var scope = scopes.CreateAsyncScope())
        {
            if (!scope.ServiceProvider.GetRequiredService<IAppointmentNotificationSender>().IsConfigured)
            {
                LogNoTransport(logger);
            }
        }

        var iteration = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
                var handled = await dispatcher.DispatchBatchAsync(workerId, stoppingToken);
                if (++iteration % 120 == 0)
                {
                    await dispatcher.PurgeExpiredIdempotencyRecordsAsync(stoppingToken);
                }

                if (handled > 0)
                {
                    continue; // drain quickly while there is work
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogLoopError(logger, ex.GetType().Name);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollIntervalSeconds)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static string WorkerId()
    {
        var id = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
        return id.Length > 100 ? id[^100..] : id;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "No notification transport is configured: outbox messages stay pending.")]
    private static partial void LogNoTransport(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox worker iteration failed ({ErrorType}); will retry.")]
    private static partial void LogLoopError(ILogger logger, string errorType);
}
