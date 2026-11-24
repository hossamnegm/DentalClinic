using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Api.Tests;

/// <summary>
/// Pins the public API surface. Until admin authentication/authorization exists (DEC-007) the API must expose
/// no write endpoints at all, and until OTP + transactional booking exist there is no booking submission;
/// any new /api endpoint has to be added here deliberately.
/// </summary>
public sealed class ApiSurfaceTests
{
    [Fact]
    public void Api_exposes_only_the_read_only_catalog_and_availability_endpoints()
    {
        using var factory = new ApiFactory("Production");
        _ = factory.Server; // build the host

        var apiEndpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api", StringComparison.Ordinal) == true)
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"]).Select(m => $"{m} {e.RoutePattern.RawText}"))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(["GET /api/availability", "GET /api/doctors", "GET /api/services"], apiEndpoints);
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
