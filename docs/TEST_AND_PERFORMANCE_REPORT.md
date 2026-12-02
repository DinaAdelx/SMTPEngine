# Test Execution & Performance Report

## Test Suite Summary

- **Command**: `dotnet test --verbosity normal`
- **Result**: **Passed** — Total tests: 36, Passed: 35, Skipped: 1 (`RealSmtpProvider_WhenConfiguredViaEnvironment_DeliversEmail` when env vars are unset), Failed: 0
- **Total Test Execution Time**: 13.5337 seconds
- **Build**: 0 Errors (note: `SmtpEngine.API` was running in Visual Studio 2022 during the build, locking copy to `SmtpEngine.API/bin`)

## Scenario Coverage (T01–T25)

| ID | Scenario | Test Method | Result |
|----|----------|-------------|--------|
| T01 | Successful SMTP connection | `T01_SuccessfulSmtpConnection` | Passed |
| T02 | EHLO response parsing | `T02_EhloResponseParsing` | Passed |
| T03 | Multiline SMTP response parsing | `T03_MultilineSmtpResponseParsing` | Passed |
| T04 | Successful STARTTLS negotiation | `T04_SuccessfulStartTlsNegotiation` | Passed |
| T05 | Invalid TLS certificate | `T05_InvalidTlsCertificate_ShouldFailValidation` | Passed |
| T06 | Successful AUTH LOGIN (+ no credential logging) | `T06_SuccessfulAuthLogin_AndCredentialsNeverLogged` | Passed |
| T07 | Failed authentication | `T07_FailedAuthentication_ShouldReturnAuthError` | Passed |
| T08 | Successful email delivery | `T08_SuccessfulEmailDelivery` | Passed |
| T09 | Multiple recipients (To/Cc/Bcc) | `T09_MultipleRecipients_ToCcBcc` | Passed |
| T10 | HTML and plain-text email | `T10_HtmlAndPlainTextEmail` | Passed |
| T11 | Attachment & inline image delivery | `T11_AttachmentAndInlineImageDelivery` | Passed |
| T12 | UTF-8 and Arabic subject/body | `T12_Utf8AndArabicSubjectAndBody` | Passed |
| T13, T17 | SMTP 450 & retry after transient failure | `T13_And_T17_Smtp450Transient_RetryWorkerPicksUpAndSucceeds` | Passed |
| T14, T18 | SMTP 550 & no retry after permanent failure | `T14_And_T18_Smtp550Permanent_NotRetriedAutomatically` | Passed |
| T15 | SMTP connection timeout | `T15_SmtpConnectionTimeout` | Passed |
| T16, T25 | Connection lost during DATA & unknown outcome | `T16_And_T25_ConnectionLostAfterData_ReturnsUnknownOutcomeAndDoesNotRetry` | Passed |
| T19 | Duplicate queue processing | `T19_DuplicateQueueProcessing_PreventedByIdempotencyAndLocking` | Passed |
| T20 | Dead Letter Queue processing & manual retry | `T20_DeadLetterQueueProcessing_AndManualRetry` | Passed |
| T21 | Header injection attempt | `T21_HeaderInjectionAttempt_ShouldBeRejected` | Passed |
| T22 | Concurrent email processing (4 workers) | `T22_ConcurrentEmailProcessing_MultipleWorkers` | Passed |
| T23 | SMTP configuration isolation | `T23_SmtpConfigurationIsolation` | Passed |
| T24 | Maximum message size exceeded | `T24_MaximumMessageSizeExceeded` | Passed |

## Performance Benchmark

- **Test**: `PerformanceBenchmark_ConnectionReuseThroughput`
- **Workload**: 50 sequential email deliveries through `EmailDeliveryService` + `SmtpConnectionPool` against `FakeSmtpServer`
- **Observed Result**: Passed in ~2s, reusing pooled TCP connections (`server.ConnectionCount < 50`).

## Real SMTP Provider Integration Test

- **Test**: `RealSmtpProvider_WhenConfiguredViaEnvironment_DeliversEmail`
- **Behavior**: Reads `SMTP_TEST_HOST`, `SMTP_TEST_PORT`, `SMTP_TEST_USER`, `SMTP_TEST_PASS`, and `SMTP_TEST_TO` from environment variables. When unset, returns without failing so CI/local runs remain deterministic; when configured, connects to the live SMTP server using STARTTLS/ImplicitTLS and AUTH LOGIN.
