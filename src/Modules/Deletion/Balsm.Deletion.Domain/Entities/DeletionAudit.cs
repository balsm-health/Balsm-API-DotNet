namespace Balsm.Deletion.Domain.Entities;

/// <summary>
/// One step of an account-deletion request, for the audit trail: who (user id),
/// what (<see cref="Events"/>) and when. Never an email address or other PII.
/// </summary>
public sealed class DeletionAudit
{
    public static class Events
    {
        public const string Requested = "requested";
        public const string Resent = "resent";
        public const string Cancelled = "cancelled";
        public const string Confirmed = "confirmed";
        public const string Expired = "expired";

        public static readonly IReadOnlyList<string> All = [Requested, Resent, Cancelled, Confirmed, Expired];
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid UserId { get; private set; }
    public string Event { get; private set; } = string.Empty;
    public DateTime CreatedAt { get; private set; }

    private DeletionAudit() { }

    public static DeletionAudit Record(Guid userId, string @event, DateTime at)
    {
        if (!Events.All.Contains(@event))
            throw new ArgumentOutOfRangeException(nameof(@event), @event, "Unknown deletion audit event");
        return new DeletionAudit { UserId = userId, Event = @event, CreatedAt = at };
    }
}
