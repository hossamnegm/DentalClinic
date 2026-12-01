using DentalClinic.Modules.Clinic.Features.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using DentalClinic.Api.Tests.Admin;

namespace DentalClinic.Api.Tests.Clinic;

/// <summary>EDHR-002A: <c>clinic provision --apply</c> checks its actor inside its own transaction.</summary>
public sealed partial class ClinicProvisioningTests
{
    [Theory]
    [InlineData("UPDATE identity_access.staff_accounts SET is_active = false")]
    [InlineData("UPDATE identity_access.staff_role_assignments SET revoked_at_utc = granted_at_utc, revoked_by = 'host_operator'")]
    public async Task An_actor_disabled_or_revoked_after_the_first_check_provisions_nothing(string change)
    {
        Database.SkipIfUnavailable();
        await using var factory = await ArrangeAsync();
        var (_, preview) = await ClinicAsync(factory);

        Task<(int Exit, string Output)> apply;
        await using (var blocker = await OpenConnectionAsync())
        {
            await using var held = await blocker.BeginTransactionAsync(Ct);
            await ExecuteAsync(blocker, "SELECT 1 FROM identity_access.staff_accounts FOR UPDATE");
            apply = Task.Run(() => ClinicAsync(factory, "--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser), Ct);
            await WaitForActorLockAsync(); // the unlocked check already passed
            await ExecuteAsync(blocker, change);
            await held.CommitAsync(Ct);
        }

        var (exit, output) = await apply;
        Assert.Equal(2, exit);
        Assert.Contains("No active account with clinic.configure", output, StringComparison.Ordinal);
        Assert.Equal(0, await CountAsync("clinic.doctors") + await CountAsync("clinic.configuration_audit"));
    }

    [Fact]
    public async Task Disabling_the_actor_waits_for_a_provisioning_that_already_revalidated()
    {
        Database.SkipIfUnavailable();
        var observer = new PausingProvisioning();
        await using var factory = await ArrangeAsync(s => s.Replace(ServiceDescriptor.Singleton<IClinicAdminObserver>(observer)));
        var (_, preview) = await ClinicAsync(factory);

        var apply = Task.Run(() => ClinicAsync(factory, "--apply", "--plan", FingerprintOf(preview), "--actor", AdminUser), Ct);
        await observer.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var disable = Task.Run(() => RunCliAsync(factory, new QueuedSecrets(), "disable", "--username", AdminUser), Ct);
        await WaitForActorLockAsync();
        Assert.False(disable.IsCompleted);
        observer.Continue.SetResult();

        Assert.Equal(0, (await apply).Exit);
        Assert.Equal(0, (await disable).ExitCode);
        Assert.Equal(1, await CountAsync("clinic.doctors"));
    }

    private async Task WaitForActorLockAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await using var connection = await OpenConnectionAsync();
            var waiting = await QueryStringsAsync(connection, "SELECT pid::text FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'");
            if (waiting.Count > 0)
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, "Nothing waited on a lock.");
            await Task.Delay(25, Ct);
        }
    }

    private sealed class PausingProvisioning : IClinicAdminObserver
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task BeforeCommitAsync(string operation, CancellationToken cancellationToken)
        {
            Reached.TrySetResult();
            await Continue.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
    }
}
