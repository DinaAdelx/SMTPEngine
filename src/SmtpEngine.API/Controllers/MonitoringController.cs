using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SmtpEngine.API.Contracts;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Infrastructure.Persistence;

namespace SmtpEngine.API.Controllers;

[ApiController]
[Authorize(Roles = "Admin,Operator")]
[Route("api/monitoring")]
public sealed class MonitoringController : ControllerBase
{
    private readonly SmtpEngineDbContext _db;
    private readonly IEmailDeliveryRepository _deliveryRepo;

    public MonitoringController(SmtpEngineDbContext db, IEmailDeliveryRepository deliveryRepo)
    {
        _db = db;
        _deliveryRepo = deliveryRepo;
    }

    [HttpGet("summary")]
    public async Task<ActionResult<MonitoringSummaryResponse>> GetSummary(
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        [FromQuery] Guid? configurationId,
        CancellationToken ct)
    {
        var messagesQuery = _db.EmailMessages.AsQueryable();
        var attemptsQuery = _db.EmailDeliveryAttempts.AsQueryable();

        if (fromUtc.HasValue)
        {
            messagesQuery = messagesQuery.Where(m => m.CreatedAtUtc >= fromUtc.Value);
            attemptsQuery = attemptsQuery.Where(a => a.StartedAtUtc >= fromUtc.Value);
        }
        if (toUtc.HasValue)
        {
            messagesQuery = messagesQuery.Where(m => m.CreatedAtUtc <= toUtc.Value);
            attemptsQuery = attemptsQuery.Where(a => a.StartedAtUtc <= toUtc.Value);
        }
        if (configurationId.HasValue)
        {
            messagesQuery = messagesQuery.Where(m => m.SmtpConfigurationId == configurationId.Value);
            attemptsQuery = attemptsQuery.Where(a => a.SmtpConfigurationId == configurationId.Value);
        }

        var messages = await messagesQuery.ToListAsync(ct);
        var attempts = await attemptsQuery.ToListAsync(ct);
        var configs = await _db.SmtpConfigurations.ToListAsync(ct);
        var pendingRetries = await _db.EmailQueue.CountAsync(q => q.Status == QueueItemStatus.RetryScheduled, ct);
        var dlqCount = await _db.DeadLetterMessages.CountAsync(d => d.RequeuedAtUtc == null, ct);

        var codeDistribution = attempts
            .Where(a => a.SmtpResponseCode.HasValue)
            .GroupBy(a => a.SmtpResponseCode!.Value)
            .ToDictionary(g => g.Key, g => g.Count());

        var configHealth = configs.Select(c =>
        {
            var cfgAttempts = attempts.Where(a => a.SmtpConfigurationId == c.Id).ToList();
            return new ConfigurationHealthDto(
                c.Id,
                c.Name,
                c.Host,
                c.IsEnabled,
                cfgAttempts.Count,
                cfgAttempts.Count(a => a.Outcome == EmailDeliveryStatus.AcceptedByServer),
                cfgAttempts.Count(a => a.Outcome != EmailDeliveryStatus.AcceptedByServer),
                cfgAttempts.Count > 0 ? cfgAttempts.Average(a => a.DurationMs) : 0);
        }).ToList();

        return Ok(new MonitoringSummaryResponse(
            TotalQueued: messages.Count(m => m.Status == EmailDeliveryStatus.Queued),
            AcceptedByServer: messages.Count(m => m.Status == EmailDeliveryStatus.AcceptedByServer),
            Failed: messages.Count(m => m.Status == EmailDeliveryStatus.Failed),
            Rejected: messages.Count(m => m.Status == EmailDeliveryStatus.Rejected),
            UnknownOutcome: messages.Count(m => m.Status == EmailDeliveryStatus.UnknownOutcome),
            PendingRetries: pendingRetries,
            DeadLettered: dlqCount,
            AverageSmtpProcessingTimeMs: attempts.Count > 0 ? attempts.Average(a => a.DurationMs) : 0,
            TotalDeliveryAttempts: attempts.Count,
            ConnectionFailures: attempts.Count(a => a.ErrorCategory == SmtpErrorCategory.Network),
            SmtpResponseCodes: codeDistribution,
            ConfigurationHealth: configHealth));
    }

    [HttpGet("attempts")]
    public async Task<IActionResult> GetAttempts(
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        [FromQuery] Guid? configurationId,
        [FromQuery] EmailDeliveryStatus? status,
        [FromQuery] string? recipient,
        [FromQuery] int take = 100,
        CancellationToken ct = default)
    {
        var attempts = await _deliveryRepo.QueryAttemptsAsync(fromUtc, toUtc, configurationId, status, recipient, take, ct);
        return Ok(attempts.Select(a => new DeliveryAttemptDto(
            a.Id, a.AttemptNumber, a.StartedAtUtc, a.CompletedAtUtc, a.DurationMs,
            a.Outcome, a.ErrorCategory, a.SmtpResponseCode, a.SmtpResponseMessage, a.ErrorMessage)));
    }
}
