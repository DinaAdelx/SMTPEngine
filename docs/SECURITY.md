# Security Implementation

1. **TLS Certificate Validation**:
   - `TcpSmtpConnection` uses `SslStream` with `SslProtocols.Tls12 | SslProtocols.Tls13` and defaults to `X509RevocationMode.Online` (configurable via `SmtpConnectionPoolOptions.CertificateRevocationMode`).
   - Production defaults to strict OS X.509 chain & hostname validation (`certValidator = null`). Validation is never disabled to make a connection work.
   - `SmtpAuthenticator` refuses `AUTH PLAIN` and `AUTH LOGIN` whenever `!connection.IsTlsActive` (unless explicitly opted in via `allowInsecurePlaintextAuth`, which is `false` by default).

2. **Credential Encryption at Rest**:
   - `AesGcmCredentialProtector` encrypts SMTP passwords using **AES-256-GCM** (`v2:<keyId>:<base64(nonce+tag+ciphertext)>`) with key versioning for rotation and a fresh 96-bit random nonce per encryption.
   - **Fail-closed initialization**: No hardcoded fallback key exists. Startup fails with `InvalidOperationException` if `SMTP_ENGINE_MASTER_KEY` / `Encryption:MasterKey` is not configured.
   - API responses (`SmtpConfigResponse`) expose `HasPassword: bool` and never return plaintext or encrypted passwords.

3. **Zero Credential Exposure in Logs**:
   - `SmtpCommandExecutor` accepts a `redactedDisplay` parameter. `AUTH PLAIN` and `AUTH LOGIN` payloads are logged as `AUTH PLAIN [REDACTED]`, `[REDACTED USERNAME]`, and `[REDACTED PASSWORD]`.

4. **Header & CRLF Injection Prevention**:
   - `EmailSecurityValidator` and `MimeMessageBuilder` reject `\r`, `\n`, and `\0` in `FromAddress`, `Recipients`, `Subject`, `DisplayName`, `FileName`, `ContentType`, `ContentId`, and all custom headers.

5. **Attachment & Rate-Limiting Controls**:
   - Blocks dangerous executable extensions (`.exe`, `.bat`, `.cmd`, `.com`, `.scr`, `.pif`, `.vbs`, `.js`, `.msi`) and enforces per-attachment and total message size limits.
   - `SlidingWindowRateLimiter` enforces per-configuration emails-per-minute limits.

6. **Audit Logging**:
   - `EmailAuditLogs` records configuration changes, validations, email submissions, delivery attempts, DLQ transitions, user registrations, logins, lockouts, role changes, and queue state-transition failures.

7. **API Authentication, Ownership & Input Limits**:
   - **JWT Bearer Authentication**: HMAC-SHA256 access tokens (15-min expiry, `ClockSkew = TimeSpan.Zero`) with PBKDF2-HMAC-SHA256 password hashing (100,000 iterations), 5-attempt account lockout, and SHA-256-hashed rotating refresh tokens with reuse revocation. Fail-closed if `Jwt:Key` / `JWT_SIGNING_KEY` (< 32 bytes) is missing.
   - **Safe Admin Provisioning**: Public `/api/auth/register` always creates `User` accounts. Initial `Admin` creation uses one-time `/api/auth/bootstrap-admin` protected by `Auth:BootstrapToken` / `AUTH_BOOTSTRAP_TOKEN` and an atomic `Serializable` transaction.
   - **Resource Ownership & Roles**: `OwnerUserId` isolates emails, queue items, DLQ records, and configurations per user; operational queue/monitoring endpoints require `Admin` or `Operator`.
   - **Request & Payload Limits**: 30 MB Kestrel body cap, 1 MB body text cap, 10 attachments max (10 MB each / 20 MB total), 100 recipients max, 100-message bulk cap, path-traversal filename checks, MIME type validation, endpoint rate limiting (`auth-policy`, `send-policy`), and `ProblemDetails` error responses.
