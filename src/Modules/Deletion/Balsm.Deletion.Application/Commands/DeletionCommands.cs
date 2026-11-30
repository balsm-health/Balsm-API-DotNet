using MediatR;

namespace Balsm.Deletion.Application.Commands;

public sealed record IntakeDeletionCommand(Guid UserId, string? CountryCode, string? ReasonCode) : IRequest;
public sealed record CancelDeletionCommand(Guid UserId) : IRequest;

/// <summary>
/// Erases the caller's account now instead of after the grace period. Offered
/// only where <c>Deletion:AllowImmediate</c> is true (dev/staging, never
/// production). Returns false when the account's auth data could not be erased.
/// </summary>
public sealed record DeleteAccountImmediatelyCommand(Guid UserId) : IRequest<bool>;
