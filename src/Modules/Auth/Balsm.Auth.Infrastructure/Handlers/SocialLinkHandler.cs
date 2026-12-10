using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Services;
using Balsm.Infrastructure.Audit;
using Balsm.Infrastructure.Auth;
using Balsm.SharedKernel.Contracts;
using Balsm.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Balsm.Auth.Infrastructure.Handlers;

/// <summary>
/// The choice after a first Apple/Google sign-in was held back
/// (<see cref="AccountLinkRequiredException"/>): prove the existing account with
/// an emailed code and link the provider to it, or create a separate account.
/// The ticket is the only credential; it lives ten minutes and is used once.
/// Nothing here logs an address, a code or a provider subject.
/// </summary>
public sealed class SocialLinkHandler(
    AuthDbContext authDb,
    IUserAccountProvisioner accountProvisioner,
    OtpService otp,
    ISocialLinkMailer mailer,
    JwtService jwt,
    IAppleGrantRevoker appleGrants,
    IAuditLogWriter audit,
    ILogger<SocialLinkHandler> logger) :
    IRequestHandler<SendSocialLinkCodeCommand, Result<int>>,
    IRequestHandler<VerifySocialLinkCommand, Result<AuthTokenResult>>,
    IRequestHandler<CreateSeparateSocialAccountCommand, Result<AuthTokenResult>>
{
    public async Task<Result<int>> Handle(SendSocialLinkCodeCommand cmd, CancellationToken ct)
    {
        var ticket = await SocialLinkTickets.FindLiveAsync(authDb, otp, cmd.Ticket, ct).ConfigureAwait(false);
        if (ticket is null) return Result.Failure<int>(AuthErrors.LinkExpired);
        var now = DateTime.UtcNow;

        // Hide My Email: the person names the address their account uses. An
        // address with no account gets the same answer and no email, so this
        // cannot be used to learn which addresses have accounts.
        if (!string.IsNullOrWhiteSpace(cmd.Email))
        {
            var typed = cmd.Email.Trim().ToLowerInvariant();
            if (!LooksLikeEmail(typed)) return Result.Failure<int>(AuthErrors.InvalidEmail);
            // Only a Hide My Email ticket takes an address; a matched one keeps its account.
            if (ticket.HiddenEmail)
            {
                if (await SocialLinkTickets.FindEmailIdentityAsync(authDb, typed, ct).ConfigureAwait(false) is { } named)
                    ticket.Target(named.UserId, named.EmailNormalized!);
                else
                    ticket.ClearTarget();
            }
        }
        else if (ticket.TargetUserId is null && ticket.CodesSent == 0)
        {
            return Result.Failure<int>(AuthErrors.InvalidEmail);
        }

        if (ticket.CodesSent >= SocialLinkTicket.MaxCodesSent)
            throw new OtpRateLimitException((int)Math.Ceiling((ticket.ExpiresAt - now).TotalSeconds), "link-ticket");
        if (ticket.NextCodeAt(now) is { } next)
            throw new OtpRateLimitException(Math.Max(1, (int)Math.Ceiling((next - now).TotalSeconds)), "link-resend");
        if (ticket.TargetUserId is { } targetId
            && await SocialLinkTickets.PausedUntilAsync(authDb, targetId, ct).ConfigureAwait(false) is { } until)
            throw new AccountLockedException(until);

        string? code = null;
        string? codeHash = null;
        if (ticket.TargetEmail is not null) (code, codeHash, _, _, _) = otp.Generate();
        ticket.RecordCode(codeHash, cmd.Language, now);
        await authDb.SaveChangesAsync(ct).ConfigureAwait(false);

        if (code is not null)
        {
            var delivery = await mailer.SendCodeAsync(ticket.TargetEmail!, code, ticket.Provider, cmd.Language, ct).ConfigureAwait(false);
            if (delivery != OtpDelivery.Sent)
                logger.LogWarning("Account-link code for ticket {TicketId} not delivered: {Delivery}", ticket.Id, delivery);
        }
        return Result.Success(Math.Max(0, (int)Math.Ceiling((ticket.ExpiresAt - now).TotalSeconds)));
    }

    public async Task<Result<AuthTokenResult>> Handle(VerifySocialLinkCommand cmd, CancellationToken ct)
    {
        var ticket = await SocialLinkTickets.FindLiveAsync(authDb, otp, cmd.Ticket, ct).ConfigureAwait(false);
        if (ticket is null) return Result.Failure<AuthTokenResult>(AuthErrors.LinkExpired);
        var now = DateTime.UtcNow;

        if (ticket.TargetUserId is { } pausedFor
            && await SocialLinkTickets.PausedUntilAsync(authDb, pausedFor, ct).ConfigureAwait(false) is { } until)
            throw new AccountLockedException(until);

        // Take a try before comparing. The conditional update is the counter:
        // when it changes no row the tries are gone, however many requests
        // arrived at once.
        var tookATry = await authDb.SocialLinkTickets
            .Where(t => t.Id == ticket.Id && t.ConsumedAt == null && t.Attempts < SocialLinkTicket.MaxCodeAttempts)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Attempts, t => t.Attempts + 1)
                .SetProperty(t => t.LastAttemptAt, now), ct).ConfigureAwait(false) == 1;
        await authDb.Entry(ticket).ReloadAsync(ct).ConfigureAwait(false);

        if (!tookATry || ticket.CodeHash is null || ticket.TargetUserId is null || !otp.Verify(cmd.Code ?? string.Empty, ticket.CodeHash))
        {
            var left = Math.Max(0, SocialLinkTicket.MaxCodeAttempts - ticket.Attempts);
            if (left == 0)
            {
                // Audited once, by the try that used the last attempt.
                if (tookATry && ticket.TargetUserId is { } pausedAccount)
                    await SignInMethodAudit.RecordAsync(audit, logger, pausedAccount, SignInMethodAudit.LinkPaused,
                        ticket.Provider, SignInMethodAudit.Denied, ct).ConfigureAwait(false);
                throw new AccountLockedException(now + SocialLinkTicket.PauseAfterFailures);
            }
            throw new SocialLinkCodeRejected(left);
        }

        var targetId = ticket.TargetUserId.Value;
        var (givenName, familyName) = (ticket.GivenName, ticket.FamilyName);

        // The code proved the account: a different Google/Apple already on it is
        // replaced. Apple's grant for the old one is revoked first (best effort).
        if (ticket.Provider == "apple"
            && await authDb.UserIdentities.AnyAsync(i => i.UserId == targetId && i.Provider == "apple", ct).ConfigureAwait(false))
            await appleGrants.RevokeForAccountAsync(targetId, ct).ConfigureAwait(false);

        var linked = await SocialLinking.AddIdentityAsync(
            authDb, targetId, SignUpOf(ticket), () => ticket.Consume(now), ct, replaceExisting: true).ConfigureAwait(false);
        if (linked.IsFailure)
        {
            // A parallel verify of the same ticket linked first: to this caller the
            // ticket is used (410), not the provider account taken elsewhere (409).
            var usedMeanwhile = await authDb.SocialLinkTickets
                .AnyAsync(t => t.Id == ticket.Id && t.ConsumedAt != null, ct).ConfigureAwait(false);
            return Result.Failure<AuthTokenResult>(usedMeanwhile ? AuthErrors.LinkExpired : linked.Error!);
        }

        // An account with no name yet takes the provider's; a name already set is never replaced.
        await accountProvisioner.SeedNameAsync(targetId, givenName, familyName, ct).ConfigureAwait(false);

        var result = SocialSignUp.IssueSession(authDb, jwt, targetId, ticket.TargetEmail, cmd.DeviceId, isNewUser: false);
        await authDb.SaveChangesAsync(ct).ConfigureAwait(false);
        logger.LogInformation("{Provider} linked to user {UserId} at sign-in (ticket {TicketId}, replaced {Replaced})",
            ticket.Provider, targetId, ticket.Id, linked.Value);
        await SignInMethodAudit.RecordAsync(audit, logger, targetId,
            linked.Value ? SignInMethodAudit.ProviderReplaced : SignInMethodAudit.LinkedByCode,
            ticket.Provider, SignInMethodAudit.Succeeded, ct).ConfigureAwait(false);

        try
        {
            await mailer.SendLinkedNoticeAsync(
                ticket.TargetEmail!, ticket.Provider, ticket.Language, cmd.DeviceLabel, linked.Value, ct, cmd.TimeZone).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The link stands; the notice is a courtesy and must not undo the sign-in.
            logger.LogWarning("Provider-linked notice for user {UserId} failed: {ExceptionType}", targetId, ex.GetType().Name);
        }
        return Result.Success(result);
    }

    public async Task<Result<AuthTokenResult>> Handle(CreateSeparateSocialAccountCommand cmd, CancellationToken ct)
    {
        if (!cmd.AllowNewAccounts) throw new SocialSignInUnavailableException();
        var ticket = await SocialLinkTickets.FindLiveAsync(authDb, otp, cmd.Ticket, ct).ConfigureAwait(false);
        if (ticket is null) return Result.Failure<AuthTokenResult>(AuthErrors.LinkExpired);

        var signUp = SignUpOf(ticket);
        if (!await ConsumeAsync(ticket, DateTime.UtcNow, ct).ConfigureAwait(false))
            return Result.Failure<AuthTokenResult>(AuthErrors.LinkExpired);
        if (await SubjectTakenAsync(ticket, ct).ConfigureAwait(false))
            return Result.Failure<AuthTokenResult>(AuthErrors.IdentityInUse);

        AuthTokenResult created;
        try
        {
            created = await SocialSignUp.CreateAndSignInAsync(
                authDb, accountProvisioner, jwt, signUp, cmd.DeviceId, ct).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // A parallel sign-in with the same Apple/Google account won.
            authDb.ChangeTracker.Clear();
            if (!await SubjectTakenAsync(ticket, ct).ConfigureAwait(false)) throw;
            return Result.Failure<AuthTokenResult>(AuthErrors.IdentityInUse);
        }
        await SignInMethodAudit.RecordAsync(audit, logger, created.UserId, SignInMethodAudit.SeparateAccountCreated,
            signUp.Provider, SignInMethodAudit.Succeeded, ct).ConfigureAwait(false);
        return Result.Success(created);
    }

    /// Uses the ticket once: false when a parallel request already did.
    private async Task<bool> ConsumeAsync(SocialLinkTicket ticket, DateTime now, CancellationToken ct)
    {
        var used = await authDb.SocialLinkTickets
            .Where(t => t.Id == ticket.Id && t.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.ConsumedAt, now)
                .SetProperty(t => t.GivenName, (string?)null)
                .SetProperty(t => t.FamilyName, (string?)null)
                .SetProperty(t => t.AppleRefreshTokenCiphertext, (byte[]?)null), ct).ConfigureAwait(false) == 1;
        authDb.Entry(ticket).State = EntityState.Detached;
        return used;
    }

    private static SocialSignUpRequest SignUpOf(SocialLinkTicket ticket) => new(
        ticket.Provider, ticket.ProviderSubject, ticket.ProviderEmail, ticket.ProviderEmailVerified,
        ticket.CountryCode, ticket.GivenName, ticket.FamilyName, ticket.AppleRefreshTokenCiphertext);

    private Task<bool> SubjectTakenAsync(SocialLinkTicket ticket, CancellationToken ct) =>
        authDb.UserIdentities.AnyAsync(i => i.Provider == ticket.Provider && i.ProviderSubject == ticket.ProviderSubject, ct);


    private static bool LooksLikeEmail(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 && at < email.Length - 3 && email.IndexOf('.', at) > at + 1 && !email.Contains(' ');
    }
}
