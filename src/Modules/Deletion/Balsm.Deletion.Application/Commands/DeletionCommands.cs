using Balsm.SharedKernel.Contracts;
using MediatR;

namespace Balsm.Deletion.Application.Commands;

/// <param name="Language">Language of the confirmation email (<c>en</c>/<c>ar</c>), from the request's Accept-Language.</param>
public sealed record IntakeDeletionCommand(Guid UserId, string? CountryCode, string? ReasonCode, string? Language = null)
    : IRequest<IntakeDeletionResult>;

/// <summary>Outcome of a deletion intake.</summary>
/// <param name="Confirmation">"email" when a confirmation link was emailed and the grace
/// period has not started; "none" when the grace period started now.</param>
/// <param name="GraceUntil">End of the grace period; null while awaiting email confirmation.</param>
public sealed record IntakeDeletionResult(string Confirmation, DateTime? GraceUntil);

/// <summary>Confirms a deletion request from the emailed single-use link token.</summary>
public sealed record ConfirmDeletionCommand(string Token) : IRequest<ConfirmDeletionResult>
{
    public override string ToString() => "ConfirmDeletionCommand { }"; // the token is a credential
}

public enum DeletionConfirmOutcome { Confirmed, Expired, Invalid }

/// <param name="GraceUntil">End of the grace period when <see cref="DeletionConfirmOutcome.Confirmed"/>.</param>
public sealed record ConfirmDeletionResult(DeletionConfirmOutcome Outcome, DateTime? GraceUntil = null);

/// <summary>
/// "Didn't request this?": drops an unconfirmed request from the emailed link's
/// token. The token stops working for confirmation too.
/// </summary>
public sealed record CancelDeletionByLinkCommand(string Token) : IRequest<DeletionLinkCancelOutcome>
{
    public override string ToString() => "CancelDeletionByLinkCommand { }"; // the token is a credential
}

public enum DeletionLinkCancelOutcome { Cancelled, Expired, Invalid }

public sealed record CancelDeletionCommand(Guid UserId) : IRequest;

/// <summary>
/// Erases the caller's account now instead of after the grace period. Offered
/// only where <c>Deletion:AllowImmediate</c> is true (dev/staging, never
/// production). Returns false when the account's auth data could not be erased.
/// </summary>
public sealed record DeleteAccountImmediatelyCommand(Guid UserId) : IRequest<bool>;

/// <summary>
/// Checks the re-authentication proof a deletion request carries (both the
/// grace-period and the immediate path). Attempts are rate limited per user.
/// </summary>
public sealed record VerifyDeletionReauthCommand(Guid UserId, ReauthProof? Proof) : IRequest<DeletionReauthResult>;

public enum DeletionReauthDecision { Allowed, Required, Failed, RateLimited }

/// <param name="Methods">On <see cref="DeletionReauthDecision.Required"/>: what the account can re-authenticate with.</param>
public sealed record DeletionReauthResult(
    DeletionReauthDecision Decision, int RetryAfterSeconds = 0, IReadOnlyList<string>? Methods = null);

/// <summary>Emails the caller a code to re-authenticate with (<c>email_code</c>).</summary>
public sealed record SendDeletionReauthCodeCommand(Guid UserId, string? Language) : IRequest<DeletionReauthCodeResult>;

public enum DeletionReauthCodeOutcome { Sent, NoEmailOnFile, RateLimited }

/// <param name="SentTo">Masked address, e.g. <c>m***@p***.com</c>.</param>
public sealed record DeletionReauthCodeResult(
    DeletionReauthCodeOutcome Outcome, string? SentTo = null, int ExpiresInSeconds = 0, int RetryAfterSeconds = 0);

/// <summary>Where the caller's deletion request stands.</summary>
public sealed record GetDeletionStatusQuery(Guid UserId) : IRequest<DeletionStatus>;

public static class DeletionStates
{
    public const string None = "none";
    public const string AwaitingEmailConfirmation = "awaiting_email_confirmation";
    public const string Scheduled = "scheduled";
}

/// <param name="State"><see cref="DeletionStates"/>.</param>
/// <param name="EmailSentTo">Masked address the link went to (e.g. <c>m***@g***.com</c>); never the full address.</param>
/// <param name="ExpiresAt">When the emailed link expires.</param>
/// <param name="GraceUntil">End of the grace period when scheduled.</param>
public sealed record DeletionStatus(string State, string? EmailSentTo, DateTime? ExpiresAt, DateTime? GraceUntil)
{
    public static readonly DeletionStatus None = new(DeletionStates.None, null, null, null);
}

/// <summary>Emails a new confirmation link for the pending request; the previous link stops working.</summary>
public sealed record ResendDeletionConfirmationCommand(Guid UserId) : IRequest<ResendDeletionResult>;

public enum ResendDeletionOutcome { Resent, NoPendingConfirmation, RateLimited }

public sealed record ResendDeletionResult(ResendDeletionOutcome Outcome, DeletionStatus? Status = null, int RetryAfterSeconds = 0);

/// <summary>Drops the caller's unconfirmed (awaiting email) deletion request.</summary>
public sealed record CancelPendingDeletionCommand(Guid UserId) : IRequest<DeletionStatus>;
