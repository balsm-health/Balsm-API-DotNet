using MediatR;

namespace Balsm.Deletion.Application.Commands;

public sealed record IntakeDeletionCommand(Guid UserId, string? CountryCode, string? ReasonCode) : IRequest<IntakeDeletionResult>;

/// <summary>Outcome of a deletion intake.</summary>
/// <param name="Confirmation">"email" when a confirmation link was emailed and the grace
/// period has not started; "none" when the grace period started now.</param>
/// <param name="GraceUntil">End of the grace period; null while awaiting email confirmation.</param>
public sealed record IntakeDeletionResult(string Confirmation, DateTime? GraceUntil);

/// <summary>Confirms a deletion request from the emailed single-use link token.</summary>
public sealed record ConfirmDeletionCommand(string Token) : IRequest<DeletionConfirmOutcome>;

public enum DeletionConfirmOutcome { Confirmed, Expired, Invalid }
public sealed record CancelDeletionCommand(Guid UserId) : IRequest;

/// <summary>
/// Erases the caller's account now instead of after the grace period. Offered
/// only where <c>Deletion:AllowImmediate</c> is true (dev/staging, never
/// production). Returns false when the account's auth data could not be erased.
/// </summary>
public sealed record DeleteAccountImmediatelyCommand(Guid UserId) : IRequest<bool>;
