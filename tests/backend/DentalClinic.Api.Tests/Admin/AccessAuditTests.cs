using System.Net;
using DentalClinic.Api.Tests.Database;
using Npgsql;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>Test seam: while it exists, the database refuses every access audit insert. Removed on dispose.</summary>
internal sealed class BrokenAudit(NpgsqlConnection connection) : IAsyncDisposable
{
    public static async Task<BrokenAudit> CreateAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            "CREATE FUNCTION identity_access.test_break_audit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected audit failure'; END; $$; " +
            "CREATE TRIGGER tr_test_break_audit BEFORE INSERT ON identity_access.access_audit FOR EACH ROW EXECUTE FUNCTION identity_access.test_break_audit();",
            connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return new BrokenAudit(connection);
    }

    public async ValueTask DisposeAsync()
    {
        await using (var command = new NpgsqlCommand(
            "DROP TRIGGER tr_test_break_audit ON identity_access.access_audit; DROP FUNCTION identity_access.test_break_audit();", connection))
        {
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }

        await connection.DisposeAsync();
    }
}

/// <summary>AC-AUTH-04 (Issue #39): access audit content, fail-closed behaviour, append-only storage and the viewer.</summary>
public sealed class AccessAuditTests(PostgresDatabaseFixture database) : StaffTestBase(database)
{
    private const string Audit = "/api/admin/audit/access";

    [Fact]
    public async Task Reads_changes_and_denials_are_audited_without_personal_data_and_both_audit_tables_are_append_only()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        var reference = await PublicBookingAsync(factory, doctor, service);
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);
        var appointment = (await RowsAsync("SELECT id::text FROM booking.appointments")).Single();

        AssertCode(await admin.GetAsync($"/api/admin/appointments?reference={reference}"), HttpStatusCode.OK);
        AssertCode(await admin.GetAsync($"/api/admin/appointments/{reference}"), HttpStatusCode.OK);
        AssertCode(await admin.GetAsync($"{Blocks}?from={Sunday}&to={Sunday}"), HttpStatusCode.OK);
        AssertCode(await admin.GetAsync($"/api/admin/appointments/{reference}/reschedule-options?date={Sunday}"), HttpStatusCode.OK);
        var block = await CreateBlockAsync(admin, doctor, "2030-01-06T10:00", "2030-01-06T10:30");
        AssertCode(block, HttpStatusCode.Created);
        AssertCode(await ReleaseBlockAsync(admin, block.Body.RootElement.GetProperty("id").GetGuid()), HttpStatusCode.OK);
        AssertCode(await StatusAsync(admin, reference, "checked_in", 1), HttpStatusCode.OK);
        AssertCode(await WriteAsync(admin, $"/api/admin/appointments/{reference}/cancel", new { expectedVersion = 2, reason = "Synthetic cancel reason" }),
            HttpStatusCode.OK);
        AssertCode(await admin.GetAsync(Audit), HttpStatusCode.Forbidden, "auth.forbidden");

        Assert.Equal(
            [
                "cancel:appointment:allowed", "create:calendar_block:allowed", "list:appointment:allowed", "list:calendar_block:allowed",
                "read:appointment:allowed", "read:appointment:allowed", "release:calendar_block:allowed", "request:-:denied",
                "status_change:appointment:allowed",
            ],
            await RowsAsync("SELECT action || ':' || coalesce(resource_type, '-') || ':' || outcome FROM identity_access.access_audit " +
                            "WHERE actor_kind = 'staff' AND session_id IS NOT NULL AND permission IS NOT NULL AND route IS NOT NULL ORDER BY 1"));
        var everything = string.Join('\n', await RowsAsync("SELECT row_to_json(a)::text FROM identity_access.access_audit a"));
        foreach (var secret in new[] { "Synthetic Hidden Patient", Phone(700), reference, "Synthetic staff reason", "Synthetic cancel reason", AdminPassword })
        {
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        }

        Assert.Contains(appointment, everything, StringComparison.Ordinal);
        // Sign-in, logout and owner-CLI events are still recorded, and neither table can be changed or emptied row by row.
        AssertCode(await admin.LogoutAsync(), HttpStatusCode.NoContent);
        Assert.Equal(0, (await CliAsync(factory, "disable", "--username", "admin.only")).ExitCode);
        const string Events = "SELECT event_type FROM identity_access.security_audit_events " +
                              "WHERE event_type IN ('account_provisioned', 'login_succeeded', 'logout', 'account_disabled') ORDER BY 1";
        Assert.Equal(["account_disabled", "account_provisioned", "login_succeeded", "logout"], await RowsAsync(Events));
        var history = await RowsAsync("SELECT row_to_json(e)::text FROM identity_access.security_audit_events e ORDER BY 1");
        foreach (var sql in new[]
                 {
                     "UPDATE identity_access.access_audit SET outcome = 'allowed'",
                     "DELETE FROM identity_access.access_audit",
                     "UPDATE identity_access.security_audit_events SET event_type = 'logout'",
                     "DELETE FROM identity_access.security_audit_events",
                 })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(sql));
            Assert.Equal(PostgresErrorCodes.RestrictViolation, refused.SqlState);
        }

        Assert.Equal(history, await RowsAsync("SELECT row_to_json(e)::text FROM identity_access.security_audit_events e ORDER BY 1"));

        var freeText = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO identity_access.access_audit VALUES (gen_random_uuid(), now(), 'host_operator', NULL, NULL, NULL, 'read', NULL, NULL, 'allowed', NULL, 'Patient Name')"));
        Assert.Equal("ck_access_audit_detail", freeText.ConstraintName);
    }

    [Fact]
    public async Task The_viewer_is_owner_only_bounded_filtered_audited_and_hides_appointment_ids()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        var reference = await PublicBookingAsync(factory, doctor, service);
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);
        using var owner = await StaffAsync(factory, "owner.only", ["owner"]);
        AssertCode(await admin.GetAsync($"/api/admin/appointments/{reference}"), HttpStatusCode.OK);

        var read = await owner.GetAsync($"{Audit}?action=read&outcome=allowed");
        var firstPage = await owner.GetAsync($"{Audit}?limit=1");
        var cursor = firstPage.Body.RootElement.GetProperty("nextCursor").GetString();
        var secondPage = await owner.GetAsync($"{Audit}?limit=1&cursor={cursor}");

        AssertCode(read, HttpStatusCode.OK);
        AssertNoStore(read.Raw);
        var item = Assert.Single(read.Body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("appointment", item.GetProperty("resourceType").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, item.GetProperty("resourceId").ValueKind); // no appointments.read
        Assert.DoesNotContain("Synthetic Hidden Patient", read.Body.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.NotEqual(
            firstPage.Body.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid(),
            secondPage.Body.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid());
        foreach (var query in new[] { "limit=0", "limit=101", "cursor=!!", "outcome=maybe", "action=drop", "staffAccountId=x" })
        {
            AssertCode(await owner.GetAsync($"{Audit}?{query}"), HttpStatusCode.BadRequest, "audit.invalid_query");
        }

        Assert.Equal(3, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE action = 'list' AND resource_type = 'access_audit'"));
    }

    [Fact]
    public async Task When_the_audit_cannot_be_written_every_audited_request_fails_closed_with_503_and_nothing_changes()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        var reference = await PublicBookingAsync(factory, doctor, service);
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);
        using var owner = await StaffAsync(factory, "owner.only", ["owner"]);
        var existing = await CreateBlockAsync(admin, doctor, "2030-01-06T10:00", "2030-01-06T10:30");
        var blockId = existing.Body.RootElement.GetProperty("id").GetGuid();
        const string State =
            "SELECT concat_ws('|', (SELECT string_agg(status || version, ',') FROM booking.appointments), (SELECT count(*) FROM booking.appointment_history), " +
            "(SELECT count(*) FROM booking.calendar_blocks), (SELECT count(*) FROM booking.calendar_blocks WHERE released_at_utc IS NOT NULL), " +
            "(SELECT count(*) FROM booking.admin_operations), (SELECT count(*) FROM booking.staff_bookings), (SELECT count(*) FROM booking.outbox_messages))";
        var before = await RowsAsync(State);

        await using (await BrokenAudit.CreateAsync(await OpenConnectionAsync()))
        {
            AdminResponse[] responses =
            [
                await admin.GetAsync("/api/admin/appointments"),
                await admin.GetAsync($"/api/admin/appointments/{reference}"),
                await admin.GetAsync($"/api/admin/appointments/{reference}/reschedule-options?date={Sunday}"),
                await admin.GetAsync($"{Blocks}?from={Sunday}&to={Sunday}"),
                await StatusAsync(admin, reference, "checked_in", 1),
                await WriteAsync(admin, $"/api/admin/appointments/{reference}/cancel", new { expectedVersion = 1, reason = "x" }),
                await WriteAsync(admin, $"/api/admin/appointments/{reference}/reschedule",
                    new { expectedVersion = 1, reason = "x", startAtUtc = "2030-01-06T09:30:00Z" }),
                await WriteAsync(admin, "/api/admin/appointments",
                    new { doctorId = doctor, serviceId = service, startAtUtc = "2030-01-06T08:30:00Z", phone = Phone(702), patientName = "Synthetic Walk In" }),
                await CreateBlockAsync(admin, doctor, "2030-01-06T11:30", "2030-01-06T12:00"),
                await ReleaseBlockAsync(admin, blockId),
                await owner.GetAsync(Audit),
                await owner.GetAsync("/api/admin/appointments"), // a denial that cannot be recorded
            ];

            Assert.All(responses, response =>
            {
                AssertCode(response, HttpStatusCode.ServiceUnavailable, "audit.unavailable");
                AssertNoStore(response.Raw);
                var text = response.Body.RootElement.GetRawText();
                Assert.DoesNotContain("Synthetic Hidden Patient", text, StringComparison.Ordinal);
                Assert.DoesNotContain(reference, text, StringComparison.Ordinal);
                Assert.DoesNotContain("injected", text, StringComparison.Ordinal);
            });
        }

        Assert.Equal(before, await RowsAsync(State));
        AssertCode(await StatusAsync(admin, reference, "checked_in", 1), HttpStatusCode.OK); // recovers
    }
}
