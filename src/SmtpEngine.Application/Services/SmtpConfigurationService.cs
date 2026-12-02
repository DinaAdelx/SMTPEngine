using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Application.Services;

public sealed class SmtpConfigurationService
{
    private readonly ISmtpConfigurationRepository _configRepo;
    private readonly IEmailDeliveryRepository _deliveryRepo;
    private readonly ICredentialProtector _protector;
    private readonly ISmtpConnectionPool _connectionPool;

    public SmtpConfigurationService(
        ISmtpConfigurationRepository configRepo,
        IEmailDeliveryRepository deliveryRepo,
        ICredentialProtector protector,
        ISmtpConnectionPool connectionPool)
    {
        _configRepo = configRepo;
        _deliveryRepo = deliveryRepo;
        _protector = protector;
        _connectionPool = connectionPool;
    }

    public async Task<SmtpConfiguration> CreateAsync(SmtpConfiguration config, string? plainPassword, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(plainPassword))
        {
            config.EncryptedPassword = _protector.Protect(plainPassword);
        }

        config.CreatedAtUtc = DateTime.UtcNow;
        config.UpdatedAtUtc = DateTime.UtcNow;

        var created = await _configRepo.AddAsync(config, ct);
        await _deliveryRepo.AddAuditLogAsync(new EmailAuditLog
        {
            EventType = "SmtpConfigCreated",
            EntityType = nameof(SmtpConfiguration),
            EntityId = created.Id.ToString(),
            Details = $"Created SMTP configuration '{created.Name}' ({created.Host}:{created.Port}, TLS={created.TlsMode}, Auth={created.AuthMechanism})."
        }, ct);

        return created;
    }

    public async Task<SmtpConfiguration> UpdateAsync(SmtpConfiguration config, string? newPlainPassword, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(newPlainPassword))
        {
            config.EncryptedPassword = _protector.Protect(newPlainPassword);
        }

        await _configRepo.UpdateAsync(config, ct);
        await _connectionPool.InvalidateConfigurationAsync(config.Id);

        await _deliveryRepo.AddAuditLogAsync(new EmailAuditLog
        {
            EventType = "SmtpConfigUpdated",
            EntityType = nameof(SmtpConfiguration),
            EntityId = config.Id.ToString(),
            Details = $"Updated SMTP configuration '{config.Name}' ({config.Host}:{config.Port})."
        }, ct);

        return config;
    }

    public Task<SmtpConfiguration?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        _configRepo.GetByIdAsync(id, ct);

    public Task<IReadOnlyList<SmtpConfiguration>> GetAllAsync(CancellationToken ct = default) =>
        _configRepo.GetAllAsync(ct);

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await _connectionPool.InvalidateConfigurationAsync(id);
        await _configRepo.DeleteAsync(id, ct);
        await _deliveryRepo.AddAuditLogAsync(new EmailAuditLog
        {
            EventType = "SmtpConfigDeleted",
            EntityType = nameof(SmtpConfiguration),
            EntityId = id.ToString(),
            Details = $"Deleted SMTP configuration {id}."
        }, ct);
    }
}
