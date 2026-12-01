using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Clinic.Features.Admin;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Modules.Clinic.Features.Provisioning;

/// <summary>
/// Owner-run, offline clinic data provisioning (MVP-013). Invoked as
/// <c>dotnet run --project src/backend/DentalClinic.Api -- clinic provision [options]</c>: the host recognises the
/// <c>clinic</c> argument, runs the command against the configured database and exits WITHOUT starting the web server.
/// There is no HTTP endpoint, no startup seed and no automatic migration.
/// <list type="bullet">
/// <item>Without <c>--apply</c>: a dry run. Prints every planned change, every conflict and the plan fingerprint; writes nothing.</item>
/// <item><c>--apply --plan &lt;fingerprint&gt; --actor &lt;admin username&gt;</c>: commits exactly the previewed plan in one
/// transaction, attributed in <c>clinic.configuration_audit</c> to that active account, which must currently hold
/// <c>clinic.configure</c> (clinic_admin or owner role, EDHR-002A).</item>
/// <item><c>--adopt-doctor &lt;id&gt;</c>, <c>--adopt-service &lt;key&gt;=&lt;id&gt;</c> (repeatable): reuse rows created
/// earlier in the admin UI instead of creating new ones (ids kept). Never inferred from names.</item>
/// </list>
/// Exit codes: 0 dry run without conflicts, applied, or nothing to do; 1 usage error; 2 refused (conflicts, plan changed,
/// unknown actor, migrations missing), nothing written; 3 database busy or unreachable, nothing written.
/// </summary>
public static class ClinicCli
{
    public const string CommandName = "clinic";

    public static bool IsClinicCommand(string[] args) => args.Length > 0 && args[0] == CommandName;

    /// <param name="findActiveAdminId">Resolves the username of an ACTIVE account whose current roles grant
    /// <c>clinic.configure</c> (EDHR-002A) to its staff account id (IdentityAccess, wired by the host).</param>
    public static async Task<int> RunAsync(
        string[] args, IServiceProvider services, Func<string, CancellationToken, Task<Guid?>> findActiveAdminId, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(findActiveAdminId);
        ArgumentNullException.ThrowIfNull(output);
        if (Parse(args) is not { } request)
        {
            output.WriteLine(Usage);
            return 1;
        }

        await using var scope = services.CreateAsyncScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<ClinicProvisioner>();
        try
        {
            if (!request.Apply)
            {
                var plan = await provisioner.PreviewAsync(request.Options, cancellationToken);
                output.WriteLine("Clinic provisioning: DRY RUN. Nothing is written.");
                Print(plan, output);
                if (plan.Conflicts.Count > 0)
                {
                    output.WriteLine("Refused: resolve every conflict above, then run the dry run again.");
                    return 2;
                }

                if (plan.IsEmpty)
                {
                    output.WriteLine("The database already matches the approved profile. Nothing to apply.");
                    return 0;
                }

                output.WriteLine($"Plan fingerprint: {plan.Fingerprint}");
                output.WriteLine("To apply exactly this plan (same --adopt options):");
                output.WriteLine($"  dotnet run --project src/backend/DentalClinic.Api -- clinic provision --apply --plan {plan.Fingerprint} --actor <your admin username>{AdoptArguments(request.Options)}");
                return 0;
            }

            if (await findActiveAdminId(request.Actor!, cancellationToken) is not { } actorId)
            {
                output.WriteLine($"No active account with clinic.configure named '{request.Actor}'. Nothing was changed.");
                return 2;
            }

            var result = await provisioner.ApplyAsync(request.Options, actorId, request.Fingerprint!, cancellationToken);
            output.WriteLine("Clinic provisioning: APPLY.");
            if (result.Plan is { } applied)
            {
                Print(applied, output);
            }

            switch (result.Status)
            {
                case ProvisioningStatus.ActorNotAuthorized:
                    output.WriteLine($"No active account with clinic.configure named '{request.Actor}'. Nothing was changed.");
                    return 2;
                case ProvisioningStatus.Applied:
                    output.WriteLine($"Applied {result.Plan!.Changes.Count} change(s) in one transaction (plan {result.Plan.Fingerprint}), audited for '{request.Actor}'.");
                    return 0;
                case ProvisioningStatus.NothingToDo:
                    output.WriteLine("The database already matches the approved profile. Nothing was changed.");
                    return 0;
                case ProvisioningStatus.Refused:
                    output.WriteLine("Refused: conflicts were found. Nothing was changed.");
                    return 2;
                case ProvisioningStatus.PlanChanged:
                    output.WriteLine($"Refused: the data changed since the dry run (expected plan {request.Fingerprint}, now {result.Plan?.Fingerprint ?? "unknown"}). " +
                                     "Nothing was changed. Run the dry run again and review the new plan.");
                    return 2;
                default:
                    output.WriteLine("The database is busy (a lock could not be obtained in time). Nothing was changed. Try again.");
                    return 3;
            }
        }
        catch (Exception ex) when (ClinicAdminRunner.FindPostgres(ex) is { SqlState: PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn })
        {
            output.WriteLine("The Clinic migrations are not applied to this database (provisioning_key or a table is missing). Apply every migration first. Nothing was changed.");
            return 2;
        }
        catch (Exception ex) when (ex is DatabaseNotConfiguredException || (ex is NpgsqlException && ClinicAdminRunner.FindPostgres(ex) is null))
        {
            output.WriteLine("The database cannot be reached (check ConnectionStrings__DentalClinic). Nothing was changed.");
            return 3;
        }
    }

    private static void Print(ProvisioningPlan plan, TextWriter output)
    {
        output.WriteLine($"Approved profile: docs/CLINIC_PROFILE.md ({ApprovedClinicProfile.Doctor.Key}, {ApprovedClinicProfile.Services.Count} services, {ApprovedClinicProfile.WorkingHours.Count} weekly windows).");
        output.WriteLine(plan.Policy is { } p
            ? $"Booking policy (read-only): {p.TimeZoneId}, grid {p.SlotIncrementMinutes} min, notice {p.MinimumLeadTimeMinutes} min, horizon {p.MaximumDaysAhead} days (version {p.Version})."
            : "Booking policy (read-only): NOT CONFIGURED.");
        Section(output, $"Planned changes ({plan.Changes.Count})", plan.Changes, "+");
        Section(output, $"Conflicts ({plan.Conflicts.Count}); nothing is applied while any remain", plan.Conflicts, "!");
        Section(output, "Notes", plan.Notes, "-");
        if (plan.Policy is { } policy)
        {
            Section(output, "Slot fit per working window (occupancy = duration + buffer, must end by closing)", [.. ClinicProvisioner.FitSummary(policy.SlotIncrementMinutes)], " ");
        }
    }

    private static void Section(TextWriter output, string title, IReadOnlyCollection<string> lines, string marker)
    {
        if (lines.Count == 0)
        {
            return;
        }

        output.WriteLine($"{title}:");
        foreach (var line in lines)
        {
            output.WriteLine($"  {marker} {line}");
        }
    }

    private static string AdoptArguments(ProvisioningOptions options) =>
        (options.AdoptDoctorId is { } d ? $" --adopt-doctor {d}" : string.Empty)
        + string.Concat(options.AdoptServiceIds.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $" --adopt-service {a.Key}={a.Value}"));

    private sealed record Request(bool Apply, string? Fingerprint, string? Actor, ProvisioningOptions Options);

    private static Request? Parse(string[] args)
    {
        if (args.Length < 2 || args[1] != "provision")
        {
            return null;
        }

        bool apply = false;
        string? fingerprint = null, actor = null;
        Guid? adoptDoctor = null;
        var adoptServices = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var known = ApprovedClinicProfile.Services.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--apply" when !apply:
                    apply = true;
                    continue;
                case "--plan" when fingerprint is null && value is { Length: 16 } && value.All(Uri.IsHexDigit):
                    fingerprint = value.ToLowerInvariant();
                    break;
                case "--actor" when actor is null && !string.IsNullOrWhiteSpace(value):
                    actor = value;
                    break;
                case "--adopt-doctor" when adoptDoctor is null && Guid.TryParse(value, out var doctorId):
                    adoptDoctor = doctorId;
                    break;
                case "--adopt-service" when value?.Split('=', 2) is [var key, var id] && known.Contains(key) && Guid.TryParse(id, out var serviceId) && adoptServices.TryAdd(key, serviceId):
                    break;
                default:
                    return null;
            }

            i++; // consumed the option's value
        }

        return apply == (fingerprint is not null && actor is not null) && (apply || (fingerprint is null && actor is null))
            ? new Request(apply, fingerprint, actor, new ProvisioningOptions(adoptDoctor, adoptServices))
            : null;
    }

    private static readonly string Usage =
        "Usage: clinic provision                                              (dry run: prints the plan and its fingerprint; writes nothing)\n" +
        "       clinic provision --apply --plan <fingerprint> --actor <admin username>\n" +
        "Options for rows created earlier in the admin UI (ids kept; never guessed from names):\n" +
        "       --adopt-doctor <doctor id>\n" +
        "       --adopt-service <key>=<service id>   (repeatable) keys: " + string.Join(", ", ApprovedClinicProfile.Services.Select(s => s.Key)) + "\n" +
        "Run the dry run first, review it, then apply with the fingerprint it printed. See docs/CLINIC_PROFILE.md (runbook).";
}
