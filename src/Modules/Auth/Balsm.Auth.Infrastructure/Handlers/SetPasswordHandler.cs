using Balsm.Auth.Application.Commands;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Infrastructure.Auth;
using Balsm.Auth.Domain;
using Balsm.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Handlers;

public sealed class SetPasswordHandler(
    AuthDbContext authDb,
    PasswordHasher hasher) : IRequestHandler<SetPasswordCommand, Result>
{
    public async Task<Result> Handle(SetPasswordCommand cmd, CancellationToken ct)
    {
        if (!Balsm.Auth.Domain.PasswordPolicy.IsAcceptable(cmd.Password))
            throw new ArgumentException("Password must be at least 8 characters.");

        var identity = await authDb.UserIdentities
            .FirstOrDefaultAsync(i => i.Provider == "email" && i.UserId == cmd.UserId, ct)
            ?? throw new KeyNotFoundException("Email identity not found.");

        if (identity.HasPassword)
        {
            // Changing a password needs proof of the old one, so a stolen access
            // token cannot take the account over. Failures count towards the same
            // lockout as password sign-in; the lock is checked first.
            var email = (identity.EmailNormalized ?? string.Empty).Trim().ToLowerInvariant();
            await CredentialAttempts.EnsureNotLockedAsync(authDb, email, ct);
            if (string.IsNullOrEmpty(cmd.CurrentPassword)) return Result.Failure(AuthErrors.CurrentPasswordRequired);
            if (!hasher.Verify(cmd.CurrentPassword, identity.PasswordHash!))
            {
                await CredentialAttempts.RecordFailureAsync(authDb, email, ct);
                return Result.Failure(AuthErrors.CurrentPasswordInvalid);
            }
            await CredentialAttempts.RecordSuccessAsync(authDb, email, ct);
        }

        identity.SetPasswordHash(hasher.Hash(cmd.Password));

        // Every other session ends with the old password; the session that made
        // the change (its device) stays signed in. Someone who changes
        // their password because a session is not theirs expects exactly that,
        // and a refresh token outliving the change would keep the intruder in
        // for the rest of its 30 days.
        var tokens = await authDb.UserRefreshTokens
            .Where(t => t.UserId == cmd.UserId && t.RevokedAt == null
                && (cmd.KeepDeviceId == null || t.DeviceId != cmd.KeepDeviceId))
            .ToListAsync(ct);
        foreach (var token in tokens) token.Revoke();

        await authDb.SaveChangesAsync(ct);
        return Result.Success();
    }
}
