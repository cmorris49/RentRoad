namespace RentRoad.Services.Email;

/// <summary>
/// Carries a trusted single-recipient plain-text email without a content-revealing record representation.
/// </summary>
public sealed class OutboundEmail
{
    public required string Recipient { get; init; }
    public required string Subject { get; init; }
    public required string Text { get; init; }
    public string? MessageId { get; init; }
}

/// <summary>
/// Describes delivery without returning SMTP responses or sensitive message details.
/// </summary>
public enum EmailSendResult
{
    Delivered,
    NotConfigured,
    Unavailable
}

/// <summary>
/// Sends bounded encrypted email independently of rental persistence.
/// </summary>
public interface IOutboundEmailSender
{
    /// <summary>
    /// Attempts one email without automatically replaying a potentially accepted SMTP submission.
    /// </summary>
    /// <param name="email">The trusted recipient, subject and plain-text body.</param>
    /// <param name="cancellationToken">The caller cancellation token.</param>
    /// <returns>A non-sensitive delivery outcome.</returns>
    Task<EmailSendResult> SendAsync(OutboundEmail email, CancellationToken cancellationToken = default);
}
