# Architecture & Technical Decisions

## Clean Architecture Layers

1. **Domain (`SmtpEngine.Domain`)**: Zero external dependencies. Defines entities (`SmtpConfiguration`, `EmailMessage`, `EmailRecipient`, `EmailAttachment`, `EmailDeliveryAttempt`, `EmailQueueItem`, `DeadLetterMessage`, `EmailAuditLog`), enums, and interfaces.
2. **Application (`SmtpEngine.Application`)**: Orchestrates delivery (`EmailDeliveryService`), background queue processing (`EmailQueueProcessor`), validation (`EmailSecurityValidator`), rate limiting (`SlidingWindowRateLimiter`), and retry policy (`ExponentialBackoffRetryPolicy`).
3. **Infrastructure (`SmtpEngine.Infrastructure`)**: Implements raw TCP/TLS SMTP (`TcpSmtpConnection`, `SmtpResponseParser`, `SmtpCommandExecutor`, `SmtpAuthenticator`, `SmtpClient`, `SmtpConnectionPool`), `MimeMessageBuilder`, `AesGcmCredentialProtector`, and EF Core SQLite repositories.
4. **Presentation / Hosts (`SmtpEngine.API` & `SmtpEngine.Worker`)**: REST API with Swagger and hosted `BackgroundService` worker.

## Key Technical Decisions

### 1. Connection Reuse vs. New Connection per Message
- **Trade-off**: Opening a new TCP + TLS + AUTH handshake for every email adds 3–6 network round-trips (100–500ms+ latency) and risks hitting provider connection-rate limits. Conversely, holding idle connections indefinitely risks stale sockets and server idle disconnects.
- **Implementation**: `SmtpConnectionPool` enforces both a global `SemaphoreSlim` (`GlobalMaxConcurrentConnections`) and a per-configuration `SemaphoreSlim` (`MaxConcurrentConnections`). Idle connections within `IdleTimeout` are health-checked with `NOOP` before reuse; if `NOOP` fails or an error occurs mid-transaction, `RSET` is attempted or the socket is disposed.

### 2. Handling Connection Loss After `DATA` Submission
- **Problem**: Once the client sends `\r\n.\r\n`, the SMTP server may have already accepted and queued the message for delivery even if the TCP connection drops before the `250 OK` response reaches the client. Blindly retrying would send duplicate emails.
- **Implementation**: `SmtpClient` tracks `dataTerminatorSent = true` right before writing the `.` terminator. If an `IOException`, `SocketException`, or `TimeoutException` occurs after that point, the outcome is classified as `EmailDeliveryStatus.UnknownOutcome` (`SmtpErrorCategory.UnknownOutcome`). `ExponentialBackoffRetryPolicy.ShouldRetry` explicitly returns `false` for `UnknownOutcome` and moves it to manual inspection/DLQ rather than auto-retrying.

### 3. Idempotency & Multi-Worker Concurrency
- **Submission Idempotency**: `EmailMessages.IdempotencyKey` has a unique index. Re-submitting the same key returns the existing `EmailMessage` without re-queuing.
- **Worker Locking**: `EmailQueueRepository.ClaimBatchAsync` uses a `VersionToken` concurrency token and `LockedByWorkerId` / `LockedUntilUtc` lease so multiple workers never claim the same `EmailQueueItem`. Additionally, `EmailQueueProcessor` checks `message.Status == EmailDeliveryStatus.AcceptedByServer` before sending.

### 4. SMTP Acceptance vs. Inbox Delivery
- A `250 OK` response from an SMTP server means the relay accepted responsibility for the message — **not** that it reached the recipient's inbox. Therefore, successful SMTP transactions are recorded as `EmailDeliveryStatus.AcceptedByServer`, never "Delivered".
