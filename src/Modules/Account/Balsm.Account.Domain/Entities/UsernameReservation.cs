namespace Balsm.Account.Domain.Entities;

public sealed class UsernameReservation
{
    public string HandleNormalized { get; private set; } = string.Empty;
    public Guid UserId { get; private set; }
    public DateTime ClaimedAt { get; private set; } = DateTime.UtcNow;
    public DateTime? ReleasedAt { get; private set; }

    private UsernameReservation() { }

    public static UsernameReservation Create(string handle, Guid userId) =>
        new() { HandleNormalized = handle.ToLowerInvariant(), UserId = userId };

    /// <summary>Hands a released handle to a new (or the same) owner. Only valid
    /// once the reservation has been released; an active reservation is never
    /// transferred.</summary>
    public void Reclaim(Guid userId)
    {
        if (IsActive)
            throw new InvalidOperationException("An active reservation cannot be reclaimed.");
        UserId = userId;
        ClaimedAt = DateTime.UtcNow;
        ReleasedAt = null;
    }

    public void Release() => ReleasedAt = DateTime.UtcNow;
    public bool IsActive => ReleasedAt is null;
}
