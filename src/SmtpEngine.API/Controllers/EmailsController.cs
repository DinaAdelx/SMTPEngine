using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmtpEngine.API.Contracts;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.API.Controllers;

[ApiController]
[Authorize]
[Route("api/emails")]
public sealed class EmailsController : ControllerBase
{
    private readonly IEmailDeliveryService _deliveryService;

    public EmailsController(IEmailDeliveryService deliveryService)
    {
        _deliveryService = deliveryService;
    }

    [HttpPost("send")]
    public async Task<ActionResult<EmailStatusResponse>> Send([FromBody] SendEmailRequest request, CancellationToken ct)
    {
        var entity = MapToEntity(request);
        var result = await _deliveryService.SendEmailAsync(entity, request.QueueForBackground, ct);
        return Ok(MapToResponse(result));
    }

    [HttpPost("send-bulk")]
    public async Task<ActionResult<IReadOnlyList<EmailStatusResponse>>> SendBulk([FromBody] SendBulkRequest request, CancellationToken ct)
    {
        var entities = request.Messages.Select(MapToEntity).ToList();
        var results = await _deliveryService.SendBulkAsync(entities, request.QueueForBackground, ct);
        return Ok(results.Select(MapToResponse).ToList());
    }

    [HttpGet("{id:guid}/status")]
    public async Task<ActionResult<EmailStatusResponse>> GetStatus(Guid id, CancellationToken ct)
    {
        var msg = await _deliveryService.GetDeliveryStatusAsync(id, ct);
        if (msg == null) return NotFound();
        return Ok(MapToResponse(msg));
    }

    private static EmailMessage MapToEntity(SendEmailRequest req) => new()
    {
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
        Attachments = req.Attachments?.Select(a =>
        {
            var bytes = Convert.FromBase64String(a.Base64Content);
            return new EmailAttachment
            {
                FileName = a.FileName,
                ContentType = a.ContentType,
                Content = bytes,
                SizeBytes = bytes.Length,
                IsInline = a.IsInline,
                ContentId = a.ContentId
            };
        }).ToList() ?? new List<EmailAttachment>()
    };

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
