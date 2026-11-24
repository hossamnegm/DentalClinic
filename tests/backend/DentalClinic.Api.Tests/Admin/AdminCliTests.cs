using DentalClinic.Api.Tests.Database;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// The owner-only provisioning CLI: the ONLY way to create an admin. Strong-password policy, confirmation, idempotent and
/// duplicate-safe (also under concurrency), never echoes or stores the password in clear text.
/// </summary>
public sealed class AdminCliTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    [Fact]
    public async Task Provision_creates_one_clinic_admin_with_a_pbkdf2_hash_and_never_prints_the_password()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        var secrets = new QueuedSecrets(AdminPassword, AdminPassword);

        var (exit, output) = await RunCliAsync(factory, secrets, "provision", "--username", "Owner.Test", "--display-name", AdminDisplayName);

        Assert.Equal(0, exit);
        Assert.DoesNotContain(AdminPassword, output, StringComparison.Ordinal);
        Assert.Equal(2, secrets.Prompts.Count); // password + confirmation, both read through the no-echo reader
        await using var connection = await OpenConnectionAsync();
        Assert.Equal(["owner.test|Test Owner|clinic_admin|True|0"],
            await QueryStringsAsync(connection, "SELECT username || '|' || display_name || '|' || role || '|' || CASE WHEN is_active THEN 'True' ELSE 'False' END || '|' || failed_login_count FROM identity_access.staff_accounts"));
        var hash = Assert.Single(await QueryStringsAsync(connection, "SELECT password_hash FROM identity_access.staff_accounts"));
        var bytes = Convert.FromBase64String(hash);
        Assert.Equal(0x01, bytes[0]); // Identity V3 format marker
        Assert.Equal(2u, ReadUInt32(bytes, 1)); // PRF = HMACSHA512
        Assert.True(ReadUInt32(bytes, 5) >= 210_000, "PBKDF2 iteration count below 210,000");
        Assert.DoesNotContain(AdminPassword, hash, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'account_provisioned'"));
    }

    [Fact]
    public async Task Provisioning_an_existing_username_is_refused_and_changes_nothing()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        var before = await QueryStringsAsync(await OpenConnectionAsync(), "SELECT password_hash || security_stamp FROM identity_access.staff_accounts");
        var secrets = new QueuedSecrets("Another-strong-passphrase-1", "Another-strong-passphrase-1");

        var (exit, output) = await RunCliAsync(factory, secrets, "provision", "--username", "OWNER.test", "--display-name", "Someone Else");

        Assert.Equal(2, exit);
        Assert.Contains("already exists", output, StringComparison.Ordinal);
        Assert.Empty(secrets.Prompts); // refused before asking for a password
        Assert.Equal(before, await QueryStringsAsync(await OpenConnectionAsync(), "SELECT password_hash || security_stamp FROM identity_access.staff_accounts"));
    }

    [Fact]
    public async Task Concurrent_provisioning_of_the_same_username_creates_exactly_one_account()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ProvisionAsync(factory)));

        Assert.Equal(1, results.Count(r => r.ExitCode == 0));
        Assert.All(results.Where(r => r.ExitCode != 0), r => Assert.Equal(2, r.ExitCode));
        Assert.Equal(1, await CountAsync("identity_access.staff_accounts"));
    }

    [Theory]
    [InlineData("short-Pass1")] // too short
    [InlineData("aaaaaaaaaaaaaaaaaaaa")] // too few distinct characters
    [InlineData("my-owner.test-is-long-enough")] // contains the username
    [InlineData("SuperLongPassword-2030!")] // contains a forbidden word
    [InlineData("dentalclinic-rocks-2030")] // contains a forbidden word
    public async Task Weak_passwords_are_rejected_without_creating_an_account(string password)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();

        var (exit, output) = await ProvisionAsync(factory, password: password);

        Assert.Equal(2, exit);
        Assert.Contains("Password rejected", output, StringComparison.Ordinal);
        Assert.DoesNotContain(password, output, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync("identity_access.staff_accounts"));
    }

    [Fact]
    public async Task A_mismatched_confirmation_or_no_input_creates_nothing()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();

        var mismatch = await RunCliAsync(factory, new QueuedSecrets(AdminPassword, AdminPassword + "!"), "provision", "--username", AdminUser, "--display-name", AdminDisplayName);
        var empty = await RunCliAsync(factory, new QueuedSecrets(), "provision", "--username", AdminUser, "--display-name", AdminDisplayName);

        Assert.Equal(2, mismatch.ExitCode);
        Assert.Contains("do not match", mismatch.Output, StringComparison.Ordinal);
        Assert.Equal(2, empty.ExitCode);
        Assert.Equal(0, await CountAsync("identity_access.staff_accounts"));
    }

    [Theory]
    [InlineData("provision", "--username", "ab", "--display-name", "X")] // username too short
    [InlineData("provision", "--username", "Bad Name", "--display-name", "X")]
    [InlineData("provision", "--username", "owner.test")] // display name missing
    [InlineData("grant-role", "--username", "owner.test")] // no such command (no role assignment)
    [InlineData("provision")]
    public async Task Invalid_usage_is_exit_code_1_and_creates_nothing(params string[] args)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();

        var (exit, _) = await RunCliAsync(factory, new QueuedSecrets(AdminPassword, AdminPassword), args);

        Assert.Equal(1, exit);
        Assert.Equal(0, await CountAsync("identity_access.staff_accounts"));
    }

    [Theory]
    [InlineData("reset-password")]
    [InlineData("disable")]
    [InlineData("enable")]
    [InlineData("revoke-sessions")]
    public async Task Commands_on_an_unknown_account_are_refused(string command)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();

        var (exit, output) = await RunCliAsync(factory, new QueuedSecrets(AdminPassword, AdminPassword), command, "--username", "nobody.here");

        Assert.Equal(2, exit);
        Assert.Contains("No account named", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task There_is_no_default_account_and_no_seed()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        _ = factory.Server; // start the host: nothing is created at startup

        Assert.Equal(0, await CountAsync("identity_access.staff_accounts"));
    }

    private static uint ReadUInt32(byte[] buffer, int offset) =>
        ((uint)buffer[offset] << 24) | ((uint)buffer[offset + 1] << 16) | ((uint)buffer[offset + 2] << 8) | buffer[offset + 3];
}
