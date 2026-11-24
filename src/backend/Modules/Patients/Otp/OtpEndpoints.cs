using System.Globalization;
using DentalClinic.Modules.Patients.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace DentalClinic.Modules.Patients.Otp;

public sealed record OtpSendRequest(string? Phone);

public sealed record OtpSendResponse(Guid ChallengeId, DateTime ExpiresAtUtc, int ResendAfterSeconds, int CodeLength);

public sealed record OtpVerifyRequest(Guid? ChallengeId, string? Code, string? FullName);

/// <summary>The bearer token for <c>POST /api/appointments</c>. Returned once; keep it in memory only.</summary>
public sealed record OtpVerifyResponse(string VerificationToken, DateTime ExpiresAtUtc);

/// <summary>
/// <c>POST /api/otp/send</c> and <c>POST /api/otp/verify</c>. Anonymous, rate limited per client (policy
/// <see cref="PatientsModule.OtpRateLimitPolicy"/>) and per phone (cooldown + hourly limit), small bodies only,
/// <c>Cache-Control: no-store</c>. Nothing here reveals whether a phone belongs to an existing patient: every
/// valid phone gets the same response shape.
/// </summary>
internal static class OtpEndpoints
{
    private const long MaxBodyBytes = 1024;

    public static void Map(IEndpointRouteBuilder api)
    {
        var otp = api.MapGroup("/otp")
            .WithTags("Patients")
            .RequireRateLimiting(PatientsModule.OtpRateLimitPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .AllowAnonymous();

        otp.MapPost("/send", SendAsync)
            .WithName("SendOtp")
            .Produces<OtpSendResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        otp.MapPost("/verify", VerifyAsync)
            .WithName("VerifyOtp")
            .Produces<OtpVerifyResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    internal static async Task<Results<Accepted<OtpSendResponse>, ProblemHttpResult>> SendAsync(
        OtpSendRequest? request, HttpContext http, OtpService otp, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!OtpService.IsValidPhone(request?.Phone))
        {
            return OtpProblems.InvalidPhone();
        }

        switch (await otp.SendAsync(request!.Phone!, cancellationToken))
        {
            case OtpSendResult.Accepted accepted:
                return TypedResults.Accepted((string?)null, new OtpSendResponse(
                    accepted.ChallengeId, accepted.ExpiresAtUtc, accepted.ResendAfterSeconds, OtpOptions.CodeLength));
            case OtpSendResult.TooSoon tooSoon:
                http.Response.Headers.RetryAfter = tooSoon.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                return OtpProblems.ResendTooSoon(tooSoon.RetryAfterSeconds);
            case OtpSendResult.LimitReached limit:
                http.Response.Headers.RetryAfter = limit.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                return OtpProblems.SendLimitReached(limit.RetryAfterSeconds);
            default:
                return OtpProblems.Unavailable();
        }
    }

    internal static async Task<Results<Ok<OtpVerifyResponse>, ProblemHttpResult>> VerifyAsync(
        OtpVerifyRequest? request, HttpContext http, OtpService otp, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var errors = Validate(request);
        if (errors.Count > 0)
        {
            return OtpProblems.InvalidRequest(errors);
        }

        return await otp.VerifyAsync(request!.ChallengeId!.Value, request.Code!, request.FullName!, cancellationToken) switch
        {
            OtpVerifyResult.Verified verified => TypedResults.Ok(new OtpVerifyResponse(verified.Token, verified.ExpiresAtUtc)),
            OtpVerifyResult.Incorrect incorrect => OtpProblems.CodeIncorrect(incorrect.AttemptsRemaining),
            OtpVerifyResult.ChallengeUnavailable => OtpProblems.ChallengeUnavailable(),
            _ => OtpProblems.Unavailable(),
        };
    }

    private static Dictionary<string, string[]> Validate(OtpVerifyRequest? request)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request?.ChallengeId is not { } id || id == Guid.Empty)
        {
            errors["challengeId"] = ["challengeId is required."];
        }

        if (request?.Code is not { Length: OtpOptions.CodeLength } code || !code.All(char.IsAsciiDigit))
        {
            errors["code"] = [$"code must be {OtpOptions.CodeLength} digits (0-9)."];
        }

        var name = request?.FullName?.Trim();
        if (name is null || name.Length < Patient.FullNameMinLength || name.Length > Patient.FullNameMaxLength || name.Any(char.IsControl))
        {
            errors["fullName"] = [$"fullName must be {Patient.FullNameMinLength}-{Patient.FullNameMaxLength} characters without control characters."];
        }

        return errors;
    }
}

/// <summary>RFC 9457 problems of the OTP endpoints, each with a stable <c>code</c> (DEC-013).</summary>
internal static class OtpProblems
{
    public static ProblemHttpResult InvalidPhone() =>
        Problem(StatusCodes.Status400BadRequest, "otp.invalid_phone", "Invalid phone number.",
            "The phone number must be in international E.164 format, for example +<country code><number>.");

    public static ProblemHttpResult InvalidRequest(Dictionary<string, string[]> errors) =>
        Problem(StatusCodes.Status400BadRequest, "otp.invalid_request", "Invalid verification request.",
            "One or more fields are missing or malformed.", new() { ["errors"] = errors });

    public static ProblemHttpResult ResendTooSoon(int retryAfter) =>
        Problem(StatusCodes.Status429TooManyRequests, "otp.resend_too_soon", "Please wait before requesting another code.",
            "A code was sent recently.", new() { ["retryAfterSeconds"] = retryAfter });

    public static ProblemHttpResult SendLimitReached(int retryAfter) =>
        Problem(StatusCodes.Status429TooManyRequests, "otp.send_limit_reached", "Too many codes requested.",
            "The hourly limit of verification codes was reached.", new() { ["retryAfterSeconds"] = retryAfter });

    public static ProblemHttpResult CodeIncorrect(int attemptsRemaining) =>
        Problem(StatusCodes.Status400BadRequest, "otp.code_incorrect", "Incorrect code.",
            "The verification code is not correct.", new() { ["attemptsRemaining"] = attemptsRemaining });

    public static ProblemHttpResult ChallengeUnavailable() =>
        Problem(StatusCodes.Status422UnprocessableEntity, "otp.challenge_unavailable", "Code no longer valid.",
            "This code expired, was already used or is locked. Request a new code.");

    public static ProblemHttpResult Unavailable() =>
        Problem(StatusCodes.Status503ServiceUnavailable, "otp.unavailable", "Phone verification is not available.",
            "Phone verification is not available right now.");

    private static ProblemHttpResult Problem(int status, string code, string title, string detail, Dictionary<string, object?>? extensions = null)
    {
        var all = new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code };
        foreach (var (key, value) in extensions ?? [])
        {
            all[key] = value;
        }

        return TypedResults.Problem(detail: detail, statusCode: status, title: title, extensions: all);
    }
}
