using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Domain.ValueObjects;
using Balsm.Auth.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Handlers;

/// <summary>
/// A new account created with Google or Apple also gets an email sign-in for
/// the address the provider vouched for, so an emailed code or link for that
/// mailbox opens this same account. Password-less: one can be set later with
/// <c>POST /auth/password</c> or the forgot-password reset.
/// <para>
/// Only on account creation, never on a returning sign-in or a connect. When
/// the mailbox already signs in to another account it is skipped, silently:
/// accounts are never merged, and the social sign-in still succeeds. Nothing
/// here logs the address or the provider subject.
/// </para>
/// <para>
/// The email identity is its own row, independent of the social one: an Apple
/// email-disabled/enabled event refreshes the Apple identity's snapshot only
/// and leaves this sign-in alone, as a user-added email sign-in would be.
/// </para>
/// </summary>
internal static class SocialSignUpEmailIdentity
{
    /// Adds the email identity for <paramref name="email"/> to the just-created
    /// <paramref name="userId"/>, or does nothing when the mailbox is taken or
    /// the user already has one. Call after the sign-in's own changes are saved,
    /// so a skipped add can never undo them.
    public static async Task TryAddAsync(AuthDbContext authDb, Guid userId, string? email, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email)) return;
        var canonical = EmailCanonical.From(email);
        if (await MailboxTakenAsync(authDb, canonical, ct).ConfigureAwait(false)) return;

        UserIdentity? added = null;
        try
        {
            // Same discipline as adding email from Connected accounts: re-checked
            // under the user's row lock, so one user never gets two email
            // identities; the mailbox index stops two accounts taking one mailbox.
            await authDb.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await authDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                var identities = await IdentityStore.LockIdentitiesAsync(authDb, userId, ct).ConfigureAwait(false);
                if (identities.Any(i => i.Provider == UserIdentity.EmailProvider)) return;
                if (await MailboxTakenAsync(authDb, canonical, ct).ConfigureAwait(false)) return;

                added = UserIdentity.CreateEmail(userId, email);
                added.ConfirmEmail(DateTime.UtcNow);
                authDb.UserIdentities.Add(added);
                await authDb.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // Another account took the mailbox between the re-check and the write.
            if (added is not null) authDb.Entry(added).State = EntityState.Detached;
            if (!await MailboxTakenAsync(authDb, canonical, ct).ConfigureAwait(false)) throw;
        }
    }

    private static Task<bool> MailboxTakenAsync(AuthDbContext authDb, string canonical, CancellationToken ct) =>
        authDb.UserIdentities.AnyAsync(
            i => i.Provider == UserIdentity.EmailProvider && i.EmailCanonical == canonical, ct);
}
