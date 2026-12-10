using System.Threading.RateLimiting;
using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Patients.Admin;
using DentalClinic.Modules.Patients.Contracts;
using DentalClinic.Modules.Patients.Identity;
using DentalClinic.Modules.Patients.Operations;
using DentalClinic.Modules.Patients.Otp;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Modules.Patients;

/// <summary>
/// Composition entry point for the Patients module (patient contact and verified identity).
/// MVP-004: OTP phone verification and verification proofs. Other modules use
/// <c>DentalClinic.Modules.Patients.Contracts</c> only. Requires the Notifications module (OTP transport) and the
/// host's rate limiter middleware.
/// </summary>
public static class PatientsModule
{
    public const string OtpRateLimitPolicy = "otp";

    public static IServiceCollection AddPatientsModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddModuleDbContext<PatientsDbContext>(PatientsDbContext.Schema);
        services.AddOptions<OtpOptions>().Bind(configuration.GetSection(OtpOptions.SectionName));
        services.AddOptions<OtpSecretOptions>().Bind(configuration.GetSection(OtpSecretOptions.SectionName));
        services.AddSingleton<OtpPolicyProvider>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<OtpService>();
        services.AddScoped<IPatientVerification, PatientVerification>();
        services.AddScoped<IPatientManagementVerification, PatientManagementVerification>(); // MVP-009 (DEC-022)
        services.AddScoped<IStaffPatientRegistry, StaffPatientRegistry>(); // MVP-010 (DEC-023)
        services.AddScoped<IPatientContactReader, PatientContactReader>();

        // EDHR-002B: identity resolution, grant authority and record checks.
        services.AddOptions<IdentityOptions>()
            .Bind(configuration.GetSection(IdentityOptions.SectionName))
            .Validate(o => o.ProvisionalAlertThreshold is >= 1 and <= 100, "Patients:Identity:ProvisionalAlertThreshold must be 1-100.")
            .ValidateOnStart();
        services.AddScoped<PublicIdentityResolver>();
        services.AddScoped<IPatientChannelAuthority, PatientChannelAuthority>();
        services.AddScoped<IPatientRecordGuard, PatientRecordGuard>();
        services.AddScoped<PatientAdminCommands>();
        services.TryAddSingleton<IPatientCommandObserver, NoOpPatientCommandObserver>();

        // EDHR-002C directory: per-staff search limit (technical safety default, configurable).
        services.AddOptions<DirectoryOptions>()
            .Bind(configuration.GetSection(DirectoryOptions.SectionName))
            .Validate(o => o.SearchesPerMinutePerStaff is >= 1 and <= 600, "Patients:Directory:SearchesPerMinutePerStaff must be 1-600.")
            .ValidateOnStart();
        services.AddSingleton<DirectorySearchLimiter>();

        // EDHR-002B owner-run commands. The activation gate is closed in this release; no configuration opens it.
        services.AddScoped<IdentityReview>();
        services.AddScoped<PhoneSharingActivation>();
        services.AddScoped<ApplicationRollbackCheck>();
        services.TryAddSingleton<IPhoneSharingActivationGate, ClosedPhoneSharingActivationGate>();

        // Per-client fixed window (all OTP endpoints together). Unconfigured policy = endpoints answer 503 anyway.
        services.AddRateLimiter(limiter => limiter.AddPolicy(OtpRateLimitPolicy, http =>
        {
            var policy = http.RequestServices.GetRequiredService<OtpPolicyProvider>().Current;
            var client = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            return policy is null
                ? RateLimitPartition.GetNoLimiter("unconfigured")
                : RateLimitPartition.GetFixedWindowLimiter($"otp:{client}", _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = policy.RequestsPerMinutePerClient,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                });
        }));

        return services;
    }

    /// <summary>EDHR-002B staff endpoints, mapped on the host's protected <c>/api/admin</c> group.</summary>
    public static IEndpointRouteBuilder MapPatientsAdminEndpoints(this IEndpointRouteBuilder admin)
    {
        PatientAdminEndpoints.Map(admin);
        return admin;
    }

    public static IEndpointRouteBuilder MapPatientsEndpoints(this IEndpointRouteBuilder api)
    {
        OtpEndpoints.Map(api); // POST /api/otp/send, /api/otp/verify, /api/otp/verify-management
        return api;
    }
}
