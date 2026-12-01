using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DentalClinic.Modules.Notifications.Contracts;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Identity;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DentalClinic.Modules.Patients.Otp;

internal abstract record OtpSendResult
{
    public sealed record Accepted(Guid ChallengeId, DateTime ExpiresAtUtc, int ResendAfterSeconds) : OtpSendResult;

    public sealed record TooSoon(int RetryAfterSeconds) : OtpSendResult;

    public sealed record LimitReached(int RetryAfterSeconds) : OtpSendResult;

    public sealed record Unavailable : OtpSendResult;
}

internal abstract record OtpVerifyResult
{
    public sealed record Verified(string Token, DateTime ExpiresAtUtc) : OtpVerifyResult;

    public sealed record Incorrect(int AttemptsRemaining) : OtpVerifyResult;

    /// <summary>Unknown, expired, already used or locked challenge: the user must request a new code.</summary>
    public sealed record ChallengeUnavailable : OtpVerifyResult;

    public sealed record Unavailable : OtpVerifyResult;
}

/// <summary>
/// OTP issuing and verification. Security properties:
/// <list type="bullet">
/// <item>codes come from <see cref="RandomNumberGenerator"/>; only an HMAC-SHA256 keyed by a server-side secret
///   (<see cref="OtpSecretOptions"/>, never in the database or Git) is stored, so a database copy alone cannot be
///   used to test guesses;</item>
/// <item>comparison is constant-time (<see cref="CryptographicOperations.FixedTimeEquals"/>);</item>
/// <item>cooldown and hourly limits are checked under a per-phone transaction advisory lock, so concurrent sends
///   for one phone cannot both pass;</item>
/// <item>verification locks the challenge row (<c>FOR UPDATE</c>), so attempts are counted exactly and a challenge
///   yields at most one proof (also a unique index);</item>
/// <item>the record is chosen by <see cref="PublicIdentityResolver"/> under the per-phone lock (never renamed):
///   concurrent verifications of one phone and name produce at most one record;</item>
/// <item>proof tokens are 256 random bits, returned once, stored as SHA-256 only;</item>
/// <item>no code, token or phone number is ever logged (challenge ids only).</item>
/// </list>
/// </summary>
internal sealed partial class OtpService(
    PatientsDbContext db,
    OtpPolicyProvider policies,
    IOtpSender sender,
    PublicIdentityResolver resolver,
    TimeProvider clock,
    ILogger<OtpService> logger)
{
    public static bool IsValidPhone(string? phone) => phone is not null && E164().IsMatch(phone);

    public async Task<OtpSendResult> SendAsync(string phoneE164, CancellationToken cancellationToken)
    {
        if (policies.Current is not { } policy || !sender.IsConfigured)
        {
            return new OtpSendResult.Unavailable();
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var challengeId = Guid.CreateVersion7();
        var salt = RandomNumberGenerator.GetBytes(16);
        var keyId = policy.KeyRing.CurrentKeyId;
        var challenge = new OtpChallenge(
            challengeId, phoneE164, keyId, salt, policy.KeyRing.Mac(keyId, salt, challengeId, code)!, now, now + policy.CodeLifetime, policy.MaxAttempts);

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            // Serialize all sends for this phone until commit: the checks below cannot race.
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"otp:" + phoneE164}, 0))", cancellationToken);

            var hourAgo = now.AddHours(-1);
            var recent = await db.OtpChallenges
                .Where(c => c.PhoneE164 == phoneE164 && c.CreatedAtUtc > hourAgo)
                .Select(c => c.CreatedAtUtc)
                .OrderBy(t => t)
                .ToListAsync(cancellationToken);

            if (recent.Count > 0 && recent[^1] + policy.ResendCooldown > now)
            {
                return new OtpSendResult.TooSoon(Seconds(recent[^1] + policy.ResendCooldown - now));
            }

            if (recent.Count >= policy.MaxSendsPerPhonePerHour)
            {
                return new OtpSendResult.LimitReached(Seconds(recent[0].AddHours(1) - now));
            }

            db.OtpChallenges.Add(challenge);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        try
        {
            await sender.SendAsync(new OtpMessage(challengeId, phoneE164, code, challenge.ExpiresAtUtc), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The challenge stays (it counts toward limits) but can never be verified without the code.
            LogSendFailed(logger, challengeId, ex.GetType().Name);
            return new OtpSendResult.Unavailable();
        }

        LogIssued(logger, challengeId);
        return new OtpSendResult.Accepted(challengeId, challenge.ExpiresAtUtc, (int)policy.ResendCooldown.TotalSeconds);
    }

    public Task<OtpVerifyResult> VerifyAsync(Guid challengeId, string code, string fullName, CancellationToken cancellationToken) =>
        VerifyAsync(challengeId, code, async (challenge, policy, now) =>
        {
            var patientId = await resolver.ResolveAsync(challenge.PhoneE164, fullName.Trim(), now, cancellationToken);
            var token = Base64Url(RandomNumberGenerator.GetBytes(32));
            var proof = new VerificationProof(Guid.CreateVersion7(), HashToken(token), patientId, challenge.Id, now, now + policy.ProofLifetime);
            db.VerificationProofs.Add(proof);
            return (token, proof.Id, proof.ExpiresAtUtc);
        }, cancellationToken);

    /// <summary>
    /// MVP-009 (DEC-022) booking-management verification: the same challenge checks (row lock, expiry, attempts,
    /// keyed MAC, single consumption), but READ-ONLY towards patients: it never creates a patient and never changes a
    /// name. The issued <see cref="ManagementProof"/> is bound to the verified phone (through its challenge) and to the
    /// booking reference; which booking it may act on is decided later by channel grants. The response never depends on
    /// whether any record exists.
    /// </summary>
    public Task<OtpVerifyResult> VerifyForManagementAsync(Guid challengeId, string code, string bookingReference, CancellationToken cancellationToken) =>
        VerifyAsync(challengeId, code, (challenge, policy, now) =>
        {
            var token = Base64Url(RandomNumberGenerator.GetBytes(32));
            var proof = new ManagementProof(
                Guid.CreateVersion7(), HashToken(token), challenge.Id, HashReference(bookingReference), now, now + policy.ProofLifetime);
            db.ManagementProofs.Add(proof);
            return Task.FromResult((token, proof.Id, proof.ExpiresAtUtc));
        }, cancellationToken);

    private async Task<OtpVerifyResult> VerifyAsync(
        Guid challengeId, string code, Func<OtpChallenge, OtpPolicy, DateTime, Task<(string Token, Guid ProofId, DateTime ExpiresAtUtc)>> issue,
        CancellationToken cancellationToken)
    {
        if (policies.Current is not { } policy || !sender.IsConfigured)
        {
            return new OtpVerifyResult.Unavailable();
        }

        var now = clock.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var challenge = await db.OtpChallenges
            .FromSql($"SELECT * FROM patients.otp_challenges WHERE id = {challengeId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (challenge is null || !challenge.IsUsable(now))
        {
            return new OtpVerifyResult.ChallengeUnavailable();
        }

        // A challenge whose key was rotated out can no longer be verified: the patient requests a new code.
        if (!policy.KeyRing.HasKey(challenge.KeyId))
        {
            LogKeyRetired(logger, challenge.Id);
            return new OtpVerifyResult.ChallengeUnavailable();
        }

        challenge.RegisterAttempt();
        var expected = policy.KeyRing.Mac(challenge.KeyId, challenge.CodeSalt, challenge.Id, code)!;
        var matches = CryptographicOperations.FixedTimeEquals(expected, challenge.CodeMac);
        if (!matches)
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            LogIncorrect(logger, challenge.Id, challenge.AttemptCount);
            var remaining = challenge.MaxAttempts - challenge.AttemptCount;
            return remaining > 0 ? new OtpVerifyResult.Incorrect(remaining) : new OtpVerifyResult.ChallengeUnavailable();
        }

        challenge.Consume(now);
        await db.SaveChangesAsync(cancellationToken);

        // Challenge row lock, then the phone lock. The proof (and anything created with it) is dated only now, so every
        // grant dated at or before it was committed before it.
        await PatientChannelLock.AcquireAsync(db, challenge.PhoneE164, cancellationToken);
        var (token, proofId, expiresAtUtc) = await issue(challenge, policy, clock.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        LogVerified(logger, challenge.Id, proofId);
        return new OtpVerifyResult.Verified(token, expiresAtUtc);
    }

    /// <summary>
    /// Proof tokens are 256 random bits, so an unkeyed SHA-256 is sufficient for them (offline guessing is infeasible);
    /// only low-entropy OTP codes need the keyed MAC.
    /// </summary>
    internal static byte[] HashToken(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));

    /// <summary>
    /// Booking references are compared case-insensitively after trimming; the hash binds a management proof to the
    /// reference without Patients storing or reading Booking data.
    /// </summary>
    internal static byte[] HashReference(string bookingReference) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("booking-reference:v1:" + NormalizeReference(bookingReference)));

    internal static string NormalizeReference(string bookingReference) => bookingReference.Trim().ToUpperInvariant();

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static int Seconds(TimeSpan span) => Math.Max(1, (int)Math.Ceiling(span.TotalSeconds));

    [GeneratedRegex(@"^\+[1-9]\d{7,14}$")]
    private static partial Regex E164();

    [LoggerMessage(Level = LogLevel.Information, Message = "OTP challenge {ChallengeId} issued.")]
    private static partial void LogIssued(ILogger logger, Guid challengeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OTP challenge {ChallengeId} could not be delivered ({ErrorType}).")]
    private static partial void LogSendFailed(ILogger logger, Guid challengeId, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "OTP challenge {ChallengeId}: incorrect code (attempt {Attempt}).")]
    private static partial void LogIncorrect(ILogger logger, Guid challengeId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OTP challenge {ChallengeId} was created with a key that is no longer configured.")]
    private static partial void LogKeyRetired(ILogger logger, Guid challengeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "OTP challenge {ChallengeId} verified; proof {ProofId} issued.")]
    private static partial void LogVerified(ILogger logger, Guid challengeId, Guid proofId);
}
