namespace RentRoad.Services.Email;

/// <summary>
/// Configures encrypted outbound SMTP and the separately enabled durable rental notification worker.
/// </summary>
public sealed class OutboundEmailOptions
{
    public const string SECTION_NAME = "Email";
    public bool Enabled { get; set; }
    public bool RentalNotificationsEnabled { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public string Security { get; set; } = "StartTls";
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string SenderAddress { get; set; } = string.Empty;
    public string SenderName { get; set; } = "RentRoad";
    public string PublicOrigin { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 15;
}
