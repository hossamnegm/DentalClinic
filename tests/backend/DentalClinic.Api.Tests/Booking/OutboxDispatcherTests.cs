using System.Collections.Concurrent;
using System.Net;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Outbox;
using DentalClinic.Modules.Notifications.Contracts;
using DentalClinic.Modules.Notifications.Transports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// Transactional outbox dispatch against real PostgreSQL: delivery, retries with backoff, dead letter, leases,
/// fencing, concurrent dispatchers, and isolation of the committed appointment from notification failures.
/// </summary>
public sealed class OutboxDispatcherTests(PostgresDatabaseFixture database) : BookingFlowTestBase(database)
{
    [Fact]
    public async Task Development_sink_delivers_the_confirmation_through_the_patient_contract_and_marks_it_sent()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        var reference = await BookOneAsync(factory, Phone(300));

        Assert.Equal(1, await DispatchAsync(factory, "worker-a"));

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE status = 'sent' AND attempts = 1 AND processed_at_utc IS NOT NULL AND locked_by IS NULL"));
        var delivered = Assert.Single(factory.Services.GetRequiredService<DevelopmentMessageInbox>().Confirmations);
        Assert.Equal(reference, delivered.Reference);
        Assert.Equal("********" + Phone(300)[^4..], delivered.MaskedPhone);
        Assert.Equal(0, await DispatchAsync(factory, "worker-a")); // nothing left
    }

    [Fact]
    public async Task Failures_back_off_then_dead_letter_and_never_touch_the_booked_appointment()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        var failing = new CountingSender(fail: true);
        var settings = DevSettings(("Booking:Outbox:MaxAttempts", "3"), ("Booking:Outbox:BaseBackoffSeconds", "30"), ("Booking:Outbox:MaxBackoffSeconds", "600"));
        await using var factory = DevFactory(clock, settings, s => s.Replace(ServiceDescriptor.Singleton<IAppointmentNotificationSender>(failing)));
        await BookOneAsync(factory, Phone(301));

        Assert.Equal(1, await DispatchAsync(factory, "worker-a"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE status = 'pending' AND attempts = 1 AND last_error = 'HttpRequestException' AND next_attempt_at_utc >= '" + Now.UtcDateTime.AddSeconds(30).ToString("O") + "'"));
        Assert.Equal(0, await DispatchAsync(factory, "worker-a")); // not due yet

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await DispatchAsync(factory, "worker-a"));
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, await DispatchAsync(factory, "worker-a"));

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE status = 'failed' AND attempts = 3 AND processed_at_utc IS NOT NULL"));
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await DispatchAsync(factory, "worker-a")); // dead letters stay visible, not retried
        Assert.Equal(3, failing.Calls);

        // The committed booking is untouched by notification failures.
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.appointments WHERE status = 'confirmed'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries WHERE is_active"));
    }

    [Fact]
    public async Task An_expired_lease_is_reclaimed_and_the_stale_worker_cannot_overwrite_the_result()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock, DevSettings(("Booking:Outbox:LeaseSeconds", "60")));
        await BookOneAsync(factory, Phone(302));

        // Worker A claimed the message and then crashed (simulated: claimed row with an expired lease).
        await ExecuteAsync("UPDATE booking.outbox_messages SET status = 'processing', locked_by = 'worker-a', locked_until_utc = @t, attempts = 1",
            ("t", Now.UtcDateTime.AddSeconds(-1)));

        Assert.Equal(1, await DispatchAsync(factory, "worker-b"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE status = 'sent' AND attempts = 2"));

        // A late write from worker A is fenced out (its lease is gone).
        Assert.Equal(0, await ScalarAsync("WITH u AS (UPDATE booking.outbox_messages SET status = 'pending' WHERE locked_by = 'worker-a' RETURNING 1) SELECT count(*) FROM u"));
    }

    [Fact]
    public async Task Concurrent_dispatchers_deliver_each_message_exactly_once()
    {
        await ArrangeEmptyDatabaseAsync();
        var counting = new CountingSender(fail: false);
        await using var factory = DevFactory(configure: s => s.Replace(ServiceDescriptor.Singleton<IAppointmentNotificationSender>(counting)));
        var (doctor, service) = await SeedBookableAsync(duration: 15, buffer: 0, start: "09:00", end: "17:00");
        using var client = factory.CreateClient();
        var created = 0;
        for (var i = 0; i < 8; i++)
        {
            var start = new DateTime(2030, 1, 6, 7, 0, 0, DateTimeKind.Utc).AddMinutes(30 * i).ToString("yyyy-MM-ddTHH:mm:ssZ");
            var token = await VerifyPhoneAsync(factory, client, Phone(310 + i));
            created += (await PostAsync(client, "/api/appointments", Booking(doctor, service, start, token), NewKey())).Status == HttpStatusCode.Created ? 1 : 0;
        }

        Assert.Equal(8, created);

        var handled = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
        {
            var total = 0;
            int batch;
            while ((batch = await DispatchAsync(factory, $"worker-{i}", batchSize: 2)) > 0)
            {
                total += batch;
            }

            return total;
        })));

        Assert.Equal(8, handled.Sum());
        Assert.Equal(8, counting.Calls);
        Assert.Equal(8, counting.MessageIds.Distinct().Count());
        Assert.Equal(8, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE status = 'sent' AND attempts = 1"));
    }

    [Fact]
    public async Task Without_a_configured_transport_messages_stay_pending()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await BookOneAsync(factory, Phone(320));
        var settings = DevSettings(("Notifications:DevelopmentTransport:Enabled", "false"));
        await using var services = PostgresDatabaseFixture.BuildServices(Database.ConnectionString, settings, "Production");
        await using var scope = services.CreateAsyncScope();

        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchBatchAsync("prod-worker", Ct));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE status = 'pending' AND attempts = 0"));
    }

    [Fact]
    public async Task Expired_idempotency_records_are_purged_and_the_appointment_stays()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock, DevSettings(("Booking:Appointments:IdempotencyRetentionHours", "24")));
        await BookOneAsync(factory, Phone(330));

        clock.Advance(TimeSpan.FromHours(23));
        Assert.Equal(0, await PurgeAsync(factory));
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await PurgeAsync(factory));
        Assert.Equal(1, await CountAsync("booking.appointments"));
    }

    // ---- helpers ----

    private async Task<string> BookOneAsync(ApiFactory factory, string phone)
    {
        var (doctor, service) = await SeedBookableAsync();
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, phone);
        var response = await PostAsync(client, "/api/appointments", Booking(doctor, service, "2030-01-06T08:00:00Z", token), NewKey());
        Assert.Equal(HttpStatusCode.Created, response.Status);
        return response.Body.RootElement.GetProperty("reference").GetString()!;
    }

    private static async Task<int> DispatchAsync(ApiFactory factory, string workerId, int? batchSize = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
        if (batchSize is { } size)
        {
            scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<OutboxOptions>>().Value.BatchSize = size;
        }

        return await dispatcher.DispatchBatchAsync(workerId, Ct);
    }

    private static async Task<int> PurgeAsync(ApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().PurgeExpiredIdempotencyRecordsAsync(Ct);
    }

    private sealed class CountingSender(bool fail) : IAppointmentNotificationSender
    {
        private int calls;

        public ConcurrentBag<Guid> MessageIds { get; } = [];

        public int Calls => calls;

        public bool IsConfigured => true;

        public Task SendConfirmationAsync(AppointmentConfirmedNotification notification, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            MessageIds.Add(notification.MessageId);
            return fail ? throw new HttpRequestException("provider down: patient +1555 must not be stored") : Task.CompletedTask;
        }
    }
}
