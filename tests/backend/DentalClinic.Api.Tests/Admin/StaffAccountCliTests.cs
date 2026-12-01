using System.Net;
using DentalClinic.Api.Tests.Database;
using Npgsql;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>AC-AUTH-03 (Issue #39): owner-run role, link and bootstrap commands on real PostgreSQL.</summary>
public sealed class StaffAccountCliTests(PostgresDatabaseFixture database) : StaffTestBase(database)
{
    private const string ActiveRoles =
        "SELECT a.username || ':' || r.role FROM identity_access.staff_role_assignments r JOIN identity_access.staff_accounts a ON a.id = r.staff_account_id " +
        "WHERE r.revoked_at_utc IS NULL ORDER BY 1";

    private Task<long> ActiveOwnersAsync() => ScalarAsync(
        "SELECT count(*) FROM identity_access.staff_role_assignments r JOIN identity_access.staff_accounts a ON a.id = r.staff_account_id " +
        "WHERE r.revoked_at_utc IS NULL AND r.role = 'owner' AND a.is_active");

    [Fact]
    public async Task Provision_defaults_to_clinic_admin_takes_explicit_roles_and_never_creates_an_owner_or_unknown_role()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();

        var byDefault = await ProvisionAsync(factory, "default.user");
        await AccountAsync(factory, "multi.user", ["doctor", "receptionist"]);
        var owner = await CliAsync(factory, "provision", "--username", "new.owner", "--display-name", "X", "--role", "owner");
        var unknown = await CliAsync(factory, "provision", "--username", "new.root", "--display-name", "X", "--role", "root");

        Assert.Contains("clinic_admin (default: no --role given)", byDefault.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(AdminPassword, byDefault.Output, StringComparison.Ordinal);
        Assert.Equal((2, 1), (owner.ExitCode, unknown.ExitCode));
        Assert.Equal(["default.user:clinic_admin", "multi.user:doctor", "multi.user:receptionist"], await RowsAsync(ActiveRoles));
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM identity_access.staff_accounts"));
    }

    [Fact]
    public async Task Changes_are_previewed_need_confirmation_end_sessions_and_a_no_op_keeps_them()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        var doctor = await InsertDoctorAsync();
        using var staff = await StaffAsync(factory, "some.user", ["receptionist"]);

        var preview = await CliAsync(factory, "grant-role", "--username", "some.user", "--role", "doctor");
        var wrongConfirm = await CliAsync(factory, "grant-role", "--username", "some.user", "--role", "doctor", "--confirm", "other.user");
        var noOpGrant = await CliAsync(factory, "grant-role", "--username", "some.user", "--role", "receptionist", "--confirm", "some.user");
        var noOpRevoke = await CliAsync(factory, "revoke-role", "--username", "some.user", "--role", "doctor", "--confirm", "some.user");
        var noOpUnlink = await CliAsync(factory, "unlink-doctor", "--username", "some.user", "--confirm", "some.user");

        Assert.All([preview, wrongConfirm, noOpGrant, noOpRevoke, noOpUnlink], r => Assert.Equal(0, r.ExitCode));
        Assert.Contains("Preview only", preview.Output, StringComparison.Ordinal);
        Assert.Contains("permissions added: calendar.blocks.manage", preview.Output, StringComparison.Ordinal);
        Assert.Equal(["some.user:receptionist"], await RowsAsync(ActiveRoles));
        AssertCode(await staff.GetAsync("/api/admin/auth/me"), HttpStatusCode.OK);

        await ApplyAsync(factory, "some.user", "grant-role", "--role", "doctor");
        AssertCode(await staff.GetAsync("/api/admin/auth/me"), HttpStatusCode.Unauthorized);
        using var second = await SignedInAsync(factory, "some.user");
        await ApplyAsync(factory, "some.user", "link-doctor", "--doctor", doctor.ToString("D"));
        AssertCode(await second.GetAsync("/api/admin/auth/me"), HttpStatusCode.Unauthorized);
        using var third = await SignedInAsync(factory, "some.user");
        var relink = await CliAsync(factory, "link-doctor", "--username", "some.user", "--doctor", doctor.ToString("D"), "--confirm", "some.user");
        Assert.Equal(0, relink.ExitCode);
        AssertCode(await third.GetAsync("/api/admin/auth/me"), HttpStatusCode.OK);
        var show = await CliAsync(factory, "show-access", "--username", "some.user");
        Assert.Contains("Roles: doctor, receptionist", show.Output, StringComparison.Ordinal);
        Assert.Contains($"Doctor link: {doctor:D} (active)", show.Output, StringComparison.Ordinal);
        await ApplyAsync(factory, "some.user", "unlink-doctor");
        AssertCode(await third.GetAsync("/api/admin/auth/me"), HttpStatusCode.Unauthorized);

        Assert.Equal(
            ["grant_role:doctor", "link_doctor:" + doctor.ToString("D"), "unlink_doctor:" + doctor.ToString("D")],
            await RowsAsync("SELECT action || ':' || detail FROM identity_access.access_audit WHERE actor_kind = 'host_operator' AND staff_account_id IS NULL " +
                            "AND route IN ('CLI admin/grant-role', 'CLI admin/link-doctor', 'CLI admin/unlink-doctor') AND detail <> 'receptionist' ORDER BY 1"));
    }

    [Fact]
    public async Task Doctor_links_validate_the_target_and_are_unique_per_account_and_doctor_even_concurrently()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        var active = await InsertDoctorAsync("A");
        var second = await InsertDoctorAsync("B");
        var inactive = await InsertDoctorAsync("C", isActive: false);
        await AccountAsync(factory, "doctor.one", ["doctor"]);
        await AccountAsync(factory, "doctor.two", ["doctor"]);
        Task<(int ExitCode, string Output)> Link(string user, Guid doctor) =>
            CliAsync(factory, "link-doctor", "--username", user, "--doctor", doctor.ToString("D"), "--confirm", user);

        Assert.Equal(2, (await Link("doctor.one", inactive)).ExitCode);
        Assert.Equal(2, (await Link("doctor.one", Guid.NewGuid())).ExitCode);
        Assert.Equal(1, (await CliAsync(factory, "link-doctor", "--username", "doctor.one", "--doctor", "not-a-guid")).ExitCode);
        Assert.Equal(2, (await Link("nobody.here", active)).ExitCode);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.staff_doctor_links"));

        var race = await Task.WhenAll(Task.Run(() => Link("doctor.one", active), Ct), Task.Run(() => Link("doctor.two", active), Ct));

        Assert.Equal([0, 2], race.Select(r => r.ExitCode).Order());
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.staff_doctor_links WHERE unlinked_at_utc IS NULL"));
        var winner = race[0].ExitCode == 0 ? "doctor.one" : "doctor.two";
        Assert.Equal(2, (await Link(winner, second)).ExitCode); // already linked elsewhere

        // The database itself enforces both uniqueness rules.
        var sameDoctor = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO identity_access.staff_doctor_links SELECT gen_random_uuid(), a.id, @d, now(), NULL FROM identity_access.staff_accounts a " +
            "WHERE a.username <> @u", ("d", active), ("u", winner)));
        var sameAccount = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO identity_access.staff_doctor_links SELECT gen_random_uuid(), a.id, @d, now(), NULL FROM identity_access.staff_accounts a " +
            "WHERE a.username = @u", ("d", second), ("u", winner)));
        Assert.Equal("ux_staff_doctor_links_active_doctor", sameDoctor.ConstraintName);
        Assert.Equal("ux_staff_doctor_links_active_account", sameAccount.ConstraintName);
    }

    [Fact]
    public async Task The_first_owner_is_bootstrapped_deliberately_and_only_once_even_concurrently()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory, "first.user");
        await ProvisionAsync(factory, "second.user");
        Task<(int ExitCode, string Output)> Bootstrap(string user) =>
            CliAsync(factory, "bootstrap-owner", "--username", user, "--confirm", user);

        var preview = await CliAsync(factory, "bootstrap-owner", "--username", "first.user");
        var grantBeforeBootstrap = await CliAsync(factory, "grant-role", "--username", "first.user", "--role", "owner", "--confirm", "first.user");

        Assert.Equal((0, 2), (preview.ExitCode, grantBeforeBootstrap.ExitCode));
        Assert.Equal(0, await ActiveOwnersAsync());

        var race = await Task.WhenAll(Task.Run(() => Bootstrap("first.user"), Ct), Task.Run(() => Bootstrap("second.user"), Ct));

        Assert.Equal([0, 2], race.Select(r => r.ExitCode).Order());
        Assert.Equal(1, await ActiveOwnersAsync());
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE action = 'bootstrap_owner' AND actor_kind = 'host_operator'"));
    }

    [Theory]
    [InlineData("revoke-role")]
    [InlineData("disable")]
    public async Task The_last_active_owner_cannot_be_removed_even_by_concurrent_commands(string command)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await AccountAsync(factory, "owner.one", ["owner"]);
        await AccountAsync(factory, "owner.two", ["owner"]);
        Task<(int ExitCode, string Output)> Remove(string user) => command == "disable"
            ? CliAsync(factory, "disable", "--username", user)
            : CliAsync(factory, "revoke-role", "--username", user, "--role", "owner", "--confirm", user);

        for (var round = 0; round < 5; round++)
        {
            var race = await Task.WhenAll(Task.Run(() => Remove("owner.one"), Ct), Task.Run(() => Remove("owner.two"), Ct));

            Assert.Equal([0, 2], race.Select(r => r.ExitCode).Order());
            Assert.Equal(1, await ActiveOwnersAsync());
            var (removed, remaining) = race[0].ExitCode == 0 ? ("owner.one", "owner.two") : ("owner.two", "owner.one");
            Assert.Equal(2, (await Remove(remaining)).ExitCode);
            if (command == "disable")
            {
                Assert.Equal(0, (await CliAsync(factory, "enable", "--username", removed)).ExitCode);
            }
            else
            {
                await ApplyAsync(factory, removed, "grant-role", "--role", "owner");
            }

            Assert.Equal(2, await ActiveOwnersAsync());
        }
    }

    [Fact]
    public async Task A_failed_audit_write_rolls_the_whole_command_back()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var staff = await StaffAsync(factory, "some.user", ["receptionist"]);
        await using var broken = await BrokenAudit.CreateAsync(await OpenConnectionAsync());

        await Assert.ThrowsAnyAsync<Exception>(() => CliAsync(factory, "grant-role", "--username", "some.user", "--role", "doctor", "--confirm", "some.user"));

        Assert.Equal(["some.user:receptionist"], await RowsAsync(ActiveRoles));
        AssertCode(await staff.GetAsync("/api/admin/auth/me"), HttpStatusCode.OK); // sessions untouched
    }
}
