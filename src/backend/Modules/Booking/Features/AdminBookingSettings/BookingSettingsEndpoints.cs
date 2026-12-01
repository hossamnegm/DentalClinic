using System.Security.Claims;
using System.Text.Json;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace DentalClinic.Modules.Booking.Features.AdminBookingSettings;

public sealed record BookingSettingRange(int Min, int Max);

/// <summary>Server bounds, so the admin form validates exactly like the server.</summary>
public sealed record BookingSettingsLimits(BookingSettingRange SlotIncrementMinutes, BookingSettingRange MinimumLeadTimeMinutes, BookingSettingRange MaximumDaysAhead);

/// <summary>
/// The persisted clinic booking policy. <paramref name="TimeZoneId"/> is read-only. <paramref name="UpdatedByStaffId"/>
/// is null for the owner-approved migration baseline (version 1).
/// </summary>
public sealed record BookingSettingsResponse(
    string TimeZoneId,
    int SlotIncrementMinutes,
    int MinimumLeadTimeMinutes,
    int MaximumDaysAhead,
    int Version,
    DateTime UpdatedAtUtc,
    Guid? UpdatedByStaffId,
    BookingSettingsLimits Limits);

/// <param name="Changed">False when the submitted values equal the stored ones (no new version, no audit entry).</param>
public sealed record BookingSettingsSaveResponse(bool Changed, BookingSettingsResponse Settings);

/// <summary>
/// MVP-012 (DEC-024) on the host's protected <c>/api/admin</c> group: <c>clinic_admin</c>, same-origin + antiforgery
/// on the PUT, <c>no-store</c> (all inherited).
/// <list type="bullet">
/// <item><c>GET /api/admin/booking-settings</c>: the persisted policy, its version and last-update metadata.</item>
/// <item><c>PUT /api/admin/booking-settings</c>: body EXACTLY <c>{slotIncrementMinutes, minimumLeadTimeMinutes,
///   maximumDaysAhead, expectedVersion}</c> (integers; no other, missing or duplicate member; ≤ 1 KB). 200 with
///   <see cref="BookingSettingsSaveResponse"/>; <c>400 admin.invalid_booking_settings</c>;
///   <c>412 admin.booking_settings_version_mismatch</c>; <c>503 admin.booking_settings_unavailable</c>.</item>
/// </list>
/// The actor is the authenticated staff account (never a request field); the time zone cannot be changed here.
/// </summary>
internal static partial class BookingSettingsEndpoints
{
    public const string InvalidCode = "admin.invalid_booking_settings";
    public const string VersionMismatchCode = "admin.booking_settings_version_mismatch";
    public const string UnavailableCode = "admin.booking_settings_unavailable";
    internal const long MaxBodyBytes = 1024;

    private static readonly string[] Members = ["slotIncrementMinutes", "minimumLeadTimeMinutes", "maximumDaysAhead", "expectedVersion"];

    internal static readonly BookingSettingsLimits Limits = new(
        new BookingSettingRange(BookingPolicyLimits.MinSlotIncrementMinutes, BookingPolicyLimits.MaxSlotIncrementMinutes),
        new BookingSettingRange(BookingPolicyLimits.MinLeadTimeMinutes, BookingPolicyLimits.MaxLeadTimeMinutes),
        new BookingSettingRange(BookingPolicyLimits.MinDaysAhead, BookingPolicyLimits.MaxDaysAhead));

    public static void Map(IEndpointRouteBuilder admin)
    {
        admin.MapGet("/booking-settings", GetAsync).WithTags("Admin booking settings").WithName("GetBookingSettings")
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.BookingConfigure));
        admin.MapPut("/booking-settings", PutAsync).WithTags("Admin booking settings").WithName("UpdateBookingSettings")
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.BookingConfigure));
    }

    internal static async Task<IResult> GetAsync(BookingPolicyStore store, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        try
        {
            var row = await store.ReadAsync(cancellationToken);
            return row is not null && BookingPolicyStore.Validate(row).IsConfigured ? TypedResults.Ok(ToResponse(row)) : Unavailable();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && BookingPolicyStore.IsUnavailable(ex))
        {
            LogReadFailed(loggers.CreateLogger(typeof(BookingSettingsEndpoints)), ex.GetType().Name);
            return Unavailable();
        }
    }

    internal static async Task<IResult> PutAsync(HttpContext http, BookingSettingsHandler handler, IAccessAudit audit, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var staffAccountId) || staffAccountId == Guid.Empty)
        {
            return TypedResults.Problem(detail: "Sign in to the admin portal to continue.", statusCode: StatusCodes.Status401Unauthorized,
                title: "Sign-in required.", extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "auth.unauthenticated" });
        }

        JsonDocument body;
        try
        {
            if (!http.Request.HasJsonContentType())
            {
                return Invalid(new() { ["body"] = ["The body must be application/json."] });
            }

            if (http.Request.ContentLength > MaxBodyBytes || await ReadBoundedAsync(http.Request.Body, cancellationToken) is not { } bytes)
            {
                return Invalid(new() { ["body"] = [$"The body must not exceed {MaxBodyBytes} bytes."] }, StatusCodes.Status413PayloadTooLarge);
            }

            body = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
        }
        catch (JsonException)
        {
            return Invalid(new() { ["body"] = ["The body is not valid JSON."] });
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Invalid(new() { ["body"] = [$"The body must not exceed {MaxBodyBytes} bytes."] }, StatusCodes.Status413PayloadTooLarge);
        }

        using (body)
        {
            if (Parse(body.RootElement, out var errors) is not { } values)
            {
                return Invalid(errors);
            }

            var access = StaffAccessResults.Current(http);
            var outcome = await handler.SaveAsync(
                new BookingSettingsCommand(staffAccountId, values.Slot, values.Lead, values.Days, values.ExpectedVersion) { SessionId = access.SessionId },
                cancellationToken);
            if (outcome is BookingSettingsOutcome.Forbidden)
            {
                // Access was removed while the request was in flight (revalidated inside the transaction).
                return await StaffAccessResults.ForbiddenAsync(http, audit, access, StaffPermissions.BookingConfigure, AccessAuditActions.Request,
                    null, null, cancellationToken);
            }

            return outcome switch
            {
                BookingSettingsOutcome.Saved saved => TypedResults.Ok(new BookingSettingsSaveResponse(saved.Changed, ToResponse(saved.Settings))),
                BookingSettingsOutcome.VersionMismatch => Problem(StatusCodes.Status412PreconditionFailed, VersionMismatchCode, "Booking settings changed.",
                    "Someone saved the booking settings after you loaded them. Reload them, review the current values and save again."),
                BookingSettingsOutcome.Unavailable => Unavailable(),
                _ => throw new InvalidOperationException("Unknown booking settings outcome."),
            };
        }
    }

    /// <summary>The body, or null once it exceeds <see cref="MaxBodyBytes"/> (enforced here, whatever the server limit).</summary>
    private static async Task<byte[]?> ReadBoundedAsync(Stream body, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[512];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private readonly record struct Values(int Slot, int Lead, int Days, int ExpectedVersion);

    /// <summary>Strict: an object with exactly the four integer members (camelCase), each in bounds. No values are echoed.</summary>
    private static Values? Parse(JsonElement root, out Dictionary<string, string[]> errorsOut)
    {
        var errors = errorsOut = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object)
        {
            errors["body"] = ["The body must be a JSON object."];
            return null;
        }

        var seen = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!Members.Contains(property.Name, StringComparer.Ordinal))
            {
                errors[property.Name.Length <= 64 ? property.Name : "body"] = ["Unknown field: only slotIncrementMinutes, minimumLeadTimeMinutes, maximumDaysAhead and expectedVersion are accepted."];
            }
            else if (!seen.TryAdd(property.Name, property.Value))
            {
                errors[property.Name] = ["The field appears more than once."];
            }
        }

        int Read(string name, int min, int max, string rule)
        {
            if (!seen.TryGetValue(name, out var value))
            {
                errors[name] = [$"{name} is required ({rule})."];
                return 0;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < min || number > max)
            {
                errors[name] = [$"{name} must be a whole number: {rule}."];
                return 0;
            }

            return number;
        }

        var slot = Read(Members[0], BookingPolicyLimits.MinSlotIncrementMinutes, BookingPolicyLimits.MaxSlotIncrementMinutes,
            $"{BookingPolicyLimits.MinSlotIncrementMinutes}-{BookingPolicyLimits.MaxSlotIncrementMinutes} minutes");
        var lead = Read(Members[1], BookingPolicyLimits.MinLeadTimeMinutes, BookingPolicyLimits.MaxLeadTimeMinutes,
            $"{BookingPolicyLimits.MinLeadTimeMinutes}-{BookingPolicyLimits.MaxLeadTimeMinutes} minutes");
        var days = Read(Members[2], BookingPolicyLimits.MinDaysAhead, BookingPolicyLimits.MaxDaysAhead,
            $"{BookingPolicyLimits.MinDaysAhead}-{BookingPolicyLimits.MaxDaysAhead} days");
        var version = Read(Members[3], 1, int.MaxValue, "the version you last loaded, 1 or more");
        return errors.Count == 0 ? new Values(slot, lead, days, version) : null;
    }

    internal static BookingSettingsResponse ToResponse(BookingPolicySettings row) =>
        new(row.TimeZoneId, row.SlotIncrementMinutes, row.MinimumLeadTimeMinutes, row.MaximumDaysAhead, row.Version,
            DateTime.SpecifyKind(row.UpdatedAtUtc, DateTimeKind.Utc), row.UpdatedByStaffId, Limits);

    private static IResult Invalid(Dictionary<string, string[]> errors, int status = StatusCodes.Status400BadRequest) =>
        TypedResults.Problem(detail: "One or more fields are missing, unknown or out of range.", statusCode: status,
            title: "Invalid booking settings.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = InvalidCode, ["errors"] = errors });

    private static IResult Unavailable() =>
        Problem(StatusCodes.Status503ServiceUnavailable, UnavailableCode, "Booking settings unavailable.",
            "The booking settings cannot be read or saved right now. Try again shortly.");

    private static IResult Problem(int status, string code, string title, string detail) =>
        TypedResults.Problem(detail: detail, statusCode: status, title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    [LoggerMessage(Level = LogLevel.Warning, Message = "The booking policy could not be read ({ExceptionType}).")]
    private static partial void LogReadFailed(ILogger logger, string exceptionType);
}
