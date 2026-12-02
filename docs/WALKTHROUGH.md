# Step-by-Step Walkthrough: Sending Your First Email

This guide walks you through configuring **SmtpEngine** with SQL Server, starting the API and Worker, registering an SMTP configuration, validating the connection, and sending an email.

---

## Step 1: Configure Your SQL Server Connection String

Update `ConnectionStrings.DefaultConnection` in both `appsettings.json` files:

- `src/SmtpEngine.API/appsettings.json`
- `src/SmtpEngine.Worker/appsettings.json`

```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Server=YOUR_SERVER;Database=SmtpEngineDb;Trusted_Connection=True;TrustServerCertificate=True;"
  }
}
```

> **Note:** On startup, both `SmtpEngine.API` and `SmtpEngine.Worker` automatically run `await db.Database.MigrateAsync()`, which creates `SmtpEngineDb` and all tables if they do not exist yet.

Set your required encryption and JWT signing keys (at least 32 characters each):
```powershell
$env:SMTP_ENGINE_MASTER_KEY="your-secret-encryption-key-32chars!"
$env:JWT_SIGNING_KEY="your-secret-jwt-signing-key-32chars!"
```

---

## Step 2: Start the API (and Worker for Queued Emails)

1. **Start `SmtpEngine.API`** (from Visual Studio `F5` or CLI):
   ```powershell
   dotnet run --project src/SmtpEngine.API
   ```
   Open Swagger UI in your browser: `http://localhost:5280/swagger`

2. *(Optional, required if sending with `"queueForBackground": true`)* **Start `SmtpEngine.Worker`** in a second terminal:
   ```powershell
   dotnet run --project src/SmtpEngine.Worker
   ```

---

## Step 2.5: Provision Admin & Authenticate (JWT)

1. *(First-time setup only)* Set `Auth:BootstrapToken` (or `$env:AUTH_BOOTSTRAP_TOKEN`) and call `POST /api/auth/bootstrap-admin`:
   ```json
   {
     "email": "admin@example.com",
     "fullName": "Admin User",
     "password": "AdminPassword1!",
     "bootstrapToken": "your-bootstrap-token"
   }
   ```
   *(Public `POST /api/auth/register` always creates standard `User` accounts. Once an `Admin` exists, `bootstrap-admin` is permanently disabled.)*
2. Copy `accessToken` from the response (or from `POST /api/auth/login`).
3. In Swagger UI, click **Authorize** (top right) and paste your `accessToken`.
   *(To rotate an expired access token, call `POST /api/auth/refresh` with your `refreshToken`.)*

---

## Step 3: Create an SMTP Configuration

Send a `POST /api/configurations` request in Swagger (or `curl`/PowerShell).

### Enum Reference
- **`tlsMode`**: `0` = `None`, `1` = `StartTls`, `2` = `ImplicitTls`
- **`authMechanism`**: `0` = `None`, `1` = `Plain`, `2` = `Login`

### Option A: Gmail SMTP (App Password Required)
```json
{
  "name": "Gmail",
  "host": "smtp.gmail.com",
  "port": 587,
  "username": "your-email@gmail.com",
  "password": "your-16-char-app-password",
  "tlsMode": 1,
  "authMechanism": 2,
  "connectionTimeoutMs": 15000,
  "commandTimeoutMs": 15000,
  "senderAddress": "your-email@gmail.com",
  "senderDisplayName": "SmtpEngine",
  "maxMessageSizeBytes": 26214400,
  "maxConcurrentConnections": 5,
  "isEnabled": true,
  "isDefault": true
}
```

### Option B: Local Dev SMTP Server (e.g., smtp4dev / Papercut / MailHog)
```json
{
  "name": "LocalDev",
  "host": "localhost",
  "port": 25,
  "username": null,
  "password": null,
  "tlsMode": 0,
  "authMechanism": 0,
  "connectionTimeoutMs": 15000,
  "commandTimeoutMs": 15000,
  "senderAddress": "noreply@localhost.test",
  "senderDisplayName": "Local Dev",
  "maxMessageSizeBytes": 26214400,
  "maxConcurrentConnections": 5,
  "isEnabled": true,
  "isDefault": true
}
```

Copy the returned `id` (e.g., `"3fa85f64-5717-4562-b3fc-2c963f66afa6"`).

---

## Step 4: Validate the SMTP Connection

Call `POST /api/configurations/{id}/validate` using the `id` from Step 3.

You should see `"isValid": true` along with the redacted SMTP protocol transcript (`220`, `EHLO`, `STARTTLS`, `AUTH LOGIN`, `NOOP`, `QUIT`).

---

## Step 5: Send an Email

Call `POST /api/emails/send`:

### Recipient `type` Reference
- `0` = `To`
- `1` = `Cc`
- `2` = `Bcc`

### Example Request (Immediate Send)
Set `"queueForBackground": false` to send immediately and get the SMTP result in the response, or `true` to enqueue it for `SmtpEngine.Worker`.

```json
{
  "fromAddress": null,
  "fromDisplayName": null,
  "subject": "Hello from SmtpEngine",
  "textBody": "This is the plain-text version.",
  "htmlBody": "<h1>Hello!</h1><p>This is an <b>HTML</b> email sent from SmtpEngine.</p>",
  "recipients": [
    {
      "address": "recipient@example.com",
      "displayName": "Test Recipient",
      "type": 0
    }
  ],
  "attachments": [],
  "customHeaders": {
    "X-App-Source": "SmtpEngine-Walkthrough"
  },
  "smtpConfigurationId": null,
  "idempotencyKey": "walkthrough-test-001",
  "queueForBackground": false
}
```

- Leaving `smtpConfigurationId` as `null` uses your default enabled configuration (`isDefault: true`).
- Leaving `fromAddress` as `null` uses the configuration's `senderAddress`.
- A successful response has `"status": 2` (`AcceptedByServer`) and `"lastSmtpResponseCode": 250`.

---

## Step 6: Check Delivery Status & Monitoring

1. **Per-message status & attempts:**
   `GET /api/emails/{messageId}/status`

2. **Dashboard summary:**
   `GET /api/monitoring/summary`

3. **Dead Letter Queue (if any permanent failures occur):**
   `GET /api/dlq`
   To manually retry a failed message: `POST /api/dlq/{messageId}/retry`
