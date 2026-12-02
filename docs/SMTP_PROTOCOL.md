# SMTP Protocol Conversation & Sequence Diagram

## Protocol Sequence Diagram (STARTTLS + AUTH LOGIN)

```mermaid
sequenceDiagram
    participant Client as SmtpEngine (TcpSmtpConnection)
    participant Server as Remote SMTP Server

    Client->>Server: TCP Connect (port 587)
    Server-->>Client: 220 smtp.example.com ESMTP ready
    Client->>Server: EHLO localhost
    Server-->>Client: 250-smtp.example.com Hello<br/>250-STARTTLS<br/>250-AUTH PLAIN LOGIN<br/>250 SIZE 35882577
    Client->>Server: STARTTLS
    Server-->>Client: 220 2.0.0 Ready to start TLS
    Note over Client,Server: SslStream TLS 1.2/1.3 Handshake + Cert Validation
    Client->>Server: EHLO localhost
    Server-->>Client: 250-smtp.example.com Hello<br/>250-AUTH PLAIN LOGIN<br/>250 8BITMIME
    Client->>Server: AUTH LOGIN
    Server-->>Client: 334 VXNlcm5hbWU6
    Client->>Server: [REDACTED USERNAME]
    Server-->>Client: 334 UGFzc3dvcmQ6
    Client->>Server: [REDACTED PASSWORD]
    Server-->>Client: 235 2.7.0 Authentication successful
    Client->>Server: MAIL FROM:<sender@example.com>
    Server-->>Client: 250 2.1.0 Sender OK
    Client->>Server: RCPT TO:<recipient@example.com>
    Server-->>Client: 250 2.1.5 Recipient OK
    Client->>Server: DATA
    Server-->>Client: 354 End data with <CR><LF>.<CR><LF>
    Client->>Server: <RFC 5322 / MIME Payload with Dot-Stuffing>\r\n.\r\n
    Server-->>Client: 250 2.0.0 OK queued
    Client->>Server: QUIT
    Server-->>Client: 221 2.0.0 Bye
```

## Example Redacted Transcript

```text
S: 220 localhost FakeSmtpServer ESMTP ready
C: EHLO localhost
S: 250-localhost Hello
S: 250-STARTTLS
S: 250-AUTH PLAIN LOGIN
S: 250 8BITMIME
C: STARTTLS
S: 220 2.0.0 Ready to start TLS
C: EHLO localhost
S: 250-localhost Hello
S: 250-AUTH PLAIN LOGIN
S: 250 8BITMIME
C: AUTH LOGIN
S: 334 VXNlcm5hbWU6
C: [REDACTED USERNAME]
S: 334 UGFzc3dvcmQ6
C: [REDACTED PASSWORD]
S: 235 2.7.0 Authentication successful
C: MAIL FROM:<sender@example.com>
S: 250 2.1.0 Sender OK
C: RCPT TO:<recipient@example.com>
S: 250 2.1.5 Recipient OK
C: DATA
S: 354 End data with <CR><LF>.<CR><LF>
C: <MIME payload: 1024 bytes>
S: 250 2.0.0 OK queued as fake-id
```
