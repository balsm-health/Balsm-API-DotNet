using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Services;
using Balsm.Infrastructure.Audit;
using Balsm.Infrastructure.Auth;
using Balsm.SharedKernel.Contracts;
using Microsoft.Extensions.Logging;

namespace Balsm.Auth.Infrastructure.Handlers;

/// <summary>
/// Links a first Apple/Google sign-in to the account its verified address
/// already signs in to, without the emailed code, when
/// <see cref="Balsm.Auth.Domain.ValueObjects.SocialAutoLinkRule"/> allows it.
/// </summary>
internal static class SocialAutoLink
{
    /// <summary>What the heads-up email and the session need from the request.</summary>
    public sealed record Request(Guid DeviceId, string? Language, string? DeviceLabel, string? TimeZone);

    /// <summary>The services a link touches; the handler's own.</summary>
    public sealed record Services(
        AuthDbContext AuthDb, IUserAccountProvisioner Provisioner, JwtService Jwt,
        ISocialLinkMailer Mailer, IAuditLogWriter Audit, ILogger Logger);

    /// <summary>
    /// Links <paramref name="signUp"/>'s identity (with Apple's refresh token, when
    /// it has one) to the account <paramref name="match"/> signs in to and signs in
    /// to it; seeds the provider's name only when the account has none, audits
    /// <see cref="SignInMethodAudit.AutoLinked"/> and emails the account a heads-up.
    /// Null when that account already has another identity of the provider (or the
    /// subject was connected meanwhile): the caller offers the choice instead.
    /// </summary>
    public static async Task<AuthTokenResult?> LinkToExistingAsync(
        Services s, UserIdentity match, SocialSignUpRequest signUp, Request request, CancellationToken ct)
    {
        AuthTokenResult? session = null;
        var linked = await SocialLinking.AddIdentityAsync(s.AuthDb, match.UserId, signUp,
            () => session = SocialSignUp.IssueSession(s.AuthDb, s.Jwt, match.UserId, match.EmailNormalized, request.DeviceId, isNewUser: false),
            ct).ConfigureAwait(false);
        if (linked.IsFailure)
        {
            s.AuthDb.ChangeTracker.Clear();
            return null;
        }

        // An account with no name yet takes the provider's; a name already set is never replaced.
        await s.Provisioner.SeedNameAsync(match.UserId, signUp.GivenName, signUp.FamilyName, ct).ConfigureAwait(false);

        s.Logger.LogInformation("{Provider} linked to user {UserId} at sign-in (verified address, no code)",
            signUp.Provider, match.UserId);
        await SignInMethodAudit.RecordAsync(s.Audit, s.Logger, match.UserId, SignInMethodAudit.AutoLinked,
            signUp.Provider, SignInMethodAudit.Succeeded, ct).ConfigureAwait(false);
        try
        {
            await s.Mailer.SendLinkedNoticeAsync(
                match.EmailNormalized!, signUp.Provider, request.Language, request.DeviceLabel, replaced: false, ct,
                request.TimeZone).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The link stands; the notice is a courtesy and must not undo the sign-in.
            s.Logger.LogWarning("Provider-linked notice for user {UserId} failed: {ExceptionType}", match.UserId, ex.GetType().Name);
        }
        return session! with { LinkedExisting = true };
    }
}
