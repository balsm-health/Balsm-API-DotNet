using Balsm.SharedKernel.Results;
using MediatR;

namespace Balsm.Auth.Application.Commands;

/// Set or change the signed-in user's email-identity password. A first-time set
/// needs nothing more; changing an existing password needs <c>CurrentPassword</c>.
/// Every refresh token is revoked except those of <c>KeepDeviceId</c> (the caller's
/// own session); with no <c>KeepDeviceId</c> all of them are.
public sealed record SetPasswordCommand(
    Guid UserId, string Password, string? CurrentPassword = null, Guid? KeepDeviceId = null) : IRequest<Result>;

/// Sign in with email + password (returning users who have set a password).
public sealed record PasswordSignInCommand(
    string Email, string Password, Guid DeviceId, string DeviceLabel)
    : IRequest<Result<AuthTokenResult>>;

/// Reset a forgotten password using the emailed OTP code as the reset token.
public sealed record ResetPasswordCommand(
    string Email, string Code, string NewPassword) : IRequest;
