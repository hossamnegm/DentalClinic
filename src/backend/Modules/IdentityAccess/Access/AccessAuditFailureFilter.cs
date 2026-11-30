using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.AspNetCore.Http;

namespace DentalClinic.Modules.IdentityAccess.Access;

/// <summary>
/// Admin-group endpoint filter: a required access audit that could not be written (anywhere in the handler, including
/// inside a mutation transaction, which then rolled back) becomes the stable <c>503 audit.unavailable</c> problem, with
/// no protected data and nothing committed by that transaction.
/// </summary>
internal sealed class AccessAuditFailureFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (Exception ex) when (Find(ex) is not null)
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return TypedResults.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable, title: "Audit unavailable.",
                detail: "The request could not be recorded in the access audit, so it was not processed. Please try again.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = AccessAuditUnavailableException.ProblemCode });
        }
    }

    private static AccessAuditUnavailableException? Find(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is AccessAuditUnavailableException audit)
            {
                return audit;
            }
        }

        return null;
    }
}
