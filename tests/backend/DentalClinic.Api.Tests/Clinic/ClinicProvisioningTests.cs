using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.Clinic.Features.Admin;
using DentalClinic.Modules.Clinic.Features.Provisioning;
using DentalClinic.Modules.IdentityAccess.Cli;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DentalClinic.Api.Tests.Clinic;

/// <summary>
/// MVP-013 (Issue #28): the owner-run `clinic provision` command against real PostgreSQL. Fresh and populated
/// databases, reruns and concurrent runs, adoption of admin-created rows, refusal instead of guessing or overwriting,
/// all-or-nothing failure and recovery, DEC-020 lock interplay with bookings, and the provisioned catalog end to end
/// (public catalog, availability with buffers and closing time, blocks, parallel bookings, DST).
/// </summary>
public sealed partial class ClinicProvisioningTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private const string Thursday = "2030-01-10";
    private const string Friday = "2030-01-11";
    private const string Saturday = "2030-01-12";

    private static readonly TimeZoneInfo Cairo = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");

    /// <summary>The approved MVP-012 policy (Africa/Cairo / 15 / 60 / 30), written explicitly by the test seam.</summary>
    private static Dictionary<string, string?> ApprovedPolicy(params (string Key, string? Value)[] overrides) =>
        DevSettings([("TestPolicy:SlotIncrementMinutes", "15"), ("TestPolicy:MinimumLeadTimeMinutes", "60"), ("TestPolicy:MaximumDaysAhead", "30"), .. overrides]);

    private async Task<ApiFactory> ArrangeAsync(Action<IServiceCollection>? configure = null, IReadOnlyDictionary<string, string?>? settings = null, TimeProvider? clock = null)
    {
        await ArrangeEmptyDatabaseAsync();
        var factory = DevFactory(clock: clock, settings: settings ?? ApprovedPolicy(), configure: configure);
        Assert.Equal(0, (await ProvisionAsync(factory)).ExitCode);
        return factory;
    }

    private static async Task<(int Exit, string Output)> ClinicAsync(ApiFactory factory, params string[] args)
    {
        using var output = new StringWriter();
        var exit = await ClinicCli.RunAsync(
            ["clinic", "provision", .. args], factory.Services,
            (username, ct) => AdminCli.FindActiveStaffWithPermissionAsync(factory.Services, username, StaffPermissions.ClinicConfigure, ct), output, Ct);
        return (exit, output.ToString());
    }

    private static string FingerprintOf(string output) => Fingerprint().Match(output) is { Success: true } m ? m.Groups[1].Value : string.Empty;

    /// <summary>Dry run, then apply exactly the printed plan as the test admin.</summary>
    private static async Task<(int Exit, string Output)> ProvisionClinicAsync(ApiFactory factory, params string[] adopt)
    {
        var (exit, preview) = await ClinicAsync(factory, adopt);
        Assert.True(exit == 0, preview);
        return await ClinicAsync(factory, ["--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser, .. adopt]);
    }

    private async Task<string> SnapshotAsync()
    {
        await using var connection = await OpenConnectionAsync();
        var parts = new List<string>();
        foreach (var table in new[] { "doctors", "services", "doctor_services", "doctor_working_hours", "doctor_schedule_exceptions", "configuration_audit" })
        {
            parts.AddRange(await QueryStringsAsync(connection, $"SELECT row_to_json(t)::text FROM clinic.{table} t ORDER BY 1"));
        }

        return string.Join('\n', parts);
    }

    /// <summary>Clinic configuration plus Booking appointments and calendar entries (every column, incl. versions and snapshots).</summary>
    private async Task<string> FullSnapshotAsync() => await SnapshotAsync() + "\n" + await BookingRowsAsync();

    private async Task<string> BookingRowsAsync()
    {
        await using var connection = await OpenConnectionAsync();
        return string.Join('\n', (await QueryStringsAsync(connection, "SELECT row_to_json(a)::text FROM booking.appointments a ORDER BY 1"))
            .Concat(await QueryStringsAsync(connection, "SELECT row_to_json(c)::text FROM booking.calendar_entries c ORDER BY 1")));
    }

    private async Task<Guid> DoctorIdAsync() => (Guid)(await ScalarObjectAsync("SELECT id FROM clinic.doctors WHERE provisioning_key = 'doctor.ahmed-hashem'"))!;

    private async Task<Guid> ServiceIdAsync(string key) => (Guid)(await ScalarObjectAsync($"SELECT id FROM clinic.services WHERE provisioning_key = '{key}'"))!;

    private async Task<object?> ScalarObjectAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    // ------------------------------------------------------------------ fresh database

    [Fact]
    public async Task On_a_fresh_database_the_dry_run_writes_nothing_and_the_apply_creates_exactly_the_approved_catalog()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();

        var (dryExit, preview) = await ClinicAsync(factory);

        Assert.True(dryExit == 0, preview);
        Assert.Contains("DRY RUN", preview, StringComparison.Ordinal);
        Assert.Equal(1 + 8 + 8 + 5, preview.Split('\n').Count(l => l.TrimStart().StartsWith("+ ", StringComparison.Ordinal)));
        Assert.Contains("Booking policy (read-only): Africa/Cairo, grid 15 min, notice 60 min, horizon 30 days", preview, StringComparison.Ordinal);
        Assert.Contains("علاج العصب (حشو الجذور): 90 + 10 min -> starts 16:00-20:15 every 15 min (18 a day), last one ends 21:55", preview, StringComparison.Ordinal);
        Assert.Equal(16, FingerprintOf(preview).Length);
        Assert.Equal(0, await CountAsync("clinic.doctors") + await CountAsync("clinic.services") + await CountAsync("clinic.configuration_audit"));

        var (exit, output) = await ClinicAsync(factory, "--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser);

        Assert.True(exit == 0, output);
        Assert.Contains("Applied 22 change(s) in one transaction", output, StringComparison.Ordinal);
        await using var connection = await OpenConnectionAsync();
        Assert.Equal(["د. أحمد هاشم|true|doctor.ahmed-hashem|1"],
            await QueryStringsAsync(connection, "SELECT name || '|' || is_active::text || '|' || provisioning_key || '|' || version FROM clinic.doctors"));
        var expected = ApprovedClinicProfile.Services.Select(s => $"{s.Key}|{s.Name}|{s.DurationMinutes}|{s.BufferMinutes}|NULL|true|1").Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, (await QueryStringsAsync(connection,
                "SELECT provisioning_key || '|' || name || '|' || duration_minutes || '|' || buffer_minutes || '|' || coalesce(price::text, 'NULL') || '|' || is_active::text || '|' || version FROM clinic.services"))
            .Order(StringComparer.Ordinal).ToList());
        Assert.Equal(8, await ScalarAsync("SELECT count(*) FROM clinic.services WHERE price IS NULL AND buffer_minutes = 10"));
        Assert.Equal(8, await ScalarAsync("SELECT count(*) FROM clinic.doctor_services l JOIN clinic.doctors d ON d.id = l.doctor_id WHERE d.provisioning_key = 'doctor.ahmed-hashem'"));
        Assert.Equal(["0|16:00-22:00", "1|16:00-22:00", "2|16:00-22:00", "3|16:00-22:00", "4|16:00-22:00"],
            await QueryStringsAsync(connection, "SELECT weekday || '|' || to_char(start_local_time, 'HH24:MI') || '-' || to_char(end_local_time, 'HH24:MI') FROM clinic.doctor_working_hours ORDER BY weekday"));
        Assert.Equal(0, await CountAsync("clinic.doctor_schedule_exceptions")); // no recurring break or closure
        Assert.Equal(["doctor:created:1", "doctor_service:assigned:8", "service:created:8", "working_hours:created:5"],
            await QueryStringsAsync(connection, "SELECT entity_type || ':' || change || ':' || count(*) FROM clinic.configuration_audit GROUP BY entity_type, change ORDER BY entity_type COLLATE \"C\""));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(DISTINCT a.staff_account_id) FROM clinic.configuration_audit a JOIN identity_access.staff_accounts s ON s.id = a.staff_account_id WHERE s.username = '{AdminUser}'"));
        Assert.Equal(0, await CountAsync("booking.appointments") + await CountAsync("booking.calendar_entries"));
        Assert.Equal("15|60|30|1", (string)(await ScalarObjectAsync( // the policy is read, never written
            "SELECT slot_increment_minutes || '|' || minimum_lead_time_minutes || '|' || maximum_days_ahead || '|' || version FROM booking.booking_policy"))!);
    }

    [Fact]
    public async Task The_public_catalog_shows_the_real_names_without_prices_or_buffers_and_the_admin_catalog_shows_null_prices_and_10_minute_buffers()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);
        var doctorId = await DoctorIdAsync();
        using var client = factory.CreateClient();

        using var doctors = JsonDocument.Parse(await client.GetStringAsync("/api/doctors", Ct));
        var doctor = Assert.Single(doctors.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("د. أحمد هاشم", doctor.GetProperty("name").GetString());

        using var services = JsonDocument.Parse(await client.GetStringAsync("/api/services", Ct));
        var items = services.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(8, items.Count);
        Assert.All(items, item =>
        {
            Assert.Equal(["doctorIds", "durationMinutes", "id", "name"], item.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.Equal([doctorId], item.GetProperty("doctorIds").EnumerateArray().Select(e => e.GetGuid()));
        });
        Assert.Equal(ApprovedClinicProfile.Services.Select(s => $"{s.Name}|{s.DurationMinutes}").Order(StringComparer.Ordinal),
            items.Select(i => $"{i.GetProperty("name").GetString()}|{i.GetProperty("durationMinutes").GetInt32()}").Order(StringComparer.Ordinal));
        var raw = await client.GetStringAsync("/api/services", Ct);
        Assert.DoesNotContain("price", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("buffer", raw, StringComparison.OrdinalIgnoreCase);

        using var admin = await SignedInAsync(factory);
        var adminServices = await admin.GetAsync("/api/admin/services");
        Assert.Equal(HttpStatusCode.OK, adminServices.Status);
        Assert.All(adminServices.Body.RootElement.GetProperty("items").EnumerateArray(), s =>
        {
            Assert.Equal(JsonValueKind.Null, s.GetProperty("price").ValueKind);
            Assert.Equal(10, s.GetProperty("bufferMinutes").GetInt32());
            Assert.True(s.GetProperty("isActive").GetBoolean());
        });
    }

    // ------------------------------------------------------------------ reruns and concurrency

    [Fact]
    public async Task Concurrent_and_repeated_applies_create_no_duplicates_and_no_extra_audit_or_version_changes()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        var (_, preview) = await ClinicAsync(factory);
        var fingerprint = FingerprintOf(preview);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ClinicAsync(factory, "--apply", "--plan", fingerprint, "--actor", AdminUser)));

        Assert.All(results, r => Assert.True(r.Exit == 0, r.Output));
        Assert.Equal(1, results.Count(r => r.Output.Contains("Applied 22 change(s)", StringComparison.Ordinal)));
        Assert.Equal(3, results.Count(r => r.Output.Contains("already matches the approved profile. Nothing was changed.", StringComparison.Ordinal)));
        var snapshot = await SnapshotAsync();

        var (dryExit, again) = await ClinicAsync(factory);
        var (applyExit, reapplied) = await ClinicAsync(factory, "--apply", "--plan", fingerprint, "--actor", AdminUser);

        Assert.Equal(0, dryExit);
        Assert.Contains("Planned changes", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("Planned changes", again, StringComparison.Ordinal);
        Assert.Contains("Nothing to apply", again, StringComparison.Ordinal);
        Assert.Equal(0, applyExit);
        Assert.Contains("Nothing was changed", reapplied, StringComparison.Ordinal);
        Assert.Equal(snapshot, await SnapshotAsync()); // same rows, versions and audit
        Assert.Equal(1, await CountAsync("clinic.doctors"));
        Assert.Equal(8, await CountAsync("clinic.services"));
        Assert.Equal(5, await CountAsync("clinic.doctor_working_hours"));
        Assert.Equal(22, await CountAsync("clinic.configuration_audit"));
    }

    [Fact]
    public async Task The_database_itself_refuses_duplicate_or_malformed_provisioning_keys()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);

        await AssertRejectedAsync(PostgresErrorCodes.UniqueViolation, "ix_doctors_provisioning_key", () => ExecuteAsync(
            "INSERT INTO clinic.doctors (id, name, is_active, provisioning_key) VALUES (gen_random_uuid(), 'Copy', true, 'doctor.ahmed-hashem')"));
        await AssertRejectedAsync(PostgresErrorCodes.UniqueViolation, "ix_services_provisioning_key", () => ExecuteAsync(
            "INSERT INTO clinic.services (id, name, duration_minutes, buffer_minutes, is_active, provisioning_key) VALUES (gen_random_uuid(), 'Copy', 30, 10, true, 'service.consultation')"));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_services_provisioning_key_format", () => ExecuteAsync(
            "INSERT INTO clinic.services (id, name, duration_minutes, buffer_minutes, is_active, provisioning_key) VALUES (gen_random_uuid(), 'Bad', 30, 10, true, 'Service Consultation')"));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_doctors_provisioning_key_format", () => ExecuteAsync(
            "INSERT INTO clinic.doctors (id, name, is_active, provisioning_key) VALUES (gen_random_uuid(), 'Bad', true, 'nodot')"));
    }

    // ------------------------------------------------------------------ populated databases

    [Fact]
    public async Task Admin_created_rows_are_never_guessed_and_explicit_adoption_keeps_their_ids_appointments_and_snapshots()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        var doctor = await InsertDoctorAsync("د. أحمد هاشم");
        var consultation = await InsertServiceAsync("كشف واستشارة أسنان", duration: 30, buffer: 10);
        await LinkAsync(doctor, consultation);
        await InsertWorkingHoursAsync(doctor, 0, "16:00", "22:00");
        using var admin = await SignedInAsync(factory);
        var booked = await admin.SendAsync(HttpMethod.Post, "/api/admin/appointments",
            new { patientName = "Test Patient", phone = Phone(1301), doctorId = doctor, serviceId = consultation, startAtUtc = "2030-01-06T14:00:00Z" },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        Assert.True(booked.Status == HttpStatusCode.Created, booked.Body.RootElement.ToString());
        const string BookingRows = "SELECT (SELECT string_agg(row_to_json(a)::text, '') FROM booking.appointments a) || (SELECT string_agg(row_to_json(c)::text, '') FROM booking.calendar_entries c)";
        var bookingBefore = (string)(await ScalarObjectAsync(BookingRows))!;
        var before = await SnapshotAsync();

        var (refusedExit, refused) = await ClinicAsync(factory);

        Assert.Equal(2, refusedExit);
        Assert.Contains($"A doctor named \"د. أحمد هاشم\" already exists without a provisioning key: {doctor} (active)", refused, StringComparison.Ordinal);
        Assert.Contains($"--adopt-service service.consultation=<id>", refused, StringComparison.Ordinal);
        Assert.DoesNotContain("Plan fingerprint", refused, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync());

        string[] adopt = ["--adopt-doctor", doctor.ToString(), "--adopt-service", $"service.consultation={consultation}"];
        var (previewExit, preview) = await ClinicAsync(factory, adopt);
        Assert.True(previewExit == 0, preview);
        Assert.Contains($"adopt doctor {doctor} as doctor.ahmed-hashem", preview, StringComparison.Ordinal);
        Assert.Contains($"adopt service {consultation} as service.consultation", preview, StringComparison.Ordinal);
        Assert.Contains($"--adopt-doctor {doctor} --adopt-service service.consultation={consultation}", preview, StringComparison.Ordinal);
        Assert.Equal(2 + 7 + 7 + 4, preview.Split('\n').Count(l => l.TrimStart().StartsWith("+ ", StringComparison.Ordinal)));

        var (exit, output) = await ClinicAsync(factory, ["--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser, .. adopt]);

        Assert.True(exit == 0, output);
        Assert.Equal(doctor, await DoctorIdAsync());
        Assert.Equal(consultation, await ServiceIdAsync("service.consultation"));
        Assert.Equal(1, await CountAsync("clinic.doctors"));
        Assert.Equal(8, await CountAsync("clinic.services"));
        Assert.Equal(8, await CountAsync("clinic.doctor_services"));
        Assert.Equal(5, await CountAsync("clinic.doctor_working_hours"));
        Assert.Equal(bookingBefore, (string)(await ScalarObjectAsync(BookingRows))!); // start, status, version, duration/buffer snapshot, occupancy
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM clinic.configuration_audit WHERE change = 'updated'")); // the two adoptions

        var (rerunExit, rerun) = await ClinicAsync(factory); // keys are stored: no adopt options needed any more
        Assert.Equal(0, rerunExit);
        Assert.Contains("Nothing to apply", rerun, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_inactive_unkeyed_doctor_with_the_approved_name_and_history_is_refused_and_reused_only_after_explicit_reactivation_and_adoption()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        var legacy = await InsertDoctorAsync("د. أحمد هاشم");
        var legacyService = await InsertServiceAsync("Legacy Service", duration: 30, buffer: 10);
        await LinkAsync(legacy, legacyService);
        await InsertWorkingHoursAsync(legacy, 0, "16:00", "22:00");
        using var admin = await SignedInAsync(factory);
        var booked = await admin.SendAsync(HttpMethod.Post, "/api/admin/appointments",
            new { patientName = "Test Patient", phone = Phone(1330), doctorId = legacy, serviceId = legacyService, startAtUtc = "2030-01-06T14:00:00Z" },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        Assert.True(booked.Status == HttpStatusCode.Created, booked.Body.RootElement.ToString());
        await ExecuteAsync($"UPDATE clinic.doctors SET is_active = false, version = version + 1 WHERE id = '{legacy}'"); // retired, keeps its history
        var before = await FullSnapshotAsync();

        var (exit, output) = await ClinicAsync(factory);
        var (applyExit, applied) = await ClinicAsync(factory, "--apply", "--plan", "0000000000000000", "--actor", AdminUser);

        Assert.Equal(2, exit);
        Assert.Contains($"A doctor named \"د. أحمد هاشم\" already exists without a provisioning key: {legacy} (inactive). Nothing is created while it exists.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("create doctor", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Plan fingerprint", output, StringComparison.Ordinal);
        Assert.Equal(2, applyExit);
        Assert.Contains("Refused: conflicts were found. Nothing was changed.", applied, StringComparison.Ordinal);
        Assert.Equal(before, await FullSnapshotAsync());

        // Adoption alone never reactivates: it stays refused and nothing is written.
        var (adoptExit, adoptOutput) = await ClinicAsync(factory, "--adopt-doctor", legacy.ToString());
        Assert.Equal(2, adoptExit);
        Assert.Contains($"Doctor {legacy} (doctor.ahmed-hashem) is inactive. Activate it in the admin UI", adoptOutput, StringComparison.Ordinal);
        Assert.Equal(before, await FullSnapshotAsync());

        // Explicit reconciliation: deliberate reactivation in the admin UI, then explicit adoption.
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(HttpMethod.Post, $"/api/admin/doctors/{legacy}/activate", new { expectedVersion = 2 })).Status);
        var bookings = await BookingRowsAsync();
        var (reconciled, reconciledOutput) = await ProvisionClinicAsync(factory, "--adopt-doctor", legacy.ToString());

        Assert.True(reconciled == 0, reconciledOutput);
        Assert.Equal(legacy, await DoctorIdAsync());
        Assert.Equal(1, await CountAsync("clinic.doctors"));
        Assert.Equal(bookings, await BookingRowsAsync()); // id, status, version, duration/buffer snapshot and occupancy unchanged
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM clinic.doctor_services WHERE doctor_id = '{legacy}' AND service_id = '{legacyService}'"));
    }

    [Fact]
    public async Task An_inactive_unkeyed_service_with_the_approved_name_and_ambiguous_same_name_rows_are_refused_until_renamed_or_adopted()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        var retired = await InsertServiceAsync("تبييض الأسنان", duration: 60, buffer: 10, isActive: false);
        var before = await SnapshotAsync();

        var (exit, output) = await ClinicAsync(factory);
        var (applyExit, _) = await ClinicAsync(factory, "--apply", "--plan", "0000000000000000", "--actor", AdminUser);

        Assert.Equal(2, exit);
        Assert.Contains($"A service named \"تبييض الأسنان\" already exists without a provisioning key: {retired} (inactive). Nothing is created while it exists.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("create service service.whitening", output, StringComparison.Ordinal);
        Assert.Equal(2, applyExit);
        Assert.Equal(before, await SnapshotAsync());

        // Two unkeyed rows share the approved name: adopting one is still ambiguous while the other keeps the name.
        var current = await InsertServiceAsync("تبييض الأسنان", duration: 60, buffer: 10);
        before = await SnapshotAsync();
        var (adoptExit, adoptOutput) = await ClinicAsync(factory, "--adopt-service", $"service.whitening={current}");
        Assert.Equal(2, adoptExit);
        Assert.Contains($"Other service rows also carry the approved name \"تبييض الأسنان\" next to {current} (service.whitening): {retired} (inactive).", adoptOutput, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync());

        // Explicit reconciliation: rename the retired row in the admin UI, then adopt the current one.
        using var admin = await SignedInAsync(factory);
        var renamed = await admin.SendAsync(HttpMethod.Put, $"/api/admin/services/{retired}",
            new { name = "تبييض الأسنان (قديم)", durationMinutes = 60, bufferMinutes = 10, price = (decimal?)null, expectedVersion = 1 });
        Assert.True(renamed.Status == HttpStatusCode.OK, renamed.Body.RootElement.ToString());
        var (reconciled, reconciledOutput) = await ProvisionClinicAsync(factory, "--adopt-service", $"service.whitening={current}");

        Assert.True(reconciled == 0, reconciledOutput);
        Assert.Equal(current, await ServiceIdAsync("service.whitening"));
        Assert.Equal(9, await CountAsync("clinic.services"));
        Assert.Equal("تبييض الأسنان (قديم)|false|NULL", (string)(await ScalarObjectAsync( // untouched by provisioning: still inactive and unkeyed
            $"SELECT name || '|' || is_active::text || '|' || coalesce(provisioning_key, 'NULL') FROM clinic.services WHERE id = '{retired}'"))!);
    }

    [Fact]
    public async Task A_keyed_approved_doctor_or_service_next_to_another_same_name_row_is_ambiguous_and_refused_until_the_other_row_is_renamed()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);
        var keyedDoctor = await DoctorIdAsync();
        var keyedService = await ServiceIdAsync("service.follow-up");
        var otherDoctor = await InsertDoctorAsync("د. أحمد هاشم", isActive: false);
        var otherService = await InsertServiceAsync("متابعة بعد العلاج", duration: 15, buffer: 10);
        var before = await SnapshotAsync();

        var (exit, output) = await ClinicAsync(factory);
        var (applyExit, applied) = await ClinicAsync(factory, "--apply", "--plan", "0000000000000000", "--actor", AdminUser);
        var (adoptExit, adoptOutput) = await ClinicAsync(factory, "--adopt-doctor", otherDoctor.ToString());

        Assert.Equal(2, exit);
        Assert.Contains($"Other doctor rows also carry the approved name \"د. أحمد هاشم\" next to {keyedDoctor} (doctor.ahmed-hashem): {otherDoctor} (inactive).", output, StringComparison.Ordinal);
        Assert.Contains($"Other service rows also carry the approved name \"متابعة بعد العلاج\" next to {keyedService} (service.follow-up): {otherService} (active).", output, StringComparison.Ordinal);
        Assert.Equal(2, applyExit);
        Assert.Contains("Refused: conflicts were found. Nothing was changed.", applied, StringComparison.Ordinal);
        Assert.Equal(2, adoptExit);
        Assert.Contains($"--adopt-doctor {otherDoctor}: doctor.ahmed-hashem is already linked to doctor {keyedDoctor}.", adoptOutput, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync());

        // Explicit reconciliation: rename the other rows in the admin UI; provisioning then has nothing to do and writes nothing.
        using var admin = await SignedInAsync(factory);
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(HttpMethod.Put, $"/api/admin/doctors/{otherDoctor}", new { name = "Legacy doctor record", expectedVersion = 1 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(HttpMethod.Put, $"/api/admin/services/{otherService}",
            new { name = "Legacy follow-up record", durationMinutes = 15, bufferMinutes = 10, price = (decimal?)null, expectedVersion = 1 })).Status);
        var renamed = await SnapshotAsync();
        var (dryExit, dry) = await ClinicAsync(factory);
        var (finalExit, final) = await ClinicAsync(factory, "--apply", "--plan", "0000000000000000", "--actor", AdminUser);

        Assert.Equal(0, dryExit);
        Assert.Contains("Nothing to apply", dry, StringComparison.Ordinal);
        Assert.Equal(0, finalExit);
        Assert.Contains("Nothing was changed", final, StringComparison.Ordinal);
        Assert.Equal(renamed, await SnapshotAsync());
        Assert.Equal(keyedDoctor, await DoctorIdAsync());
        Assert.Equal(keyedService, await ServiceIdAsync("service.follow-up"));
    }

    [Fact]
    public async Task Values_that_differ_from_the_approved_profile_are_refused_and_never_overwritten()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);
        var doctor = await DoctorIdAsync();
        await ExecuteAsync("UPDATE clinic.services SET duration_minutes = 20, price = 100, version = version + 1 WHERE provisioning_key = 'service.follow-up'");
        await ExecuteAsync("UPDATE clinic.doctor_working_hours SET end_local_time = '21:00', version = version + 1 WHERE weekday = 2");
        await InsertWorkingHoursAsync(doctor, 5, "10:00", "12:00"); // Friday
        var other = await InsertDoctorAsync("Other Doctor");
        var before = await SnapshotAsync();

        var (exit, output) = await ClinicAsync(factory);
        var (applyExit, applied) = await ClinicAsync(factory, "--apply", "--plan", "0000000000000000", "--actor", AdminUser);

        Assert.Equal(2, exit);
        Assert.Contains("(service.follow-up) differs from the approved catalog: duration 20 min (approved 15); a stored price (approved: none, NULL)", output, StringComparison.Ordinal);
        Assert.Contains("Friday 10:00-12:00", output, StringComparison.Ordinal);
        Assert.Contains("Tuesday 16:00-21:00", output, StringComparison.Ordinal);
        Assert.Contains("+ add working hours Tuesday 16:00-22:00", output, StringComparison.Ordinal); // still listed, but blocked by the conflicts
        Assert.Contains($"other active doctor(s) are not in the approved profile; left unchanged: {other}", output, StringComparison.Ordinal);
        Assert.Equal(2, applyExit);
        Assert.Contains("Refused: conflicts were found. Nothing was changed.", applied, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task An_apply_refuses_a_plan_that_changed_after_the_dry_run()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);
        await ExecuteAsync("DELETE FROM clinic.doctor_working_hours WHERE weekday = 4");
        var (_, preview) = await ClinicAsync(factory);
        await ExecuteAsync("DELETE FROM clinic.doctor_working_hours WHERE weekday = 3"); // someone changes the data meanwhile
        var before = await SnapshotAsync();

        var (exit, output) = await ClinicAsync(factory, "--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser);

        Assert.Equal(2, exit);
        Assert.Contains($"the data changed since the dry run (expected plan {FingerprintOf(preview)}", output, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync());
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit); // a fresh dry run + apply completes it
        Assert.Equal(5, await CountAsync("clinic.doctor_working_hours"));
    }

    [Fact]
    public async Task A_failure_before_commit_leaves_nothing_behind_and_a_rerun_completes_the_same_plan()
    {
        Database.SkipIfUnavailable();
        await using (var failing = await ArrangeAsync(services => services.Replace(ServiceDescriptor.Singleton<IClinicAdminObserver>(new ThrowingObserver()))))
        {
            var (_, preview) = await ClinicAsync(failing);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ClinicAsync(failing, "--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser));
            Assert.Equal(0, await CountAsync("clinic.doctors") + await CountAsync("clinic.services") + await CountAsync("clinic.doctor_services")
                            + await CountAsync("clinic.doctor_working_hours") + await CountAsync("clinic.configuration_audit"));

            await using var healthy = DevFactory(settings: ApprovedPolicy());
            var (exit, output) = await ClinicAsync(healthy, "--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser);
            Assert.True(exit == 0, output);
        }

        Assert.Equal(22, await CountAsync("clinic.configuration_audit"));
    }

    // ------------------------------------------------------------------ DEC-020 lock interplay with Booking

    [Fact]
    public async Task An_apply_waits_for_an_in_flight_booking_of_the_doctor_and_a_booking_started_during_an_uncommitted_apply_sees_its_hours()
    {
        Database.SkipIfUnavailable();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new BlockingObserver(holding, release);
        await using var factory = await ArrangeAsync(services => services.Replace(ServiceDescriptor.Singleton<IClinicAdminObserver>(observer)));
        observer.Enabled = false;
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);
        var doctor = await DoctorIdAsync();
        var consultation = await ServiceIdAsync("service.consultation");

        // 1) An in-flight booking (shared schedule lock held) makes the apply wait.
        await ExecuteAsync("DELETE FROM clinic.doctor_working_hours WHERE weekday = 4");
        var (_, preview) = await ClinicAsync(factory);
        await using (var booking = await OpenConnectionAsync())
        {
            await using var transaction = await booking.BeginTransactionAsync(Ct);
            await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock_shared(hashtextextended(@key, 0))", booking, transaction))
            {
                command.Parameters.AddWithValue("key", ClinicScheduleLock.KeyFor(doctor));
                await command.ExecuteNonQueryAsync(Ct);
            }

            var apply = ClinicAsync(factory, "--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser);
            await WaitForAdvisoryWaiterAsync();
            Assert.False(apply.IsCompleted);
            Assert.Equal(4, await CountAsync("clinic.doctor_working_hours"));
            await transaction.CommitAsync(Ct);
            Assert.Equal(0, (await apply).Exit);
        }

        // 2) A booking for the hours being added waits for the uncommitted apply, then validates against them.
        await ExecuteAsync("DELETE FROM clinic.doctor_working_hours WHERE weekday = 4");
        (_, preview) = await ClinicAsync(factory);
        // Signed in first: an apply holds its actor's account row until commit (EDHR-002A), so that account's sign-in waits.
        using var admin = await SignedInAsync(factory);
        observer.Enabled = true;
        var pending = ClinicAsync(factory, "--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser);
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var thursdayFour = ToUtc(Thursday, "16:00");
        var bookingTask = SendRawAsync(factory, admin, "/api/admin/appointments",
            new { patientName = "Test Patient", phone = Phone(1302), doctorId = doctor, serviceId = consultation, startAtUtc = thursdayFour }, NewKey());
        await WaitForAdvisoryWaiterAsync();
        Assert.False(bookingTask.IsCompleted);
        release.SetResult();
        Assert.Equal(0, (await pending).Exit);
        var booked = await bookingTask;
        Assert.True(booked.Status == HttpStatusCode.Created, booked.Body.RootElement.ToString());
    }

    // ------------------------------------------------------------------ the provisioned catalog end to end

    [Fact]
    public async Task Availability_for_every_service_follows_the_approved_hours_grid_buffer_and_closing_time_and_is_empty_on_friday_and_saturday()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);
        var doctor = await DoctorIdAsync();
        using var client = factory.CreateClient();

        foreach (var spec in ApprovedClinicProfile.Services)
        {
            var service = await ServiceIdAsync(spec.Key);
            var occupied = spec.DurationMinutes + spec.BufferMinutes;
            foreach (var day in new[] { Sunday, "2030-01-07", "2030-01-08", "2030-01-09", Thursday })
            {
                var expected = Enumerable.Range(0, 24 * 4).Select(i => new TimeOnly(16, 0).AddMinutes(15 * i))
                    .TakeWhile(start => start.AddMinutes(occupied) <= new TimeOnly(22, 0) && start >= new TimeOnly(16, 0))
                    .Select(start => ToUtc(day, start.ToString("HH:mm", CultureInfo.InvariantCulture))).ToList();
                Assert.Equal(expected, await SlotsAsync(client, doctor, service, day));
                Assert.True(Utc(expected[^1]).AddMinutes(occupied) <= Utc(ToUtc(day, "22:00")), $"{spec.Key}: the last slot's buffer must end by 22:00");
            }

            Assert.Empty(await SlotsAsync(client, doctor, service, Friday));
            Assert.Empty(await SlotsAsync(client, doctor, service, Saturday));
        }

        // Exact boundaries for the longest service: 90 + 10 min, last start 20:15 (ends 21:55); 20:30 would end 22:10.
        var rootCanal = await SlotsAsync(client, doctor, await ServiceIdAsync("service.root-canal"), Sunday);
        Assert.Equal(["2030-01-06T14:00:00Z", "2030-01-06T18:15:00Z"], new[] { rootCanal[0], rootCanal[^1] });
        Assert.Equal(18, rootCanal.Count);
    }

    [Fact]
    public async Task Cairo_summer_time_moves_the_utc_slots_and_keeps_the_local_hours()
    {
        Database.SkipIfUnavailable();
        var summer = new DateTimeOffset(2030, 7, 6, 10, 0, 0, TimeSpan.Zero); // Saturday
        await using var factory = await ArrangeAsync(clock: new ManualTimeProvider(summer));
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);
        var doctor = await DoctorIdAsync();
        var followUp = await ServiceIdAsync("service.follow-up");
        using var client = factory.CreateClient();

        var july = await SlotsAsync(client, doctor, followUp, "2030-07-07");

        var offset = Cairo.GetUtcOffset(new DateTime(2030, 7, 7, 13, 0, 0, DateTimeKind.Utc));
        Assert.Equal(TimeSpan.FromHours(3), offset); // Egyptian summer time (UTC+3) in the runtime's time-zone data
        Assert.Equal(ToUtc("2030-07-07", "16:00"), july[0]); // 13:00Z
        Assert.Equal("2030-07-07T13:00:00Z", july[0]);
        Assert.Equal(ToUtc("2030-07-07", "21:30"), july[^1]); // 15 + 10 min ends 21:55 local; 21:45 would end 22:10
        Assert.Equal("2030-07-07T18:30:00Z", july[^1]);
        Assert.Equal(23, july.Count);
    }

    [Fact]
    public async Task A_manual_block_hides_the_overlapping_slots_until_it_is_released()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);
        var doctor = await DoctorIdAsync();
        var consultation = await ServiceIdAsync("service.consultation");
        using var client = factory.CreateClient();
        using var admin = await SignedInAsync(factory);
        var all = await SlotsAsync(client, doctor, consultation, Sunday);

        var block = await admin.SendAsync(HttpMethod.Post, "/api/admin/calendar/blocks",
            new { doctorId = doctor, start = $"{Sunday}T18:00", end = $"{Sunday}T19:00", reason = "استراحة" }, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        Assert.True(block.Status == HttpStatusCode.Created, block.Body.RootElement.ToString());
        var blocked = await SlotsAsync(client, doctor, consultation, Sunday);

        var (blockStart, blockEnd) = (Utc(ToUtc(Sunday, "18:00")), Utc(ToUtc(Sunday, "19:00")));
        Assert.All(blocked, s => Assert.False(Utc(s) < blockEnd && blockStart < Utc(s).AddMinutes(40), $"{s} overlaps the block"));
        Assert.Contains(ToUtc(Sunday, "17:15"), blocked); // ends 17:55
        Assert.DoesNotContain(ToUtc(Sunday, "17:30"), blocked); // would end 18:10
        Assert.Contains(ToUtc(Sunday, "19:00"), blocked);
        Assert.Equal(all.Count - 6, blocked.Count);

        var released = await admin.SendAsync(HttpMethod.Post, $"/api/admin/calendar/blocks/{block.Body.RootElement.GetProperty("id").GetGuid()}/release", new { expectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, released.Status);
        Assert.Equal(all, await SlotsAsync(client, doctor, consultation, Sunday));
    }

    [Fact]
    public async Task Staff_booking_works_without_otp_and_parallel_overlapping_bookings_commit_exactly_one()
    {
        Database.SkipIfUnavailable();
        var noOtp = ApprovedPolicy(("Patients:Otp:CodeLifetimeMinutes", ""), ("Notifications:DevelopmentTransport:Enabled", "false"));
        await using var factory = await ArrangeAsync(settings: noOtp);
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);
        var doctor = await DoctorIdAsync();
        var rootCanal = await ServiceIdAsync("service.root-canal");
        using var client = factory.CreateClient();
        using (var capabilities = JsonDocument.Parse(await client.GetStringAsync("/api/booking/capabilities", Ct)))
        {
            Assert.False(capabilities.RootElement.GetProperty("onlineBooking").GetBoolean()); // public booking stays behind OTP + transport
        }

        using var admin = await SignedInAsync(factory);
        var starts = new[] { "16:00", "16:15", "16:30", "17:30" }; // 100-min occupancies: the first three overlap pairwise, 17:30 overlaps 16:00 too
        var results = await Task.WhenAll(starts.Select((start, i) => SendRawAsync(factory, admin, "/api/admin/appointments",
            new { patientName = "Test Patient", phone = Phone(1310 + i), doctorId = doctor, serviceId = rootCanal, startAtUtc = ToUtc(Sunday, start) }, NewKey())));

        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.Created));
        Assert.All(results.Where(r => r.Status != HttpStatusCode.Created), r => Assert.Equal("booking.slot_unavailable", r.Code));
        Assert.Equal(1, await CountAsync("booking.appointments"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.appointments WHERE duration_minutes = 90 AND buffer_minutes = 10"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries a JOIN booking.calendar_entries b ON a.id < b.id AND a.doctor_id = b.doctor_id AND a.is_active AND b.is_active AND a.start_at_utc < b.end_at_utc AND b.start_at_utc < a.end_at_utc"));
    }

    [Fact]
    public async Task Public_booking_with_a_verified_phone_books_a_real_service_and_the_slot_disappears()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        Assert.Equal(0, (await ProvisionClinicAsync(factory)).Exit);
        var doctor = await DoctorIdAsync();
        var whitening = await ServiceIdAsync("service.whitening");
        using var client = factory.CreateClient();
        using (var capabilities = JsonDocument.Parse(await client.GetStringAsync("/api/booking/capabilities", Ct)))
        {
            Assert.True(capabilities.RootElement.GetProperty("onlineBooking").GetBoolean()); // OTP + development transport + policy + data
        }

        var token = await VerifyPhoneAsync(factory, client, Phone(1320));
        var slots = await SlotsAsync(client, doctor, whitening, Sunday);
        Assert.Equal(ToUtc(Sunday, "20:45"), slots[^1]); // 60 + 10 min: 20:45 ends 21:55; 21:00 would end 22:10
        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, whitening, ToUtc(Sunday, "21:00"), token), NewKey()),
            HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable"); // the buffer may not spill past closing
        var (status, body) = await PostAsync(client, "/api/appointments", Booking(doctor, whitening, ToUtc(Sunday, "20:45"), token), NewKey());

        Assert.True(status == HttpStatusCode.Created, body.RootElement.ToString());
        Assert.DoesNotContain(ToUtc(Sunday, "20:45"), await SlotsAsync(client, doctor, whitening, Sunday));
    }

    // ------------------------------------------------------------------ command surface and safety

    [Theory]
    [InlineData]
    [InlineData("--apply")]
    [InlineData("--apply", "--plan", "0123456789abcdef")]
    [InlineData("--apply", "--actor", "owner.test")]
    [InlineData("--plan", "0123456789abcdef")]
    [InlineData("--actor", "owner.test")]
    [InlineData("--apply", "--plan", "xyz", "--actor", "owner.test")]
    [InlineData("--adopt-service", "service.unknown=0190a0b2-0000-7000-8000-000000000001")]
    [InlineData("--adopt-doctor", "not-a-guid")]
    [InlineData("--force")]
    public async Task Invalid_usage_prints_help_and_changes_nothing(params string[] args)
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        using var output = new StringWriter();

        var exit = args.Length == 0
            ? await ClinicCli.RunAsync(["clinic"], factory.Services, (_, _) => Task.FromResult<Guid?>(null), output, Ct)
            : (await ClinicAsync(factory, args)).Exit;

        Assert.Equal(1, exit);
        Assert.Equal(0, await CountAsync("clinic.doctors") + await CountAsync("clinic.configuration_audit"));
    }

    [Fact]
    public async Task Apply_requires_an_existing_active_admin_and_no_http_endpoint_can_provision()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        var (_, preview) = await ClinicAsync(factory);

        var unknown = await ClinicAsync(factory, "--apply", "--plan", FingerprintOf(preview), "--actor", "nobody.here");
        Assert.Equal(0, (await RunCliAsync(factory, new QueuedSecrets(), "disable", "--username", AdminUser)).ExitCode);
        var disabled = await ClinicAsync(factory, "--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser);

        Assert.Equal(2, unknown.Exit);
        Assert.Contains("No active account with clinic.configure named 'nobody.here'. Nothing was changed.", unknown.Output, StringComparison.Ordinal);
        Assert.Equal(2, disabled.Exit);
        Assert.Equal(0, await CountAsync("clinic.doctors") + await CountAsync("clinic.configuration_audit"));
        Assert.DoesNotContain("Password", preview, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Host=", preview, StringComparison.OrdinalIgnoreCase);

        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Select(e => e.RoutePattern.RawText ?? string.Empty).ToList();
        Assert.NotEmpty(routes);
        Assert.DoesNotContain(routes, r => r.Contains("provision", StringComparison.OrdinalIgnoreCase) || r.Contains("seed", StringComparison.OrdinalIgnoreCase));
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/clinic/provision", null, Ct)).StatusCode);
    }

    [Fact]
    public async Task Without_the_booking_policy_row_the_command_refuses_and_tells_the_operator_to_migrate_first()
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync(settings: ApprovedPolicy(("TestPolicy:TimeZoneId", ""))); // row removed

        var (exit, output) = await ClinicAsync(factory);

        Assert.Equal(2, exit);
        Assert.Contains("The booking policy (booking.booking_policy) is missing or invalid", output, StringComparison.Ordinal);
        Assert.Contains("Booking policy (read-only): NOT CONFIGURED.", output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_code_manifest_matches_the_canonical_clinic_profile_document()
    {
        var path = FindRepositoryFile("docs", "CLINIC_PROFILE.md");
        var document = File.ReadAllText(path);
        var rows = ServiceRow().Matches(document).Select(m => $"{m.Groups[1].Value}|{m.Groups[2].Value.Trim()}|{m.Groups[3].Value}|{m.Groups[4].Value}|{m.Groups[5].Value}|{m.Groups[6].Value}").ToList();

        Assert.Equal(ApprovedClinicProfile.Services.Select(s => $"{s.Number}|{s.Name}|{s.DurationMinutes}|{s.BufferMinutes}|NULL|{s.Key}"), rows);
        Assert.Contains($"`{ApprovedClinicProfile.Doctor.Key}`", document, StringComparison.Ordinal);
        Assert.Contains(ApprovedClinicProfile.Doctor.Name, document, StringComparison.Ordinal);
        Assert.Contains("Sunday to Thursday, 16:00–22:00", document, StringComparison.Ordinal);
        Assert.Contains($"{ApprovedClinicProfile.TimeZoneId} / {ApprovedClinicProfile.SlotIncrementMinutes} / {ApprovedClinicProfile.MinimumLeadTimeMinutes} / {ApprovedClinicProfile.MaximumDaysAhead}", document, StringComparison.Ordinal);

        // The documented slot-fit table agrees with the grid arithmetic the booking engine applies (window start + k * grid).
        var fit = FitRow().Matches(document).ToList();
        Assert.Equal(ApprovedClinicProfile.Services.Count, fit.Sum(m => m.Groups[1].Value.Split(", ").Length));
        foreach (var row in fit)
        {
            var occupied = int.Parse(row.Groups[2].Value, CultureInfo.InvariantCulture);
            var starts = ((360 - occupied) / ApprovedClinicProfile.SlotIncrementMinutes) + 1;
            var last = new TimeOnly(16, 0).AddMinutes((starts - 1) * ApprovedClinicProfile.SlotIncrementMinutes);
            Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"{last:HH:mm}|{last.AddMinutes(occupied):HH:mm}|{starts}"), $"{row.Groups[3].Value}|{row.Groups[4].Value}|{row.Groups[5].Value}");
            Assert.All(row.Groups[1].Value.Split(", ").Select(int.Parse), n =>
                Assert.Equal(occupied, ApprovedClinicProfile.Services[n - 1].DurationMinutes + ApprovedClinicProfile.Services[n - 1].BufferMinutes));
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string ToUtc(string date, string localTime)
    {
        var local = DateTime.ParseExact($"{date} {localTime}", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return TimeZoneInfo.ConvertTimeToUtc(local, Cairo).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    private static async Task<List<string>> SlotsAsync(HttpClient client, Guid doctor, Guid service, string date)
    {
        using var response = await client.GetAsync($"/api/availability?doctorId={doctor}&serviceId={service}&date={date}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return [.. body.RootElement.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startAtUtc").GetString()!)];
    }

    /// <summary>A POST in the admin's session on a fresh client (no shared mutable state, safe to run concurrently).</summary>
    private static async Task<AdminResponse> SendRawAsync(ApiFactory factory, AdminBrowser admin, string path, object body, string key)
    {
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            HandleCookies = false, AllowAutoRedirect = false, BaseAddress = ApiFactory.BaseAddress,
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Cookie", string.Join("; ", admin.Cookies.Select(c => $"{c.Key}={c.Value}")));
        request.Headers.Add("X-CSRF-TOKEN", admin.CsrfToken);
        request.Headers.Add("Origin", AdminBrowser.Origin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        request.Headers.Add("Idempotency-Key", key);
        var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return new AdminResponse(response.StatusCode, JsonDocument.Parse(string.IsNullOrEmpty(text) ? "{}" : text), response);
    }

    private async Task WaitForAdvisoryWaiterAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND wait_event = 'advisory'") > 0)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail("Nothing ever waited on an advisory lock.");
    }

    /// <summary>Walks up from the test binaries, then from this source file (builds with an out-of-tree artifacts path).</summary>
    private static string FindRepositoryFile(string first, string second, [System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(source) ?? string.Empty })
        {
            for (var dir = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, first, second);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException($"{first}/{second}");
    }

    private sealed class ThrowingObserver : IClinicAdminObserver
    {
        public Task BeforeCommitAsync(string operation, CancellationToken cancellationToken) =>
            operation == ClinicProvisioner.Operation ? throw new InvalidOperationException("Simulated failure before commit.") : Task.CompletedTask;
    }

    private sealed class BlockingObserver(TaskCompletionSource holding, TaskCompletionSource release) : IClinicAdminObserver
    {
        public bool Enabled { get; set; } = true;

        public async Task BeforeCommitAsync(string operation, CancellationToken cancellationToken)
        {
            if (Enabled && operation == ClinicProvisioner.Operation)
            {
                holding.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
        }
    }

    /// <summary>A slot-fit row of docs/CLINIC_PROFILE.md: | 1, 7 | 40 min | 21:15 | 21:55 | 22 |.</summary>
    [GeneratedRegex(@"^\| ([\d, ]+) \| (\d+) min \| (\d\d:\d\d) \| (\d\d:\d\d) \| (\d+) \|\s*$", RegexOptions.Multiline)]
    private static partial Regex FitRow();

    [GeneratedRegex("Plan fingerprint: ([0-9a-f]{16})")]
    private static partial Regex Fingerprint();

    /// <summary>A catalog row of docs/CLINIC_PROFILE.md: | # | name | duration | buffer | price | `key` |.</summary>
    [GeneratedRegex(@"^\| (\d) \| ([^|]+) \| (\d+) \| (\d+) \| (NULL) \| `([a-z0-9.-]+)` \|\s*$", RegexOptions.Multiline)]
    private static partial Regex ServiceRow();
}
