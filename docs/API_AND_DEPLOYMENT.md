# API Reference & Deployment Guide

## REST API Endpoints (`SmtpEngine.API`)

### SMTP Configurations
- `GET /api/configurations` — List all configurations (passwords omitted).
- `GET /api/configurations/{id}` — Get configuration details.
- `POST /api/configurations` — Create a new SMTP configuration (encrypts password at rest).
- `PUT /api/configurations/{id}` — Update configuration and invalidate pooled connections.
- `DELETE /api/configurations/{id}` — Delete configuration.
- `POST /api/configurations/{id}/validate` — Test TCP, TLS/STARTTLS, and SMTP authentication.

### Email Delivery
- `POST /api/emails/send` — Send immediately (`queueForBackground: false`) or enqueue (`queueForBackground: true`). Supports `IdempotencyKey`, `To`/`Cc`/`Bcc`, HTML/Text, inline images, and attachments.
- `POST /api/emails/send-bulk` — Submit a batch of emails.
- `GET /api/emails/{id}/status` — Get message status (`Queued`, `Processing`, `AcceptedByServer`, `Rejected`, `Failed`, `UnknownOutcome`, `DeadLettered`) and full attempt history.

### Queue & Dead Letter Queue
- `GET /api/queue?status=Pending&take=100` — Inspect queue items.
- `POST /api/queue/{messageId}/retry` — Manually retry a queued/failed message.
- `POST /api/queue/{messageId}/cancel` — Cancel a pending message.
- `GET /api/dlq?take=100` — List dead-lettered messages.
- `POST /api/dlq/{messageId}/retry` — Requeue a dead-lettered message.

### Monitoring & Reporting
- `GET /api/monitoring/summary?fromUtc=...&toUtc=...&configurationId=...` — Queued, accepted, failed, rejected, unknown, pending retries, DLQ counts, average SMTP latency, response code distribution, and per-configuration health.
- `GET /api/monitoring/attempts?fromUtc=...&toUtc=...&configurationId=...&status=...&recipient=...` — Filtered delivery attempt logs.

## Configuration & Deployment

1. Set the encryption master key in production:
   ```bash
   export SMTP_ENGINE_MASTER_KEY="your-strong-32-byte-secret-key"
   ```
2. Configure `ConnectionStrings:DefaultConnection` in `appsettings.json` (defaults to SQLite `Data Source=smtpengine.db`).
3. Run `SmtpEngine.API` and `SmtpEngine.Worker` (multiple `SmtpEngine.Worker` instances can run concurrently against the same database).
