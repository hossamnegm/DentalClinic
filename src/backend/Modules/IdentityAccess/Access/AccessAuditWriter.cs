using System.Data.Common;
using System.Text.RegularExpressions;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.IdentityAccess.Domain;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DentalClinic.Modules.IdentityAccess.Access;

/// <summary>
/// IdentityAccess' implementation of <see cref="IAccessAudit"/> for HTTP staff requests (<c>actor_kind = staff</c>). One
/// INSERT into <c>identity_access.access_audit</c>; the table refuses UPDATE and DELETE (trigger). Entries are validated
/// here AND by database CHECK constraints, so free text can never be stored.
/// </summary>
internal sealed partial class AccessAuditWriter(NpgsqlDataSource dataSource, TimeProvider clock, ILogger<AccessAuditWriter> logger) : IAccessAudit
{
    private const string InsertSql =
        "INSERT INTO identity_access.access_audit " +
        "(id, occurred_at_utc, actor_kind, staff_account_id, session_id, permission, action, resource_type, resource_id, outcome, route, detail) " +
        "VALUES (@id, @at, @actor, @staff, @session, @permission, @action, @resource_type, @resource_id, @outcome, @route, @detail)";

    public async Task RecordAsync(AccessAuditEntry entry, DbTransaction transaction, CancellationToken cancellationToken)
    {
        Validate(entry);
        if (transaction is not NpgsqlTransaction { Connection: { } connection } npgsql)
        {
            throw new ArgumentException("An open PostgreSQL transaction of the same database is required.", nameof(transaction));
        }

        try
        {
            await using var command = Command(entry, connection, npgsql);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The caller's transaction is now unusable: it fails as a whole (nothing partial commits). The inner
            // PostgreSQL error is kept so deadlock retries of the caller still recognise 40P01.
            LogFailed(logger, entry.Action, ex.GetType().Name);
            throw new AccessAuditUnavailableException("The access audit could not be written.", ex);
        }
    }

    public async Task RecordCommittedAsync(AccessAuditEntry entry, CancellationToken cancellationToken)
    {
        Validate(entry);
        try
        {
            // Own connection, autocommit: the row is durable before the caller returns any data.
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var command = Command(entry, connection, null);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(logger, entry.Action, ex.GetType().Name);
            throw new AccessAuditUnavailableException("The access audit could not be written.", ex);
        }
    }

    private NpgsqlCommand Command(AccessAuditEntry entry, NpgsqlConnection connection, NpgsqlTransaction? transaction)
    {
        var command = new NpgsqlCommand(InsertSql, connection, transaction);
        command.Parameters.AddWithValue("id", Guid.CreateVersion7());
        command.Parameters.AddWithValue("at", clock.GetUtcNow().UtcDateTime);
        command.Parameters.AddWithValue("actor", AccessAuditRecord.StaffActor);
        command.Parameters.AddWithValue("staff", (object?)entry.StaffAccountId ?? DBNull.Value);
        command.Parameters.AddWithValue("session", (object?)entry.SessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("permission", (object?)entry.Permission ?? DBNull.Value);
        command.Parameters.AddWithValue("action", entry.Action);
        command.Parameters.AddWithValue("resource_type", (object?)entry.ResourceType ?? DBNull.Value);
        command.Parameters.AddWithValue("resource_id", (object?)entry.ResourceId ?? DBNull.Value);
        command.Parameters.AddWithValue("outcome", entry.Outcome);
        command.Parameters.AddWithValue("route", (object?)entry.Route ?? DBNull.Value);
        command.Parameters.AddWithValue("detail", (object?)entry.Detail ?? DBNull.Value);
        return command;
    }

    /// <summary>Programming errors (never user input) are refused before touching the database.</summary>
    internal static void Validate(AccessAuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.StaffAccountId is not { } staff || staff == Guid.Empty // HTTP entries always name the signed-in staff account
            || !AccessAuditActions.All.Contains(entry.Action)
            || entry.Outcome is not (AccessAuditOutcomes.Allowed or AccessAuditOutcomes.Denied)
            || (entry.Permission is not null && !StaffPermissions.All.Contains(entry.Permission))
            || (entry.Detail is not null && !DetailFormat().IsMatch(entry.Detail))
            || (entry.Route is not null && !RouteFormat().IsMatch(entry.Route)))
        {
            throw new ArgumentException("Invalid access audit entry.", nameof(entry));
        }
    }

    [GeneratedRegex("^[a-z0-9_.:-]{1,64}$")]
    private static partial Regex DetailFormat();

    [GeneratedRegex("^(GET|POST|PUT|DELETE|PATCH|CLI) [A-Za-z0-9/{}_.:-]{1,150}$")]
    private static partial Regex RouteFormat();

    [LoggerMessage(Level = LogLevel.Error, Message = "Access audit write failed for action {Action} ({ErrorType}); the request fails closed.")]
    private static partial void LogFailed(ILogger logger, string action, string errorType);
}
