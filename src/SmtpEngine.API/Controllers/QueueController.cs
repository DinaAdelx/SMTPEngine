using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmtpEngine.API.Security;
using SmtpEngine.Domain.Enums;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.API.Controllers;

[ApiController]
[Authorize]
[Route("api")]
public sealed class QueueController : ControllerBase
{
    private readonly IEmailQueue _queue;

    public QueueController(IEmailQueue queue)
    {
        _queue = queue;
    }

    [HttpGet("queue")]
    public async Task<IActionResult> GetQueue([FromQuery] QueueItemStatus? status, [FromQuery] int take = 100, CancellationToken ct = default)
    {
        Guid? ownerFilter = User.IsPrivilegedOperator() ? null : User.GetUserId();
        var items = await _queue.GetQueueItemsAsync(status, ownerFilter, take, ct);
        return Ok(items);
    }

    [HttpPost("queue/{messageId:guid}/retry")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<IActionResult> ManualRetry(Guid messageId, CancellationToken ct)
    {
        var ok = await _queue.ManualRetryAsync(messageId, ct);
        return ok ? Ok(new { messageId, status = "Requeued" }) : Conflict("Message is not eligible for manual retry.");
    }

    [HttpPost("queue/{messageId:guid}/cancel")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<IActionResult> Cancel(Guid messageId, CancellationToken ct)
    {
        var ok = await _queue.CancelAsync(messageId, ct);
        return ok ? Ok(new { messageId, status = "Cancelled" }) : BadRequest("Message cannot be cancelled.");
    }

    [HttpGet("dlq")]
    public async Task<IActionResult> GetDeadLetters([FromQuery] int take = 100, CancellationToken ct = default)
    {
        Guid? ownerFilter = User.IsPrivilegedOperator() ? null : User.GetUserId();
        var items = await _queue.GetDeadLetterMessagesAsync(ownerFilter, take, ct);
        return Ok(items);
    }

    [HttpPost("dlq/{messageId:guid}/retry")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<IActionResult> RetryDeadLetter(Guid messageId, CancellationToken ct)
    {
        var ok = await _queue.ManualRetryAsync(messageId, ct);
        return ok ? Ok(new { messageId, status = "RequeuedFromDlq" }) : NotFound();
    }
}
