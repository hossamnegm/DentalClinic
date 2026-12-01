using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Modules.Patients.Operations;

/// <summary>
/// Owner-run, offline identity commands (no HTTP endpoint). Output holds counts and codes only, never personal data.
/// <code>
/// patients identity-report                                  counts only; works before the migrations
/// patients open-review-cases [--apply --actor &lt;username&gt;]   preview, then open legacy review cases
/// patients phone-sharing [--apply --plan &lt;fingerprint&gt; --actor &lt;owner&gt;]   preview; apply is unavailable in this release
/// patients rollback-check                                   application rollback conditions (application stopped)
/// </code>
/// Exit codes: 0 done / conditions met, 1 usage, 2 refused or a condition failed, 3 database unavailable.
/// </summary>
public static class PatientsCli
{
    public const string CommandName = "patients";

    public static bool IsPatientsCommand(string[] args) => args is [CommandName, ..];

    /// <param name="findActiveStaffId">Resolves (username, permission) to an ACTIVE account whose current roles grant it
    /// (IdentityAccess, wired by the host).</param>
    public static async Task<int> RunAsync(
        string[] args, IServiceProvider services, Func<string, string, CancellationToken, Task<Guid?>> findActiveStaffId, TextWriter output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(findActiveStaffId);
        ArgumentNullException.ThrowIfNull(output);

        var command = args.Length > 1 ? args[1] : null;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var apply = false;
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] == "--apply")
            {
                apply = true;
            }
            else if (args[i] is "--actor" or "--plan" && i + 1 < args.Length)
            {
                options[args[i]] = args[++i];
            }
            else if (args[i].StartsWith("--ConnectionStrings", StringComparison.Ordinal))
            {
                // host configuration passed on the command line
            }
            else
            {
                return Usage(output);
            }
        }

        try
        {
            await using var scope = services.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            switch (command)
            {
                case "identity-report" when !apply:
                {
                    var r = await provider.GetRequiredService<IdentityReview>().ReportAsync(cancellationToken);
                    output.WriteLine("Identity dry run (counts only; signals are for review priority, not proof of ambiguity).");
                    output.WriteLine($"patients={r.Patients} created_by_otp={r.CreatedByOtp} created_by_staff={r.CreatedByStaff}");
                    output.WriteLine($"records_with_1_appointment={r.WithOneAppointment} with_2={r.WithTwoAppointments} with_3_or_more={r.WithThreeOrMore}");
                    output.WriteLine($"several_open_bookings={r.WithSeveralOpenBookings} overlapping_open_bookings={r.WithOverlappingOpenBookings}");
                    output.WriteLine($"online_and_reused_staff_mixed={r.MixingOnlineAndReusedStaffBookings} reused_staff_bookings={r.ReusedStaffBookings}");
                    output.WriteLine($"records_needing_review={r.NeedingReview}");
                    return 0;
                }

                case "open-review-cases":
                {
                    var review = provider.GetRequiredService<IdentityReview>();
                    if (!apply)
                    {
                        output.WriteLine($"Dry run: {(await review.CandidatesAsync(cancellationToken)).Count} review case(s) would be opened. Nothing was changed.");
                        return 0;
                    }

                    if (!options.TryGetValue("--actor", out var name))
                    {
                        return Usage(output);
                    }

                    var actor = await findActiveStaffId(name, StaffPermissions.PatientsIdentityVerify, cancellationToken);
                    var opened = actor is { } id ? await review.OpenCasesAsync(id, cancellationToken) : null;
                    if (opened is null)
                    {
                        output.WriteLine($"Refused: the actor must be an active account with {StaffPermissions.PatientsIdentityVerify}. Nothing was changed.");
                        return 2;
                    }

                    output.WriteLine($"Opened {opened} review case(s).");
                    return 0;
                }

                case "phone-sharing":
                {
                    var activation = provider.GetRequiredService<PhoneSharingActivation>();
                    var preview = await activation.PreviewAsync(cancellationToken);
                    if (!apply)
                    {
                        output.WriteLine($"active={preview.AlreadyActive} available_in_this_release={preview.Available} patients={preview.Patients} " +
                                         $"quarantined={preview.Quarantined} open_review_cases={preview.OpenReviewCases}");
                        output.WriteLine(preview.Available
                            ? $"One-way. Plan fingerprint: {preview.Fingerprint}"
                            : "Phone-sharing activation is NOT AVAILABLE in this release (it needs a later approved release). Nothing was changed.");
                        return 0;
                    }

                    if (!preview.Available)
                    {
                        output.WriteLine("Refused: phone-sharing activation is not available in this release. Nothing was changed.");
                        return 2;
                    }

                    if (!options.TryGetValue("--actor", out var owner) || !options.TryGetValue("--plan", out var plan))
                    {
                        return Usage(output);
                    }

                    var ownerId = await findActiveStaffId(owner, StaffPermissions.AccountsManage, cancellationToken);
                    var result = ownerId is { } actorId
                        ? await activation.ApplyAsync(actorId, plan, cancellationToken)
                        : ActivationResult.ActorNotAllowed;
                    output.WriteLine($"Result: {result}.");
                    return result == ActivationResult.Activated ? 0 : 2;
                }

                case "rollback-check" when !apply:
                {
                    var conditions = await provider.GetRequiredService<ApplicationRollbackCheck>().CheckAsync(cancellationToken);
                    foreach (var condition in conditions)
                    {
                        output.WriteLine($"{(condition.Violations == 0 ? "OK  " : "FAIL")} {condition.Code} ({condition.Violations}): {condition.Description}");
                    }

                    var allowed = conditions.All(c => c.Violations == 0);
                    output.WriteLine(allowed
                        ? "Data conditions met. Also required (not checked here): application stopped, verified backup, target build with EDHR-002A enforcement."
                        : "Application rollback is NOT allowed: roll forward only.");
                    return allowed ? 0 : 2;
                }

                default:
                    return Usage(output);
            }
        }
        catch (Exception ex) when (ex is DatabaseNotConfiguredException or NpgsqlException || ex.InnerException is NpgsqlException)
        {
            // The exception type only: messages may contain connection details.
            output.WriteLine($"Database unavailable or not migrated ({ex.GetType().Name}). Nothing was changed.");
            return 3;
        }
    }

    private static int Usage(TextWriter output)
    {
        output.WriteLine("Usage: patients identity-report | open-review-cases [--apply --actor <username>] | " +
                         "phone-sharing [--apply --plan <fingerprint> --actor <owner>] | rollback-check");
        return 1;
    }
}
