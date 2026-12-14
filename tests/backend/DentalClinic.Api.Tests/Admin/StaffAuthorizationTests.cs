using System.Net;
using System.Text.RegularExpressions;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.IdentityAccess.Access;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.IdentityAccess.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// AC-AUTH-01 (Issue #39): every /api/admin route has exactly one declared access rule, unknown routes fail closed, and
/// every role set gets exactly the approved matrix on every route by direct HTTP.
/// </summary>
public sealed class StaffAuthorizationTests(PostgresDatabaseFixture database) : StaffTestBase(database)
{
    private const string Anonymous = "anonymous";
    private const string Session = "session";

    /// <summary>The expected route → access table, written independently of the production declarations.</summary>
    private static readonly Dictionary<string, string> Routes = new(StringComparer.Ordinal)
    {
        ["GET /api/admin/auth/csrf"] = Anonymous,
        ["POST /api/admin/auth/login"] = Anonymous,
        ["GET /api/admin/auth/me"] = Session,
        ["POST /api/admin/auth/logout"] = Session,
        ["GET /api/admin/audit/access"] = "audit.read",
        ["GET /api/admin/appointments"] = "appointments.read",
        ["GET /api/admin/appointments/{reference}"] = "appointments.read",
        ["GET /api/admin/appointments/immediate-slots"] = "appointments.manage",
        ["POST /api/admin/appointments"] = "appointments.manage",
        ["POST /api/admin/appointments/{reference}/status"] = "appointments.progress",
        ["POST /api/admin/appointments/{reference}/cancel"] = "appointments.manage",
        ["POST /api/admin/appointments/{reference}/reschedule"] = "appointments.manage",
        ["GET /api/admin/appointments/{reference}/reschedule-options"] = "appointments.manage",
        ["POST /api/admin/appointments/{reference}/subject"] = "appointments.subject.assign",
        ["POST /api/admin/patients/lookup"] = "patients.read",
        ["GET /api/admin/patients/{patientId:guid}"] = "patients.read",
        ["GET /api/admin/patients/{patientId:guid}/name-revisions"] = "patients.identity.verify",
        ["POST /api/admin/patients/{patientId:guid}/name-correction"] = "patients.identity.verify",
        ["POST /api/admin/patients/{patientId:guid}/quarantine"] = "patients.identity.verify",
        ["POST /api/admin/patients/{patientId:guid}/phone-change"] = "patients.channel.manage",
        ["POST /api/admin/patients/{patientId:guid}/phone-revocation"] = "patients.channel.manage",
        ["POST /api/admin/patients/phone-reassignment"] = "patients.channel.manage",
        ["GET /api/admin/patients/review-cases"] = "patients.identity.verify",
        ["POST /api/admin/patients/review-cases/{caseId:guid}/resolution"] = "patients.identity.verify",
        // EDHR-002C (Issue #47)
        ["POST /api/admin/patients/search"] = "patients.read",
        ["GET /api/admin/patients/recent"] = "patients.read",
        ["GET /api/admin/patients/{patientId:guid}/profile"] = "patients.read",
        ["GET /api/admin/patients/{patientId:guid}/revisions"] = "patients.write",
        ["POST /api/admin/patients/"] = "patients.write",
        ["PUT /api/admin/patients/{patientId:guid}/demographics"] = "patients.write",
        ["POST /api/admin/patients/{patientId:guid}/contacts"] = "patients.write",
        ["POST /api/admin/patients/{patientId:guid}/contacts/{contactId:guid}/end"] = "patients.write",
        ["POST /api/admin/patients/{patientId:guid}/relationships"] = "patients.write",
        ["POST /api/admin/patients/{patientId:guid}/relationships/{relationshipId:guid}/end"] = "patients.write",
        ["POST /api/admin/patients/{patientId:guid}/archive"] = "patients.archive",
        ["POST /api/admin/patients/{patientId:guid}/reactivate"] = "patients.archive",
        ["POST /api/admin/patients/merge-preview"] = "patients.merge",
        ["POST /api/admin/patients/merges"] = "patients.merge",
        ["POST /api/admin/patients/merges/{mergeId:guid}/reversal"] = "patients.merge",
        // EDHR-002C-V (OD-VER-01): in-person patient confirmation.
        ["POST /api/admin/patients/{patientId:guid}/identity-verification"] = "patients.identity.attest",
        ["POST /api/admin/patients/{patientId:guid}/identity-verification/correction"] = "patients.identity.attest",
        ["POST /api/admin/patients/{patientId:guid}/identity-verification/revocation"] = "patients.identity.attest",
        ["POST /api/admin/patients/{patientId:guid}/identity-verification/rejection"] = "patients.identity.attest",
        ["GET /api/admin/patients/{patientId:guid}/identity-verifications"] = "patients.write",
        ["POST /api/admin/appointments/patient-summaries"] = "appointments.read",
        ["GET /api/admin/calendar/blocks"] = "appointments.read",
        ["POST /api/admin/calendar/blocks"] = "calendar.blocks.manage",
        ["POST /api/admin/calendar/blocks/{id}/release"] = "calendar.blocks.manage",
        ["GET /api/admin/booking-settings"] = "booking.configure",
        ["PUT /api/admin/booking-settings"] = "booking.configure",
        ["GET /api/admin/reports/appointments"] = "reports.read",
        ["GET /api/admin/doctors"] = "clinic.configure",
        ["POST /api/admin/doctors"] = "clinic.configure",
        ["PUT /api/admin/doctors/{id}"] = "clinic.configure",
        ["POST /api/admin/doctors/{id}/activate"] = "clinic.configure",
        ["POST /api/admin/doctors/{id}/deactivate"] = "clinic.configure",
        ["GET /api/admin/doctors/{id}/schedule"] = "clinic.configure",
        ["PUT /api/admin/doctors/{id}/services/{serviceId}"] = "clinic.configure",
        ["DELETE /api/admin/doctors/{id}/services/{serviceId}"] = "clinic.configure",
        ["POST /api/admin/doctors/{id}/working-hours"] = "clinic.configure",
        ["PUT /api/admin/doctors/{id}/working-hours/{hoursId}"] = "clinic.configure",
        ["DELETE /api/admin/doctors/{id}/working-hours/{hoursId}"] = "clinic.configure",
        ["POST /api/admin/doctors/{id}/closures"] = "clinic.configure",
        ["PUT /api/admin/doctors/{id}/closures/{closureId}"] = "clinic.configure",
        ["DELETE /api/admin/doctors/{id}/closures/{closureId}"] = "clinic.configure",
        ["GET /api/admin/services"] = "clinic.configure",
        ["POST /api/admin/services"] = "clinic.configure",
        ["PUT /api/admin/services/{id}"] = "clinic.configure",
        ["POST /api/admin/services/{id}/activate"] = "clinic.configure",
        ["POST /api/admin/services/{id}/deactivate"] = "clinic.configure",
    };

    /// <summary>The effective matrix of Issue #39, per single role.</summary>
    private static readonly Dictionary<string, string[]> Matrix = new(StringComparer.Ordinal)
    {
        ["clinic_admin"] =
        [
            "appointments.read", "appointments.manage", "appointments.progress", "calendar.blocks.manage", "clinic.configure",
            "booking.configure", "reports.read", "patients.read", "patients.channel.manage", "patients.identity.verify",
            "appointments.subject.assign", "patients.write", "patients.archive", "patients.identity.attest",
        ],
        ["owner"] = ["clinic.configure", "booking.configure", "reports.read", "accounts.manage", "audit.read"],
        ["receptionist"] =
        [
            "appointments.read", "appointments.manage", "appointments.progress", "patients.read", "patients.channel.manage",
            "patients.identity.verify", "appointments.subject.assign", "patients.write",
        ],
        // OD-AUTH-05 (Issue #47): merge and reversal are doctor-only.
        ["doctor"] =
        [
            "appointments.read", "appointments.progress", "calendar.blocks.manage", "patients.read", "patients.channel.manage",
            "patients.identity.verify", "appointments.subject.assign", "patients.write", "patients.archive", "patients.merge",
            "patients.identity.attest",
        ],
    };

    private static List<(string Name, Endpoint Endpoint)> Endpoints(ApiFactory factory)
    {
        _ = factory.Server;
        return [.. factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/admin", StringComparison.Ordinal) == true)
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(m => ($"{m} {e.RoutePattern.RawText}", (Endpoint)e)))];
    }

    [Fact]
    public void Every_admin_route_declares_exactly_the_expected_access()
    {
        using var factory = new ApiFactory("Production");

        var actual = Endpoints(factory).ToDictionary(e => e.Name, e =>
        {
            var access = Assert.Single(e.Endpoint.Metadata.GetOrderedMetadata<StaffEndpointAccess>());
            return access.Kind switch
            {
                StaffEndpointAccessKind.Anonymous => Anonymous,
                StaffEndpointAccessKind.AuthenticatedSession => Session,
                _ => access.Permission!,
            };
        });

        Assert.Equal(Routes.OrderBy(r => r.Key, StringComparer.Ordinal), actual.OrderBy(r => r.Key, StringComparer.Ordinal));
        Assert.Empty(StaffEndpointAccessValidation.Problems(Endpoints(factory).Select(e => e.Endpoint)));
    }

    [Fact]
    public void The_code_role_map_is_exactly_the_approved_matrix_with_union_and_no_unknown_role()
    {
        foreach (var (role, permissions) in Matrix)
        {
            Assert.Equal(permissions.Order(StringComparer.Ordinal), RolePermissions.For(role).Order(StringComparer.Ordinal));
        }

        Assert.Equal(Matrix.Keys.Order(StringComparer.Ordinal), StaffRoles.All.Order(StringComparer.Ordinal));
        Assert.Equal(Matrix["doctor"].Union(Matrix["receptionist"]).Order(StringComparer.Ordinal), RolePermissions.Union(["doctor", "receptionist"]));
        Assert.Empty(RolePermissions.Union(["super_admin", "*", "CLINIC_ADMIN"]));
    }

    [Fact]
    public async Task An_undeclared_or_doubly_declared_admin_route_stops_startup_and_is_denied_even_to_clinic_admin()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapGet("/api/admin/new-thing", () => "x");
        app.MapGet("/api/admin/twice", () => "x")
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.ReportsRead), StaffEndpointAccess.Session());

        var error = Assert.Throws<InvalidOperationException>(() => StaffEndpointAccessValidation.EnsureValid(app));

        Assert.Contains("/api/admin/new-thing: 0 access declarations", error.Message, StringComparison.Ordinal);
        Assert.Contains("/api/admin/twice: 2 access declarations", error.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => StaffEndpointAccess.Require("everything.manage"));

        var http = new DefaultHttpContext();
        http.Items[StaffAccessSnapshot.ItemsKey] = new StaffAccessSnapshot(
            Guid.NewGuid(), Guid.NewGuid(), ["clinic_admin"], RolePermissions.For("clinic_admin"), null);
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "undeclared"));
        var context = new AuthorizationHandlerContext([new StaffEndpointAccessRequirement()], http.User, http);

        await new StaffEndpointAccessHandler().HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Theory]
    [InlineData("clinic_admin")]
    [InlineData("owner")]
    [InlineData("receptionist")]
    [InlineData("doctor")]
    [InlineData("doctor,receptionist")]
    [InlineData("doctor,clinic_admin")]
    [InlineData("owner,doctor")]
    public async Task Each_role_set_gets_exactly_the_matrix_on_every_protected_route(string roleList)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, _) = await SeedBookableAsync();
        await using var factory = DevFactory();
        var roles = roleList.Split(',');
        var expected = roles.SelectMany(r => Matrix[r]).ToHashSet(StringComparer.Ordinal);
        using var staff = await StaffAsync(factory, "matrix.user", roles, roles.Contains("doctor") ? doctor : null);

        var me = await staff.GetAsync("/api/admin/auth/me");
        Assert.Equal(expected.Order(StringComparer.Ordinal), Strings(me.Body.RootElement, "permissions"));
        Assert.Equal(roles.Order(StringComparer.Ordinal), Strings(me.Body.RootElement, "roles"));
        Assert.Equal(
            roles.Contains("clinic_admin") ? "all" : roles.Contains("doctor") ? "own" : "none",
            me.Body.RootElement.GetProperty("calendarBlockScope").GetString());

        var denied = 0;
        foreach (var (name, access) in Routes.Where(r => r.Value is not (Anonymous or Session)))
        {
            var parts = name.Split(' ');
            var path = Regex.Replace(parts[1].Replace("{reference}", "DC-AAAAA-BBBBB", StringComparison.Ordinal), @"\{[A-Za-z]+(:guid)?\}", Guid.NewGuid().ToString());
            // The status route needs the exact target permission; probe it with a progress target here.
            object? body = parts[0] == "GET" ? null : new { status = "in_progress", expectedVersion = 1 };

            var response = await staff.SendAsync(new HttpMethod(parts[0]), path, body, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));

            if (expected.Contains(access))
            {
                Assert.True(response.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden), $"{roleList}: {name} was refused ({(int)response.Status}).");
            }
            else
            {
                denied++;
                Assert.True(response.Status == HttpStatusCode.Forbidden, $"{roleList}: {name} returned {(int)response.Status}.");
                Assert.Equal("auth.forbidden", response.Code);
                AssertNoStore(response.Raw);
            }
        }

        // Every refusal left exactly one committed audit row.
        Assert.Equal(denied, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE outcome = 'denied' AND action = 'request'"));
        AssertCode(await staff.LogoutAsync(), HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task An_account_without_roles_cannot_sign_in_and_roles_are_read_from_the_database_on_every_request()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var staff = await StaffAsync(factory, "changing.user", ["clinic_admin"]);
        AssertCode(await staff.GetAsync("/api/admin/booking-settings"), HttpStatusCode.OK);

        // Even a change made behind the application's back (no stamp rotation) is effective on the next request.
        await ExecuteAsync("UPDATE identity_access.staff_role_assignments SET role = 'receptionist'");
        AssertCode(await staff.GetAsync("/api/admin/booking-settings"), HttpStatusCode.Forbidden, "auth.forbidden");
        AssertCode(await staff.GetAsync("/api/admin/appointments"), HttpStatusCode.OK);

        await ApplyAsync(factory, "changing.user", "revoke-role", "--role", "receptionist");
        AssertCode(await staff.GetAsync("/api/admin/auth/me"), HttpStatusCode.Unauthorized, "auth.unauthenticated");
        using var again = Browser(factory);
        AssertCode(await again.LoginAsync("changing.user", AdminPassword), HttpStatusCode.Unauthorized, "auth.invalid_credentials");

        // The legacy role column grants nothing.
        Assert.Equal(["clinic_admin"], await RowsAsync("SELECT role FROM identity_access.staff_accounts"));
        var unknown = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(
            "UPDATE identity_access.staff_role_assignments SET role = 'super_admin'"));
        Assert.Equal("ck_staff_role_assignments_role", unknown.ConstraintName);
    }

    [Fact]
    public async Task Status_targets_need_their_exact_permission_before_any_lookup_and_allowed_actions_match_the_caller()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock: clock);
        var reference = await PublicBookingAsync(factory, doctor, service);
        using var owner = await StaffAsync(factory, "owner.only", ["owner"]);
        using var doctorUser = await StaffAsync(factory, "doctor.only", ["doctor"], doctor);
        using var reception = await StaffAsync(factory, "reception.only", ["receptionist"]);
        var detail = $"/api/admin/appointments/{reference}";

        async Task<List<string>> ActionsAsync(AdminBrowser who) => Strings((await who.GetAsync(detail)).Body.RootElement, "allowedActions");

        Assert.Empty(await ActionsAsync(doctorUser));
        Assert.Equal(["cancel", "checked_in", "reschedule"], (await ActionsAsync(reception)).Order(StringComparer.Ordinal));
        foreach (var target in new[] { "checked_in", "no_show", "in_progress", "completed" })
        {
            AssertCode(await StatusAsync(owner, reference, target, 1), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        // Existing and unknown references answer identically to a caller without the permission.
        foreach (var target in new[] { "checked_in", "no_show" })
        {
            AssertCode(await StatusAsync(doctorUser, reference, target, 1), HttpStatusCode.Forbidden, "auth.forbidden");
            AssertCode(await StatusAsync(doctorUser, "DC-ZZZZZ-ZZZZZ", target, 1), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        foreach (var command in new[] { "cancel", "reschedule" })
        {
            AssertCode(await WriteAsync(doctorUser, $"{detail}/{command}", new { expectedVersion = 1, reason = "x", startAtUtc = "2030-01-06T09:30:00Z" }),
                HttpStatusCode.Forbidden, "auth.forbidden");
        }

        AssertCode(await WriteAsync(doctorUser, "/api/admin/appointments", new { }), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal(1, await ScalarAsync("SELECT version FROM booking.appointments"));

        var key = NewKey();
        AssertCode(await StatusAsync(reception, reference, "checked_in", 1, key), HttpStatusCode.OK);
        AssertCode(await StatusAsync(reception, reference, "checked_in", 1, key), HttpStatusCode.OK); // authorized replay
        Assert.Equal(["in_progress"], (await ActionsAsync(doctorUser)));
        AssertCode(await StatusAsync(doctorUser, reference, "in_progress", 2), HttpStatusCode.OK);
        Assert.Equal(["completed"], await ActionsAsync(doctorUser));
        var completeKey = NewKey();
        AssertCode(await StatusAsync(doctorUser, reference, "completed", 3, completeKey), HttpStatusCode.OK);
        AssertCode(await StatusAsync(doctorUser, reference, "completed", 3, completeKey), HttpStatusCode.OK);
        Assert.Equal(4, await ScalarAsync("SELECT version FROM booking.appointments"));

        // The replay is no way around a revoked role.
        await ApplyAsync(factory, "reception.only", "revoke-role", "--role", "receptionist");
        // The ended session is anonymous now, so its antiforgery token no longer matches (403) and reads answer 401.
        AssertCode(await StatusAsync(reception, reference, "checked_in", 1, key), HttpStatusCode.Forbidden, "auth.csrf_token_invalid");
        AssertCode(await reception.GetAsync(detail), HttpStatusCode.Unauthorized, "auth.unauthenticated");
        using var receptionAgain = Browser(factory);
        AssertCode(await receptionAgain.LoginAsync("reception.only", AdminPassword), HttpStatusCode.Unauthorized);

        // No-show time rule unchanged: refused before start + 15 minutes, allowed afterwards, never for a doctor.
        var second = await PublicBookingAsync(factory, doctor, service, "2030-01-06T08:00:00Z", 701);
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);
        AssertCode(await StatusAsync(admin, second, "no_show", 1), HttpStatusCode.Conflict, "booking.no_show_grace_not_elapsed");
        clock.Advance(new DateTimeOffset(2030, 1, 6, 8, 15, 0, TimeSpan.Zero) - Now);
        using var laterAdmin = await SignedInAsync(factory, "admin.only");
        using var laterDoctor = await SignedInAsync(factory, "doctor.only");
        AssertCode(await StatusAsync(laterDoctor, second, "no_show", 1), HttpStatusCode.Forbidden, "auth.forbidden");
        AssertCode(await StatusAsync(laterAdmin, second, "no_show", 1), HttpStatusCode.OK);
    }
}
