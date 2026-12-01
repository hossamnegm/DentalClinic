using DentalClinic.Api.Health;
using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Booking;
using DentalClinic.Modules.Clinic;
using DentalClinic.Modules.Clinic.Features.Provisioning;
using DentalClinic.Modules.IdentityAccess;
using DentalClinic.Modules.IdentityAccess.Access;
using DentalClinic.Modules.IdentityAccess.Auth;
using DentalClinic.Modules.IdentityAccess.Cli;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Notifications;
using DentalClinic.Modules.Patients;
using DentalClinic.Modules.Patients.Operations;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// Cross-cutting HTTP concerns.
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHealthChecks().AddLivenessCheck();

// Rate limiting (built into ASP.NET Core). Modules add named policies; rejections are RFC 9457 problems.
// Partitions use the connection's remote IP: behind a reverse proxy, configure forwarded headers first.
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        await TypedResults.Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: "Too many requests.",
                detail: "Too many requests from this client. Please wait and try again.",
                extensions: new Dictionary<string, object?> { ["code"] = "rate_limit.exceeded" })
            .ExecuteAsync(context.HttpContext);
    };
});

// Persistence: one shared PostgreSQL data source; each module registers its own DbContext.
builder.Services.AddDentalClinicPostgres(builder.Configuration);

// Modules (see src/backend/README.md for boundary rules).
builder.Services
    .AddClinicModule(builder.Configuration)
    .AddBookingModule(builder.Configuration)
    .AddPatientsModule(builder.Configuration)
    .AddNotificationsModule(builder.Configuration, builder.Environment)
    .AddIdentityAccessModule(builder.Configuration);

var app = builder.Build();

// Owner-run, offline admin commands (`dotnet run --project src/backend/DentalClinic.Api -- admin provision ...`):
// they use the configured database and exit WITHOUT starting the web server or any hosted service. See the
// IdentityAccess README. There is no HTTP endpoint for account provisioning.
if (AdminCli.IsAdminCommand(args))
{
    return await AdminCli.RunAsync(args, app.Services, new ConsoleSecretReader(), Console.Out, CancellationToken.None);
}

// Owner-run, offline clinic data provisioning (`... -- clinic provision`, MVP-013): dry run by default, explicit
// `--apply --plan <fingerprint> --actor <admin>`; exits without starting the web server. No endpoint, no startup seed.
// See docs/CLINIC_PROFILE.md.
if (ClinicCli.IsClinicCommand(args))
{
    Console.OutputEncoding = System.Text.Encoding.UTF8; // Arabic names in the plan
    // EDHR-002A: the actor must be an ACTIVE account whose current roles grant clinic.configure (not a legacy role check).
    return await ClinicCli.RunAsync(
        args, app.Services,
        (username, ct) => AdminCli.FindActiveStaffWithPermissionAsync(app.Services, username, StaffPermissions.ClinicConfigure, ct),
        Console.Out, CancellationToken.None);
}

// Owner-run, offline identity commands (`... -- patients identity-report|open-review-cases|phone-sharing|rollback-check`,
// EDHR-002B): previews by default; phone-sharing activation is unavailable in this release. No endpoint, no startup run.
if (PatientsCli.IsPatientsCommand(args))
{
    return await PatientsCli.RunAsync(
        args, app.Services,
        (username, permission, ct) => AdminCli.FindActiveStaffWithPermissionAsync(app.Services, username, permission, ct),
        Console.Out, CancellationToken.None);
}

// Unhandled exceptions and bare error status codes (404, 405, ...) become RFC 9457 problem+json
// responses. Exception details are never written to the response body.
app.UseExceptionHandler();
app.UseStatusCodePages();

if (!app.Environment.IsDevelopment())
{
    // HTTPS outside local development. Behind a TLS-terminating proxy, configure forwarded headers first (README).
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseAuthentication();
app.UseAdminRequestProtection(); // /api/admin: no-store, same-origin + antiforgery on every state-changing request
app.UseAuthorization();
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi(); // GET /openapi/v1.json — development only.
}

app.MapHealthEndpoints();

// LOCAL DEVELOPMENT ONLY test OTP inbox (Development + explicit opt-in + loopback); never mapped otherwise.
app.MapNotificationsDevelopmentEndpoints(app.Configuration, app.Environment);

var api = app.MapGroup("/api");
api.MapClinicEndpoints()
   .MapBookingEndpoints()
   .MapPatientsEndpoints()
   .MapNotificationsEndpoints()
   .MapIdentityAccessEndpoints();

// Private staff API: DEFAULT-DENY (EDHR-002A). Every endpoint mapped here must declare exactly one StaffEndpointAccess:
// one permission, an authenticated-session exception (me, logout) or an anonymous exception (csrf, login only). The
// group policy evaluates it against the CURRENT database roles; an undeclared endpoint is denied, and the host refuses
// to start while one exists. Tests enumerate this group to enforce it.
var admin = api.MapGroup("/admin").RequireStaffEndpointAccess();
admin.MapIdentityAccessAdminEndpoints()
     .MapBookingAdminEndpoints()
     .MapClinicAdminEndpoints()
     .MapPatientsAdminEndpoints();
StaffEndpointAccessValidation.EnsureValid(app);

await app.RunAsync();
return 0;

/// <summary>Entry point; public so integration tests can host the app with WebApplicationFactory.</summary>
public partial class Program;
