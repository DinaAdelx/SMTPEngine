# SmtpEngine

A standalone, protocol-level SMTP Engine built from scratch in C# and .NET 8 using Clean Architecture. It implements TCP/TLS networking (`TcpClient`, `NetworkStream`, `SslStream`), SMTP command sequencing, authentication (`AUTH PLAIN`, `AUTH LOGIN`), RFC-compliant MIME message construction, connection pooling, EF Core persistence, and a resilient background retry/DLQ worker — **without** MailKit, AWS SES SDK, SendGrid, or any third-party SMTP wrapper.

## Solution Structure

- `src/SmtpEngine.Domain` — Entities, enums, domain exceptions, and core abstractions (`ISmtpClient`, `ISmtpConnection`, `IMimeMessageBuilder`, `IEmailQueue`, etc.).
- `src/SmtpEngine.Application` — Delivery orchestration, exponential backoff retry policy, security/CRLF validation, rate limiting, and queue processor.
- `src/SmtpEngine.Infrastructure` — Raw TCP/TLS SMTP client, response parser, authenticators, connection pool, MIME builder, AES-256-GCM credential protector, and EF Core SQLite persistence + migrations.
- `src/SmtpEngine.API` — ASP.NET Core Web API with Swagger, configuration management, email sending, queue/DLQ operations, and monitoring endpoints.
- `src/SmtpEngine.Worker` — Hosted `BackgroundService` (`EmailQueueWorker`) for asynchronous batch processing and retries.
- `tests/SmtpEngine.Tests` — In-process `FakeSmtpServer` and automated tests covering scenarios **T01–T25** plus performance benchmarks.

## Prerequisites

- .NET 8.0 SDK (or newer)

## Quick Start

1. **Build the solution:**
   ```bash
   dotnet build
   ```

2. **Run all automated tests (T01–T25 + performance benchmark):**
   ```bash
   dotnet test
   ```

3. **Run the Web API (with Swagger UI):**
   ```bash
   dotnet run --project src/SmtpEngine.API
   ```

4. **Run the Background Queue Worker:**
   ```bash
   dotnet run --project src/SmtpEngine.Worker
   ```

5. **Run the optional Real SMTP Provider integration test:**
   Set environment variables and run `dotnet test`:
   ```powershell
   $env:SMTP_TEST_HOST="smtp.example.com"
   $env:SMTP_TEST_PORT="587"
   $env:SMTP_TEST_USER="user@example.com"
   $env:SMTP_TEST_PASS="app-password"
   $env:SMTP_TEST_TO="recipient@example.com"
   dotnet test --filter RealSmtpProvider
   ```

## Documentation

- [Architecture & Technical Decisions](docs/ARCHITECTURE.md)
- [SMTP Protocol Conversation & Sequence Diagram](docs/SMTP_PROTOCOL.md)
- [Database Schema & ERD](docs/DATABASE_ERD.md)
- [Security Implementation](docs/SECURITY.md)
- [API Reference & Deployment Guide](docs/API_AND_DEPLOYMENT.md)
- [Test Execution & Performance Report](docs/TEST_AND_PERFORMANCE_REPORT.md)
