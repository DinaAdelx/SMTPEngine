# Database Schema & Entity-Relationship Diagram

## Entity-Relationship Diagram (ERD)

```mermaid
erDiagram
    SMTPConfigurations ||--o{ EmailMessages : "routes"
    SMTPConfigurations ||--o{ EmailDeliveryAttempts : "used in"
    EmailMessages ||--o{ EmailRecipients : "has"
    EmailMessages ||--o{ EmailAttachments : "contains"
    EmailMessages ||--o{ EmailDeliveryAttempts : "tracks"
    EmailMessages ||--o| EmailQueue : "queued in"
    EmailMessages ||--o{ DeadLetterMessages : "moved to"

    SMTPConfigurations {
        guid Id PK
        string Name UK
        string Host
        int Port
        string Username
        string EncryptedPassword
        int TlsMode
        int AuthMechanism
        int ConnectionTimeoutMs
        int CommandTimeoutMs
        string SenderAddress
        long MaxMessageSizeBytes
        int MaxConcurrentConnections
        bool IsEnabled
        bool IsDefault
    }

    EmailMessages {
        guid Id PK
        string IdempotencyKey UK
        guid SmtpConfigurationId FK
        string FromAddress
        string Subject
        int Status
        int LastSmtpResponseCode
        datetime CreatedAtUtc
        datetime AcceptedAtUtc
    }

    EmailRecipients {
        guid Id PK
        guid EmailMessageId FK
        string Address
        string DisplayName
        int Type
    }

    EmailAttachments {
        guid Id PK
        guid EmailMessageId FK
        string FileName
        string ContentType
        blob Content
        long SizeBytes
        bool IsInline
        string ContentId
    }

    EmailDeliveryAttempts {
        guid Id PK
        guid EmailMessageId FK
        guid SmtpConfigurationId
        int AttemptNumber
        datetime StartedAtUtc
        long DurationMs
        int Outcome
        int ErrorCategory
        int SmtpResponseCode
        string ProtocolTranscript
    }

    EmailQueue {
        guid Id PK
        guid EmailMessageId FK
        guid SmtpConfigurationId
        int Status
        int RetryCount
        int MaxRetries
        datetime NextAttemptAtUtc
        string LockedByWorkerId
        datetime LockedUntilUtc
        guid VersionToken
    }

    DeadLetterMessages {
        guid Id PK
        guid EmailMessageId FK
        guid SmtpConfigurationId
        string FailureReason
        int ErrorCategory
        int LastSmtpResponseCode
        int RetryCount
        datetime MovedToDeadLetterAtUtc
        datetime RequeuedAtUtc
    }

    EmailAuditLogs {
        guid Id PK
        string EventType
        string EntityType
        string EntityId
        string Actor
        string Details
        datetime CreatedAtUtc
    }

    Users {
        guid Id PK
        string NormalizedEmail UK
        string FullName
        string PasswordHash
        string Role
        bool IsActive
        int FailedLoginAttempts
        datetime LockoutEndUtc
    }

    RefreshTokens {
        guid Id PK
        guid UserId FK
        string TokenHash UK
        datetime ExpiresAtUtc
        datetime RevokedAtUtc
        string ReplacedByTokenHash
    }

    RateLimitBuckets {
        guid Id PK
        guid SmtpConfigurationId
        datetime WindowMinuteUtc
        int RequestCount
    }
```

## Key Database Decisions

1. **Idempotency Constraint**: `EmailMessages.IdempotencyKey` has a unique index so duplicate API submissions with the same key return the existing record.
2. **Queue Polling Index**: `EmailQueue` has a composite index on `(Status, NextAttemptAtUtc)` so `ClaimBatchAsync` only scans due items.
3. **Optimistic Concurrency**: `EmailQueue.VersionToken` is configured as an EF Core concurrency token to prevent two workers from claiming the same row.
4. **Encrypted Credentials**: `SMTPConfigurations.EncryptedPassword` stores `v1:<base64(nonce+tag+ciphertext)>` encrypted via AES-256-GCM.
