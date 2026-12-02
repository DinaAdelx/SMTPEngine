using SmtpEngine.Domain.Enums;

namespace SmtpEngine.Domain.Entities;

public class SmtpConfiguration
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public string? Username { get; set; }
    public string? EncryptedPassword { get; set; }
    public TlsMode TlsMode { get; set; } = TlsMode.StartTls;
    public SmtpAuthMechanism AuthMechanism { get; set; } = SmtpAuthMechanism.Login;
    public int ConnectionTimeoutMs { get; set; } = 15000;
    public int CommandTimeoutMs { get; set; } = 15000;
    public string SenderAddress { get; set; } = string.Empty;
    public string? SenderDisplayName { get; set; }
    public long MaxMessageSizeBytes { get; set; } = 25 * 1024 * 1024; // 25 MB
    public int MaxConcurrentConnections { get; set; } = 5;
    public bool IsEnabled { get; set; } = true;
    public bool IsDefault { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
