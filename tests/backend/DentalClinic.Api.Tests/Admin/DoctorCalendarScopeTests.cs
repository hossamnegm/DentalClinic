using System.Net;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.AdminCalendarBlocks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// AC-AUTH-02 / OD-AUTH-07 (Issue #39): a doctor manages manual blocks only for the own actively linked, active doctor;
/// clinic_admin manages all; authorization is revalidated in the mutation transaction. Two synthetic doctors.
/// </summary>
public sealed class DoctorCalendarScopeTests(PostgresDatabaseFixture database) : StaffTestBase(database)
{
    private async Task<(Guid A, Guid B)> TwoDoctorsAsync()
    {
        await ArrangeEmptyDatabaseAsync();
        return (await InsertDoctorAsync("Synthetic Doctor A"), await InsertDoctorAsync("Synthetic Doctor B"));
    }

    private static Guid IdOf(AdminResponse response) => response.Body.RootElement.GetProperty("id").GetGuid();

    private async Task<long> ActiveBlocksAsync() => await ScalarAsync("SELECT count(*) FROM booking.calendar_blocks WHERE released_at_utc IS NULL");

    [Fact]
    public async Task A_doctor_manages_only_the_own_doctor_and_clinic_admin_manages_all()
    {
        var (a, b) = await TwoDoctorsAsync();
        await using var factory = DevFactory();
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);
        using var doctor = await StaffAsync(factory, "doctor.a", ["doctor"], a);
        using var doctorAdmin = await StaffAsync(factory, "doctor.admin", ["doctor", "clinic_admin"], b);

        var own = await CreateBlockAsync(doctor, a);
        AssertCode(own, HttpStatusCode.Created);
        Assert.True(own.Body.RootElement.GetProperty("canRelease").GetBoolean());
        var other = await CreateBlockAsync(admin, b);
        AssertCode(other, HttpStatusCode.Created);

        // Another doctor's schedule and a forged / unknown id are answered like an unknown doctor / block.
        var foreign = await CreateBlockAsync(doctor, b, "2030-01-06T11:00", "2030-01-06T11:30");
        var unknown = await CreateBlockAsync(doctor, Guid.NewGuid(), "2030-01-06T11:00", "2030-01-06T11:30");
        AssertCode(foreign, HttpStatusCode.NotFound);
        AssertCode(unknown, HttpStatusCode.NotFound);
        Assert.Equal(unknown.Code, foreign.Code);
        var foreignRelease = await ReleaseBlockAsync(doctor, IdOf(other));
        var unknownRelease = await ReleaseBlockAsync(doctor, Guid.NewGuid());
        AssertCode(foreignRelease, HttpStatusCode.NotFound, "booking.block_not_found");
        AssertCode(unknownRelease, HttpStatusCode.NotFound, "booking.block_not_found");
        // A doctor id smuggled into the release body changes nothing: the stored doctor decides.
        AssertCode(await WriteAsync(doctor, $"{Blocks}/{IdOf(other)}/release", new { expectedVersion = 1, doctorId = a }),
            HttpStatusCode.NotFound, "booking.block_not_found");
        Assert.Equal(2, await ActiveBlocksAsync());
        Assert.Equal(4, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE outcome = 'denied' AND resource_type = 'calendar_block'"));

        // Reading needs appointments.read only; canRelease follows the caller's scope.
        var list = await doctor.GetAsync($"{Blocks}?from={Sunday}&to={Sunday}");
        AssertCode(list, HttpStatusCode.OK);
        Assert.Equal(
            [(a, true), (b, false)],
            list.Body.RootElement.GetProperty("items").EnumerateArray()
                .Select(i => (i.GetProperty("doctor").GetProperty("id").GetGuid(), i.GetProperty("canRelease").GetBoolean()))
                .OrderByDescending(i => i.Item1 == a));

        AssertCode(await ReleaseBlockAsync(doctor, IdOf(own)), HttpStatusCode.OK);
        // doctor + clinic_admin keeps the global scope even though the link points elsewhere.
        var global = await CreateBlockAsync(doctorAdmin, a, "2030-01-06T11:00", "2030-01-06T11:30");
        AssertCode(global, HttpStatusCode.Created);
        AssertCode(await ReleaseBlockAsync(doctorAdmin, IdOf(global)), HttpStatusCode.OK);
        AssertCode(await ReleaseBlockAsync(admin, IdOf(other)), HttpStatusCode.OK);
        Assert.Equal(0, await ActiveBlocksAsync());
    }

    [Fact]
    public async Task Receptionist_owner_and_unlinked_or_inactive_doctors_cannot_create_or_release()
    {
        var (a, _) = await TwoDoctorsAsync();
        await using var factory = DevFactory();
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);
        using var reception = await StaffAsync(factory, "reception.only", ["receptionist"]);
        using var owner = await StaffAsync(factory, "owner.only", ["owner"]);
        using var unlinked = await StaffAsync(factory, "doctor.unlinked", ["doctor"]);
        using var linkedNonDoctor = await StaffAsync(factory, "reception.linked", ["receptionist"], a);
        var block = IdOf(await CreateBlockAsync(admin, a));

        foreach (var staff in new[] { reception, owner, linkedNonDoctor })
        {
            AssertCode(await CreateBlockAsync(staff, a, "2030-01-06T11:00", "2030-01-06T11:30"), HttpStatusCode.Forbidden, "auth.forbidden");
            AssertCode(await ReleaseBlockAsync(staff, block), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        AssertCode(await CreateBlockAsync(unlinked, a, "2030-01-06T11:00", "2030-01-06T11:30"), HttpStatusCode.NotFound);
        AssertCode(await ReleaseBlockAsync(unlinked, block), HttpStatusCode.NotFound, "booking.block_not_found");

        await ApplyAsync(factory, "reception.linked", "unlink-doctor");
        using var doctor = await StaffAsync(factory, "doctor.a", ["doctor"], a);
        await ExecuteAsync("UPDATE clinic.doctors SET is_active = false WHERE id = @id", ("id", a));
        var me = await doctor.GetAsync("/api/admin/auth/me");
        Assert.Equal("none", me.Body.RootElement.GetProperty("calendarBlockScope").GetString());
        AssertCode(await CreateBlockAsync(doctor, a, "2030-01-06T11:00", "2030-01-06T11:30"), HttpStatusCode.NotFound);
        AssertCode(await ReleaseBlockAsync(doctor, block), HttpStatusCode.NotFound, "booking.block_not_found");
        Assert.Equal(1, await ActiveBlocksAsync());
    }

    [Fact]
    public async Task An_exact_replay_is_still_authorized()
    {
        var (a, _) = await TwoDoctorsAsync();
        await using var factory = DevFactory();
        using var doctor = await StaffAsync(factory, "doctor.a", ["doctor"], a);
        var key = NewKey();
        var created = await CreateBlockAsync(doctor, a, key: key);
        AssertCode(created, HttpStatusCode.Created);
        var replay = await CreateBlockAsync(doctor, a, key: key);
        Assert.Equal(IdOf(created), IdOf(replay));

        await ApplyAsync(factory, "doctor.a", "unlink-doctor");

        // The old session ended: now anonymous, so its antiforgery token no longer matches.
        AssertCode(await CreateBlockAsync(doctor, a, key: key), HttpStatusCode.Forbidden, "auth.csrf_token_invalid");
        AssertCode(await doctor.GetAsync("/api/admin/auth/me"), HttpStatusCode.Unauthorized);
        using var again = await SignedInAsync(factory, "doctor.a");
        AssertCode(await CreateBlockAsync(again, a, key: key), HttpStatusCode.NotFound);
        AssertCode(await ReleaseBlockAsync(again, IdOf(created)), HttpStatusCode.NotFound, "booking.block_not_found");
        Assert.Equal(1, await ActiveBlocksAsync());
    }

    /// <summary>
    /// The request is held before its in-transaction revalidation (on its idempotency lock) while access changes and
    /// commits: nothing may be written with the stale privilege that passed the request's first checks.
    /// </summary>
    [Theory]
    [InlineData("revoke-role", HttpStatusCode.Forbidden)]
    [InlineData("unlink", HttpStatusCode.Forbidden)]
    [InlineData("deactivate", HttpStatusCode.NotFound)]
    public async Task Access_removed_while_a_create_is_in_flight_stops_the_commit(string change, HttpStatusCode expected)
    {
        var (a, _) = await TwoDoctorsAsync();
        await using var factory = DevFactory();
        using var doctor = await StaffAsync(factory, "doctor.a", ["doctor", "receptionist"], a);
        var staffId = (await RowsAsync("SELECT id::text FROM identity_access.staff_accounts")).Single();
        var key = NewKey();

        await using var blocker = await OpenConnectionAsync();
        await using var held = await blocker.BeginTransactionAsync(Ct);
        await ExecuteAsync(blocker, "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", ("key", $"block-op:{Guid.Parse(staffId):N}:{key}"));
        var request = CreateBlockAsync(doctor, a, key: key);
        await WaitForLockWaitAsync();

        switch (change)
        {
            case "revoke-role":
                await ApplyAsync(factory, "doctor.a", "revoke-role", "--role", "doctor");
                break;
            case "unlink":
                await ApplyAsync(factory, "doctor.a", "unlink-doctor");
                break;
            default:
                await ExecuteAsync("UPDATE clinic.doctors SET is_active = false WHERE id = @id", ("id", a));
                break;
        }

        await held.CommitAsync(Ct);

        AssertCode(await request, expected);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.calendar_blocks"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE outcome = 'allowed' AND resource_type = 'calendar_block'"));
    }

    [Fact]
    public async Task A_role_revocation_waits_for_an_authorized_commit_that_already_revalidated()
    {
        var (a, _) = await TwoDoctorsAsync();
        var observer = new PausingObserver();
        await using var factory = DevFactory(configure: s => s.Replace(ServiceDescriptor.Singleton<ICalendarBlockObserver>(observer)));
        using var doctor = await StaffAsync(factory, "doctor.a", ["doctor", "receptionist"], a);

        var request = CreateBlockAsync(doctor, a);
        await observer.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var revoke = Task.Run(() => ApplyAsync(factory, "doctor.a", "revoke-role", "--role", "doctor"), Ct);
        await WaitForLockWaitAsync();
        Assert.False(revoke.IsCompleted);
        observer.Continue.SetResult();

        AssertCode(await request, HttpStatusCode.Created);
        await revoke;
        Assert.Equal(1, await ActiveBlocksAsync());
        AssertCode(await doctor.GetAsync("/api/admin/auth/me"), HttpStatusCode.Unauthorized);
    }

    /// <summary>The real Clinic endpoint takes the doctor's schedule lock exclusively, so it cannot slip between the check and the commit.</summary>
    [Fact]
    public async Task Doctor_deactivation_waits_for_an_authorized_doctor_scoped_commit_and_then_ends_the_scope()
    {
        var (a, _) = await TwoDoctorsAsync();
        var observer = new PausingObserver();
        await using var factory = DevFactory(configure: s => s.Replace(ServiceDescriptor.Singleton<ICalendarBlockObserver>(observer)));
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);
        using var doctor = await StaffAsync(factory, "doctor.a", ["doctor"], a);

        var request = CreateBlockAsync(doctor, a);
        await observer.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var deactivate = Task.Run(() => admin.SendAsync(HttpMethod.Post, $"/api/admin/doctors/{a}/deactivate", new { expectedVersion = 1 }), Ct);
        await WaitForLockWaitAsync();
        Assert.False(deactivate.IsCompleted);
        observer.Continue.SetResult();

        AssertCode(await request, HttpStatusCode.Created);
        AssertCode(await deactivate, HttpStatusCode.OK);
        AssertCode(await CreateBlockAsync(doctor, a, "2030-01-06T11:00", "2030-01-06T11:30"), HttpStatusCode.NotFound);
        Assert.Equal(1, await ActiveBlocksAsync());
    }

    /// <summary>Same in-flight revocation, for the two appointment write transactions.</summary>
    [Theory]
    [InlineData("staff-booking")]
    [InlineData("admin-op")]
    public async Task A_role_revoked_while_an_appointment_write_is_in_flight_stops_the_commit(string operation)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        var reference = await PublicBookingAsync(factory, doctor, service);
        using var reception = await StaffAsync(factory, "reception.only", ["receptionist"]);
        var staffId = (await RowsAsync("SELECT id::text FROM identity_access.staff_accounts")).Single();
        var key = NewKey();

        await using var blocker = await OpenConnectionAsync();
        await using var held = await blocker.BeginTransactionAsync(Ct);
        await ExecuteAsync(blocker, "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", ("key", $"{operation}:{Guid.Parse(staffId):N}:{key}"));
        var request = operation == "admin-op"
            ? StatusAsync(reception, reference, "checked_in", 1, key)
            : WriteAsync(reception, "/api/admin/appointments",
                new { doctorId = doctor, serviceId = service, startAtUtc = "2030-01-06T08:00:00Z", phone = Phone(702), patientName = "Synthetic Walk In" }, key);
        await WaitForLockWaitAsync();
        await ApplyAsync(factory, "reception.only", "revoke-role", "--role", "receptionist");
        await held.CommitAsync(Ct);

        AssertCode(await request, HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.appointments"));
        Assert.Equal(1, await ScalarAsync("SELECT version FROM booking.appointments"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE outcome = 'allowed' AND actor_kind = 'staff'"));
    }

    private async Task WaitForLockWaitAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "Nothing waited on a lock.");
            await Task.Delay(25, Ct);
        }
    }

    private sealed class PausingObserver : ICalendarBlockObserver
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task BeforeCommitAsync(string operation, int attempt, CancellationToken cancellationToken)
        {
            Reached.TrySetResult();
            await Continue.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
    }
}
