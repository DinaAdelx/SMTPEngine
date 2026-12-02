using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SmtpEngine.API.Contracts;
using SmtpEngine.API.Security;
using SmtpEngine.Application.Services;
using SmtpEngine.Application.Validation;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.API.Controllers;

[ApiController]
[Authorize]
[Route("api/emails")]
public sealed class EmailsController : ControllerBase
{
    private readonly IEmailDeliveryService _deliveryService;
    private readonly SmtpConfigurationService _configService;
    private readonly EmailSecurityValidator _validator;

    public EmailsController(
        IEmailDeliveryService deliveryService,
        SmtpConfigurationService configService,
        EmailSecurityValidator validator)
    {
        _deliveryService = deliveryService;
        _configService = configService;
        _validator = validator;
    }

    [HttpPost("send")]
    [EnableRateLimiting("send-policy")]
    public async Task<ActionResult<EmailStatusResponse>> Send([FromBody] SendEmailRequest request, CancellationToken ct)
    {
        var userId = User.GetUserId();
        if (request.SmtpConfigurationId.HasValue && !await CanUseConfigurationAsync(request.SmtpConfigurationId.Value, userId, ct))
            return Forbid();

        if (!TryMapToEntity(request, userId, out var entity, out var error))
            return BadRequest(new { error });

        try
        {
            var result = await _deliveryService.SendEmailAsync(entity!, request.QueueForBackground, ct);
            return Ok(MapToResponse(result));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("send-bulk")]
    [EnableRateLimiting("send-policy")]
    public async Task<ActionResult<IReadOnlyList<EmailStatusResponse>>> SendBulk([FromBody] SendBulkRequest request, CancellationToken ct)
    {
        if (request.Messages == null || request.Messages.Count == 0)
            return BadRequest(new { error = "At least one message is required." });

        if (request.Messages.Count > _validator.MaxBulkBatchSize)
            return BadRequest(new { error = $"Bulk batch size ({request.Messages.Count}) exceeds maximum allowed ({_validator.MaxBulkBatchSize})." });

        var userId = User.GetUserId();
        var entities = new List<EmailMessage>(request.Messages.Count);

        foreach (var msgReq in request.Messages)
        {
            if (msgReq.SmtpConfigurationId.HasValue && !await CanUseConfigurationAsync(msgReq.SmtpConfigurationId.Value, userId, ct))
                return Forbid();

            if (!TryMapToEntity(msgReq, userId, out var entity, out var error))
                return BadRequest(new { error });

            entities.Add(entity!);
        }

        try
        {
            var results = await _deliveryService.SendBulkAsync(entities, request.QueueForBackground, ct);
            return Ok(results.Select(MapToResponse).ToList());
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("{id:guid}/status")]
    public async Task<ActionResult<EmailStatusResponse>> GetStatus(Guid id, CancellationToken ct)
    {
        var msg = await _deliveryService.GetDeliveryStatusAsync(id, ct);
        if (msg == null) return NotFound();

        if (!User.IsPrivilegedOperator() && msg.OwnerUserId != User.GetUserId())
            return NotFound();

        return Ok(MapToResponse(msg));
    }

    private async Task<bool> CanUseConfigurationAsync(Guid configurationId, Guid? userId, CancellationToken ct)
    {
        if (User.IsPrivilegedOperator()) return true;
        var cfg = await _configService.GetByIdAsync(configurationId, ct);
        return cfg != null && (cfg.OwnerUserId == null || cfg.OwnerUserId == userId);
    }

    private static bool TryMapToEntity(SendEmailRequest req, Guid? ownerUserId, out EmailMessage? message, out string? error)
    {
        message = null;
        error = null;

        var attachments = new List<EmailAttachment>();
        if (req.Attachments != null)
        {
            foreach (var a in req.Attachments)
            {
                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(a.Base64Content ?? string.Empty);
                }
                catch (FormatException)
                {
                    error = $"Attachment '{a.FileName}' contains malformed Base64 content.";
                    return false;
                }

                attachments.Add(new EmailAttachment
                {
                    FileName = a.FileName,
                    ContentType = a.ContentType,
                    Content = bytes,
                    SizeBytes = bytes.Length,
                    IsInline = a.IsInline,
                    ContentId = a.ContentId
                });
            }
        }

        message = new EmailMessage
        {
            OwnerUserId = ownerUserId,
            IdempotencyKey = req.IdempotencyKey,
            SmtpConfigurationId = req.SmtpConfigurationId,
            FromAddress = req.FromAddress ?? string.Empty,
            FromDisplayName = req.FromDisplayName,
            Subject = req.Subject,
            TextBody = req.TextBody,
            HtmlBody = req.HtmlBody,
            CustomHeadersJson = req.CustomHeaders != null ? JsonSerializer.Serialize(req.CustomHeaders) : null,
            Recipients = req.Recipients.Select(r => new EmailRecipient
            {
                Address = r.Address,
                DisplayName = r.DisplayName,
                Type = r.Type
            }).ToList(),
            Attachments = attachments
        };
        return true;
    }

    private static EmailStatusResponse MapToResponse(EmailMessage m) => new(
        m.Id,
        m.IdempotencyKey,
        m.SmtpConfigurationId,
        m.FromAddress,
        m.Subject,
        m.Status,
        m.LastSmtpResponseCode,
        m.LastSmtpResponseMessage,
        m.CreatedAtUtc,
        m.AcceptedAtUtc,
        m.Recipients.Select(r => new RecipientStatusDto(
            r.Address, r.Type, r.DeliveryOutcome, r.SmtpResponseCode, r.SmtpResponseMessage)).ToList(),
        m.DeliveryAttempts.Select(a => new DeliveryAttemptDto(
            a.Id, a.AttemptNumber, a.StartedAtUtc, a.CompletedAtUtc, a.DurationMs,
            a.Outcome, a.ErrorCategory, a.SmtpResponseCode, a.SmtpResponseMessage, a.ErrorMessage)).ToList());
}
