using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Booking;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic;
using DentalClinic.Modules.Clinic.Persistence;
using DentalClinic.Modules.IdentityAccess;
using DentalClinic.Modules.IdentityAccess.Persistence;
using DentalClinic.Modules.Notifications;
using DentalClinic.Modules.Patients;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace DentalClinic.Api.Tests.Database;

[CollectionDefinition(Name)]
public sealed class PostgresDatabaseCollection : ICollectionFixture<PostgresDatabaseFixture>
{
    public const string Name = "PostgreSQL database";
}

/// <summary>
/// Real-PostgreSQL test databases for the Clinic, Booking, Patients and IdentityAccess modules.
/// </summary>
/// <remarks>
/// <para>Requires <c>DENTALCLINIC_TEST_POSTGRES</c>: a connection string whose user may <c>CREATE DATABASE</c>
/// (the docker compose user can). Without it, every test using this fixture is reported as skipped.</para>
/// <para>Isolation: each test run creates its own databases named <c>dc_test_&lt;guid&gt;</c>, applies the real
/// EF migrations of every module, and drops <b>only the databases it created</b> when the run ends. The database
/// named in the connection string itself is only used to issue CREATE/DROP DATABASE and is never modified.</para>
/// </remarks>
public sealed class PostgresDatabaseFixture : IAsyncLifetime
{
    public const string EnvironmentVariable = "DENTALCLINIC_TEST_POSTGRES";
    private const string DatabasePrefix = "dc_test_";

    private readonly string? adminConnectionString = Environment.GetEnvironmentVariable(EnvironmentVariable);
    private readonly List<string> createdDatabases = [];
    private ServiceProvider? services;

    public bool IsAvailable => !string.IsNullOrWhiteSpace(adminConnectionString);

    /// <summary>Connection string of the shared, migrated database used by most tests.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        if (!IsAvailable)
        {
            return;
        }

        ConnectionString = await CreateDatabaseAsync();
        services = BuildServices(ConnectionString);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ClinicDbContext>().Database.MigrateAsync();
        await scope.ServiceProvider.GetRequiredService<BookingDbContext>().Database.MigrateAsync();
        await scope.ServiceProvider.GetRequiredService<PatientsDbContext>().Database.MigrateAsync();
        await scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (services is not null)
        {
            await services.DisposeAsync();
        }

        NpgsqlConnection.ClearAllPools();
        foreach (var name in createdDatabases)
        {
            await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    public void SkipIfUnavailable() =>
        Assert.SkipUnless(IsAvailable, $"{EnvironmentVariable} is not set; real-PostgreSQL tests skipped.");

    /// <summary>Creates an empty, unmigrated database owned by this test run and returns its connection string.</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var name = DatabasePrefix + Guid.NewGuid().ToString("N");
        await ExecuteAdminAsync($"CREATE DATABASE \"{name}\"");
        createdDatabases.Add(name);
        return new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = name }.ConnectionString;
    }

    /// <summary>Removes all module rows from the shared database (schemas and migrations stay).</summary>
    public async Task ResetAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        // EDHR-002B: some identity tables refuse TRUNCATE (append-only / one-way). Only test cleanup disables those
        // triggers, on the throwaway database it created.
        // EDHR-002C adds the directory's append-only tables.
        // EDHR-002C-V adds the append-only confirmation evidence.
        const string guarded = "channel_grants,patient_name_revisions,channel_changes,identity_markers," +
                               "patient_revisions,patient_relationships,patient_merges,patient_merge_members,patient_registration_keys,patient_identity_verifications";
        var disable = string.Concat(guarded.Split(',').Select(t => $"ALTER TABLE patients.{t} DISABLE TRIGGER USER; "));
        var enable = string.Concat(guarded.Split(',').Select(t => $"ALTER TABLE patients.{t} ENABLE TRIGGER USER; "));
        await using var command = new NpgsqlCommand(
            disable +
            "TRUNCATE booking.booking_policy_history, booking.booking_policy, booking.staff_bookings, booking.patient_operations, booking.calendar_block_history, booking.calendar_blocks, booking.admin_operations, booking.appointment_history, booking.appointment_subjects, booking.outbox_messages, booking.idempotency_records, booking.appointments, booking.calendar_entries, " +
            "patients.management_proofs, patients.verification_proofs, patients.otp_challenges, patients.channel_grants, patients.contact_points, patients.review_cases, patients.patient_name_revisions, patients.channel_changes, patients.identity_markers, " +
            "patients.patient_registration_keys, patients.patient_merge_members, patients.patient_merges, patients.patient_relationships, patients.patient_revisions, patients.patient_identity_verifications, patients.patients, " +
            "clinic.configuration_audit, clinic.admin_operations, clinic.doctor_schedule_exceptions, clinic.doctor_working_hours, clinic.doctor_services, clinic.services, clinic.doctors, " +
            "identity_access.security_audit_events, identity_access.access_audit, identity_access.staff_role_assignments, identity_access.staff_doctor_links, identity_access.staff_sessions, identity_access.staff_accounts; " +
            // MVP-012: back to the migration baseline (Africa/Cairo / 15 / 60 / 30, version 1).
            "INSERT INTO booking.booking_policy VALUES (1, 'Africa/Cairo', 15, 60, 30, 1, now(), NULL); " +
            enable,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Production module wiring (AddDentalClinicPostgres + all modules) pointed at the given database, in the given
    /// environment (default Production). <paramref name="configure"/> may replace services (for example a failing sender).
    /// </summary>
    internal static ServiceProvider BuildServices(
        string connectionString,
        IDictionary<string, string?>? settings = null,
        string environment = "Production",
        Action<IServiceCollection>? configure = null)
    {
        var values = new Dictionary<string, string?> { ["ConnectionStrings:DentalClinic"] = connectionString };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var hostEnvironment = new TestHostEnvironment(environment);
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<IConfiguration>(configuration);
        collection.AddDentalClinicPostgres(configuration);
        collection.AddClinicModule(configuration);
        collection.AddBookingModule(configuration);
        collection.AddPatientsModule(configuration);
        collection.AddNotificationsModule(configuration, hostEnvironment);
        collection.AddIdentityAccessModule(configuration);
        configure?.Invoke(collection);
        return collection.BuildServiceProvider(validateScopes: true);
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "DentalClinic.Api.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    /// <summary>A scope with its own module DbContexts on the shared database. Dispose the scope.</summary>
    internal AsyncServiceScope CreateScope() =>
        (services ?? throw new InvalidOperationException("Fixture not initialized.")).CreateAsyncScope();

    private async Task ExecuteAdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
