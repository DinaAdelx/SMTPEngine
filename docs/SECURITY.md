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
   - `EmailAuditLogs` records configuration changes, validations, email submissions, delivery attempts, and DLQ transitions.
