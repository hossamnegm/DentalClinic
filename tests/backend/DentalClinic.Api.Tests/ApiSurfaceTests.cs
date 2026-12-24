using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Api.Tests;

/// <summary>
/// Pins the API surface. There is no catalog write endpoint and no public patient search or booking lookup. The only
/// public writes are the patient OTP endpoints and the verified, idempotent booking command (MVP-004). The admin API
/// (MVP-005/006) is authentication, appointment reads and the staff status/cancel/reschedule commands (DEC-019): no
/// catalog or schedule mutation, no public registration, no role assignment. EDHR-002C (Issue #47) adds the staff patient
/// directory (search by POST body, registration, profile, relationships, archive, merge) and batched patient summaries.
/// Any new endpoint has to be added here deliberately.
/// </summary>
public sealed class ApiSurfaceTests
{
    [Fact]
    public void Api_exposes_only_the_catalog_availability_otp_booking_and_read_only_admin_endpoints()
    {
        using var factory = new ApiFactory("Production");
        _ = factory.Server; // build the host

        var apiEndpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api", StringComparison.Ordinal) == true)
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"]).Select(m => $"{m} {e.RoutePattern.RawText}"))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
            [
                "DELETE /api/admin/doctors/{id}/closures/{closureId}",
                "DELETE /api/admin/doctors/{id}/services/{serviceId}",
                "DELETE /api/admin/doctors/{id}/working-hours/{hoursId}",
                "GET /api/admin/appointments",
                "GET /api/admin/appointments/immediate-slots",
                "GET /api/admin/appointments/{reference}",
                "GET /api/admin/appointments/{reference}/reschedule-options",
                "GET /api/admin/audit/access",
                "GET /api/admin/auth/csrf",
                "GET /api/admin/auth/me",
                "GET /api/admin/booking-settings",
                "GET /api/admin/calendar/blocks",
                "GET /api/admin/doctors",
                "GET /api/admin/doctors/{id}/schedule",
                "GET /api/admin/patients/recent",
                "GET /api/admin/patients/review-cases",
                "GET /api/admin/patients/{patientId:guid}",
                "GET /api/admin/patients/{patientId:guid}/identity-verifications",
                "GET /api/admin/patients/{patientId:guid}/name-revisions",
                "GET /api/admin/patients/{patientId:guid}/profile",
                "GET /api/admin/patients/{patientId:guid}/revisions",
                "GET /api/admin/reports/appointments",
                "GET /api/admin/services",
                "GET /api/availability",
                "GET /api/booking/capabilities",
                "GET /api/doctors",
                "GET /api/services",
                "POST /api/admin/appointments",
                "POST /api/admin/appointments/patient-summaries",
                "POST /api/admin/appointments/{reference}/cancel",
                "POST /api/admin/appointments/{reference}/reschedule",
                "POST /api/admin/appointments/{reference}/status",
                "POST /api/admin/appointments/{reference}/subject",
                "POST /api/admin/auth/login",
                "POST /api/admin/auth/logout",
                "POST /api/admin/calendar/blocks",
                "POST /api/admin/calendar/blocks/{id}/release",
                "POST /api/admin/doctors",
                "POST /api/admin/doctors/{id}/activate",
                "POST /api/admin/doctors/{id}/closures",
                "POST /api/admin/doctors/{id}/deactivate",
                "POST /api/admin/doctors/{id}/working-hours",
                "POST /api/admin/patients/",
                "POST /api/admin/patients/lookup",
                "POST /api/admin/patients/merge-preview",
                "POST /api/admin/patients/merges",
                "POST /api/admin/patients/merges/{mergeId:guid}/reversal",
                "POST /api/admin/patients/phone-reassignment",
                "POST /api/admin/patients/review-cases/{caseId:guid}/resolution",
                "POST /api/admin/patients/search",
                "POST /api/admin/patients/{patientId:guid}/archive",
                "POST /api/admin/patients/{patientId:guid}/contacts",
                "POST /api/admin/patients/{patientId:guid}/contacts/{contactId:guid}/end",
                "POST /api/admin/patients/{patientId:guid}/identity-verification",
                "POST /api/admin/patients/{patientId:guid}/identity-verification/correction",
                "POST /api/admin/patients/{patientId:guid}/identity-verification/rejection",
                "POST /api/admin/patients/{patientId:guid}/identity-verification/revocation",
                "POST /api/admin/patients/{patientId:guid}/name-correction",
                "POST /api/admin/patients/{patientId:guid}/phone-change",
                "POST /api/admin/patients/{patientId:guid}/phone-revocation",
                "POST /api/admin/patients/{patientId:guid}/quarantine",
                "POST /api/admin/patients/{patientId:guid}/reactivate",
                "POST /api/admin/patients/{patientId:guid}/relationships",
                "POST /api/admin/patients/{patientId:guid}/relationships/{relationshipId:guid}/end",
                "POST /api/admin/services",
                "POST /api/admin/services/{id}/activate",
                "POST /api/admin/services/{id}/deactivate",
                "POST /api/appointments",
                "POST /api/manage-booking/cancel",
                "POST /api/manage-booking/lookup",
                "POST /api/otp/send",
                "POST /api/otp/verify",
                "POST /api/otp/verify-management",
                "PUT /api/admin/booking-settings",
                "PUT /api/admin/doctors/{id}",
                "PUT /api/admin/doctors/{id}/closures/{closureId}",
                "PUT /api/admin/doctors/{id}/services/{serviceId}",
                "PUT /api/admin/doctors/{id}/working-hours/{hoursId}",
                "PUT /api/admin/patients/{patientId:guid}/demographics",
                "PUT /api/admin/services/{id}",
            ],
            apiEndpoints);

        // The development OTP inbox is never mapped outside Development (+ opt-in).
        Assert.DoesNotContain(
            factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            e => e.RoutePattern.RawText?.StartsWith("/dev", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData("POST", "/api/doctors")]
    [InlineData("PUT", "/api/doctors")]
    [InlineData("DELETE", "/api/doctors")]
    [InlineData("POST", "/api/services")]
    [InlineData("PATCH", "/api/services")]
    [InlineData("DELETE", "/api/services")]
    public async Task Write_methods_on_catalog_routes_are_not_allowed(string method, string path)
    {
        await using var factory = new ApiFactory("Production");
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }
}
