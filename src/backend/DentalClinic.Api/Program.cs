using DentalClinic.Api.Health;
using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Booking;
using DentalClinic.Modules.Clinic;
using DentalClinic.Modules.IdentityAccess;
using DentalClinic.Modules.Notifications;
using DentalClinic.Modules.Patients;

var builder = WebApplication.CreateBuilder(args);

// Cross-cutting HTTP concerns.
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHealthChecks().AddLivenessCheck();

// Persistence: one shared PostgreSQL data source; each module registers its own DbContext.
builder.Services.AddDentalClinicPostgres(builder.Configuration);

// Modules (see src/backend/README.md for boundary rules).
builder.Services
    .AddClinicModule(builder.Configuration)
    .AddBookingModule(builder.Configuration)
    .AddPatientsModule(builder.Configuration)
    .AddNotificationsModule(builder.Configuration)
    .AddIdentityAccessModule(builder.Configuration);

var app = builder.Build();

// Unhandled exceptions and bare error status codes (404, 405, ...) become RFC 9457 problem+json
// responses. Exception details are never written to the response body.
app.UseExceptionHandler();
app.UseStatusCodePages();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi(); // GET /openapi/v1.json — development only.
}

app.MapHealthEndpoints();

var api = app.MapGroup("/api");
api.MapClinicEndpoints()
   .MapBookingEndpoints()
   .MapPatientsEndpoints()
   .MapNotificationsEndpoints()
   .MapIdentityAccessEndpoints();

app.Run();

/// <summary>Entry point; public so integration tests can host the app with WebApplicationFactory.</summary>
public partial class Program;
