using System.Net.Mail;
using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Domain.ValueObjects;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Infrastructure.Auth;
using Balsm.Infrastructure.RateLimit;
using Balsm.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Handlers;

/// <summary>
/// Adds email + password as a sign-in method to the signed-in account (one that
/// signs in with Apple or Google). An emailed code proves the mailbox, the same
/// code, budget and tries as email sign-in, then the email identity is created
/// on this account. A mailbox that already signs in to another account is
/// refused, never merged; Gmail spellings of one mailbox are one mailbox
/// (<see cref="EmailCanonical"/>). Nothing here logs the address, code or password.
/// </summary>
public sealed class EmailIdentityLinkHandler(
    AuthDbContext authDb,
    OtpService otpService,
    DevOtpCodePolicy devCode,
    OtpRateLimitPolicies rateLimits,
    PasswordHasher hasher) :
    IRequestHandler<StartEmailIdentityCommand, Result<int>>,
    IRequestHandler<CompleteEmailIdentityCommand, Result<IReadOnlyList<AccountIdentityDto>>>
{
    private const int MaxEmailLength = 254;

    /// What <c>POST /auth/otp/request</c> reports too: codes live ten minutes.
    private const int CodeLifetimeSeconds = 600;

    public async Task<Result<int>> Handle(StartEmailIdentityCommand cmd, CancellationToken ct)
    {
        if (Normalize(cmd.Email) is not { } email) return Result.Failure<int>(AuthErrors.InvalidEmail);
        var canonical = EmailCanonical.From(email);

        if (await ConflictAsync(cmd.UserId, canonical, ct).ConfigureAwait(false) is { } conflict)
            return Result.Failure<int>(conflict);

        // The same budgets as any code request, keyed on the mailbox.
        var emailDecision = await rateLimits.CheckEmailAsync(canonical, ct).ConfigureAwait(false);
        if (!emailDecision.Allowed) throw new OtpRateLimitException(emailDecision.RetryAfterSeconds, "email");
        var ipDecision = await rateLimits.CheckIpAsync(cmd.ClientIp ?? "unknown", ct).ConfigureAwait(false);
        if (!ipDecision.Allowed) throw new OtpRateLimitException(ipDecision.RetryAfterSeconds, "ip");
        var globalDecision = await rateLimits.CheckGlobalAsync(ct).ConfigureAwait(false);
        if (!globalDecision.Allowed) throw new OtpRateLimitException(globalDecision.RetryAfterSeconds, "global");

        await CredentialAttempts.EnsureNotLockedAsync(authDb, email, ct).ConfigureAwait(false);

        // Code only: no link token is stored, so no sign-in link can redeem it.
        var (code, hash, _, _, expiresAt) = otpService.Generate();
        var prior = await authDb.OtpChallenges
            .Where(c => c.EmailNormalized == email && c.ConsumedAt == null)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var challenge in prior) challenge.Consume();
        authDb.OtpChallenges.Add(OtpChallenge.Create(email, hash, expiresAt));
        await authDb.SaveChangesAsync(ct).ConfigureAwait(false);

        await otpService.SendAsync(email, code, string.Empty, cmd.Language ?? "en", OtpEmailKind.AddEmail, ct)
            .ConfigureAwait(false);
        return Result.Success(CodeLifetimeSeconds);
    }

    public async Task<Result<IReadOnlyList<AccountIdentityDto>>> Handle(CompleteEmailIdentityCommand cmd, CancellationToken ct)
    {
        // Checked before the code, so a refusal here costs no try.
        if (!PasswordPolicy.IsAcceptable(cmd.Password)) return Fail(AuthErrors.WeakPassword);
        if (Normalize(cmd.Email) is not { } email) return Fail(AuthErrors.InvalidEmail);
        var canonical = EmailCanonical.From(email);
        if (await ConflictAsync(cmd.UserId, canonical, ct).ConfigureAwait(false) is { } conflict) return Fail(conflict);

        var redeemed = await CredentialAttempts.RedeemCodeAsync(authDb, email,
                c => otpService.Verify(cmd.Code, c.CodeHash) || devCode.Accepts(email, cmd.Code), ct)
            .ConfigureAwait(false);
        if (redeemed is null) return Fail(AuthErrors.InvalidCode);
        await authDb.SaveChangesAsync(ct).ConfigureAwait(false);

        var passwordHash = hasher.Hash(cmd.Password);
        Error? outcome;
        try
        {
            // Re-checked under the user's row lock, so two completes for one
            // user cannot both add an email identity; the mailbox index stops
            // two accounts taking one mailbox.
            outcome = await authDb.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await authDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                var identities = await IdentityStore.LockIdentitiesAsync(authDb, cmd.UserId, ct).ConfigureAwait(false);
                if (identities.Any(i => i.Provider == UserIdentity.EmailProvider)) return AuthErrors.ProviderAlreadyLinked;
                if (await MailboxTakenAsync(canonical, ct).ConfigureAwait(false)) return AuthErrors.EmailInUse;

                var identity = UserIdentity.CreateEmail(cmd.UserId, email);
                identity.ConfirmEmail(DateTime.UtcNow);
                identity.SetPasswordHash(passwordHash);
                authDb.UserIdentities.Add(identity);
                await authDb.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return (Error?)null;
            }).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // Another account took the mailbox between the re-check and the write.
            authDb.ChangeTracker.Clear();
            if (!await MailboxTakenAsync(canonical, ct).ConfigureAwait(false)) throw;
            outcome = AuthErrors.EmailInUse;
        }
        if (outcome is not null)
        {
            authDb.ChangeTracker.Clear();
            return Fail(outcome);
        }

        return Result.Success(await IdentityStore.ListAsync(authDb, cmd.UserId, ct).ConfigureAwait(false));
    }

    /// Why the user cannot add <paramref name="canonical"/>, or null when they can.
    private async Task<Error?> ConflictAsync(Guid userId, string canonical, CancellationToken ct)
    {
        if (await authDb.UserIdentities.AnyAsync(
                i => i.UserId == userId && i.Provider == UserIdentity.EmailProvider, ct).ConfigureAwait(false))
            return AuthErrors.ProviderAlreadyLinked;
        return await MailboxTakenAsync(canonical, ct).ConfigureAwait(false) ? AuthErrors.EmailInUse : null;
    }

    private Task<bool> MailboxTakenAsync(string canonical, CancellationToken ct) =>
        authDb.UserIdentities.AnyAsync(
            i => i.Provider == UserIdentity.EmailProvider && i.EmailCanonical == canonical, ct);

    /// Trimmed and lowercased, or null when it is not an address.
    private static string? Normalize(string? raw)
    {
        var email = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(email) || email.Length > MaxEmailLength) return null;
        var at = email.IndexOf('@');
        if (at <= 0 || at == email.Length - 1) return null;
        return MailAddress.TryCreate(email, out var parsed) && parsed.Address == email ? email : null;
    }

    private static Result<IReadOnlyList<AccountIdentityDto>> Fail(Error error) =>
        Result.Failure<IReadOnlyList<AccountIdentityDto>>(error);
}
