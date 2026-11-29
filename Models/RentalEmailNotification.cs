namespace RentRoad.Models;

/// <summary>
/// Stores a delivery intent for exactly one newly committed trusted rental message without storing an email address.
/// </summary>
public sealed class RentalEmailNotification
{
    public int MessageId { get; set; }
    public Message Message { get; set; } = null!;
    public string RecipientId { get; set; } = string.Empty;
    public ApplicationUser Recipient { get; set; } = null!;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime NextAttemptAtUtc { get; set; }
    public DateTime? SentAtUtc { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public int Attempts { get; set; }
    public RentalEmailState State { get; set; }
}

/// <summary>
/// Describes email delivery state independently of the unchanged rental lifecycle.
/// </summary>
public enum RentalEmailState
{
    Pending,
    Sent,
    Suppressed,
    Exhausted
}
