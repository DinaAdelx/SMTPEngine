using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmtpEngine.API.Contracts;
using SmtpEngine.API.Security;
using SmtpEngine.Application.Services;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Domain.Models;

namespace SmtpEngine.API.Controllers;

[ApiController]
[Authorize]
[Route("api/configurations")]
public sealed class ConfigurationsController : ControllerBase
{
    private readonly SmtpConfigurationService _configService;
    private readonly IEmailDeliveryService _deliveryService;

    public ConfigurationsController(SmtpConfigurationService configService, IEmailDeliveryService deliveryService)
    {
        _configService = configService;
        _deliveryService = deliveryService;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<SmtpConfigResponse>>> GetAll(CancellationToken ct)
    {
        var list = await _configService.GetAllAsync(ct);
        if (!User.IsPrivilegedOperator())
        {
            var userId = User.GetUserId();
            list = list.Where(c => c.OwnerUserId == null || c.OwnerUserId == userId).ToList();
        }
        return Ok(list.Select(Map).ToList());
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<SmtpConfigResponse>> GetById(Guid id, CancellationToken ct)
    {
        var cfg = await _configService.GetByIdAsync(id, ct);
        if (cfg == null) return NotFound();
        if (!User.IsPrivilegedOperator() && cfg.OwnerUserId != null && cfg.OwnerUserId != User.GetUserId())
            return NotFound();

        return Ok(Map(cfg));
    }

    [HttpPost]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<SmtpConfigResponse>> Create([FromBody] CreateSmtpConfigRequest req, CancellationToken ct)
    {
        var entity = new SmtpConfiguration
        {
            Name = req.Name,
            Host = req.Host,
            Port = req.Port,
            Username = req.Username,
            TlsMode = req.TlsMode,
            AuthMechanism = req.AuthMechanism,
            ConnectionTimeoutMs = req.ConnectionTimeoutMs > 0 ? req.ConnectionTimeoutMs : 15000,
            CommandTimeoutMs = req.CommandTimeoutMs > 0 ? req.CommandTimeoutMs : 15000,
            SenderAddress = req.SenderAddress,
            SenderDisplayName = req.SenderDisplayName,
            MaxMessageSizeBytes = req.MaxMessageSizeBytes > 0 ? req.MaxMessageSizeBytes : 25 * 1024 * 1024,
            MaxConcurrentConnections = req.MaxConcurrentConnections > 0 ? req.MaxConcurrentConnections : 5,
            IsEnabled = req.IsEnabled,
            IsDefault = req.IsDefault
        };

        var created = await _configService.CreateAsync(entity, req.Password, ct);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, Map(created));
    }

    [HttpPut("{id:guid}")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<SmtpConfigResponse>> Update(Guid id, [FromBody] CreateSmtpConfigRequest req, CancellationToken ct)
    {
        var existing = await _configService.GetByIdAsync(id, ct);
        if (existing == null) return NotFound();

        existing.Name = req.Name;
        existing.Host = req.Host;
        existing.Port = req.Port;
        existing.Username = req.Username;
        existing.TlsMode = req.TlsMode;
        existing.AuthMechanism = req.AuthMechanism;
        existing.ConnectionTimeoutMs = req.ConnectionTimeoutMs;
        existing.CommandTimeoutMs = req.CommandTimeoutMs;
        existing.SenderAddress = req.SenderAddress;
        existing.SenderDisplayName = req.SenderDisplayName;
        existing.MaxMessageSizeBytes = req.MaxMessageSizeBytes;
        existing.MaxConcurrentConnections = req.MaxConcurrentConnections;
        existing.IsEnabled = req.IsEnabled;
        existing.IsDefault = req.IsDefault;

        var updated = await _configService.UpdateAsync(existing, req.Password, ct);
        return Ok(Map(updated));
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await _configService.DeleteAsync(id, ct);
        return NoContent();
    }

    [HttpPost("{id:guid}/validate")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<ActionResult<SmtpValidationResult>> Validate(Guid id, CancellationToken ct)
    {
        var result = await _deliveryService.ValidateSmtpConfigurationAsync(id, ct);
        return Ok(result);
    }

    private static SmtpConfigResponse Map(SmtpConfiguration c) => new(
        c.Id, c.Name, c.Host, c.Port, c.Username,
        HasPassword: !string.IsNullOrEmpty(c.EncryptedPassword),
        c.TlsMode, c.AuthMechanism, c.ConnectionTimeoutMs, c.CommandTimeoutMs,
        c.SenderAddress, c.SenderDisplayName, c.MaxMessageSizeBytes, c.MaxConcurrentConnections,
        c.IsEnabled, c.IsDefault, c.CreatedAtUtc, c.UpdatedAtUtc);
}
