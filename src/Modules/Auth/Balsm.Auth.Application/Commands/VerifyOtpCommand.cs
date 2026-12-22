using MediatR;

namespace Balsm.Auth.Application.Commands;

public sealed record VerifyOtpCommand(
    string Email, string Code, Guid DeviceId, string DeviceLabel,
    Guid? ClientAccountId = null) : IRequest<AuthTokenResult>;

/// <param name="LinkedExisting">True when this Apple/Google sign-in was linked to an
/// existing account (by an address Google manages) instead of creating one.</param>
public sealed record AuthTokenResult(
    string AccessToken, string RefreshToken, Guid UserId, bool IsNewUser,
    bool AdoptedClientId = false, bool LinkedExisting = false);
