using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Enums;

namespace SmtpEngine.Domain.Interfaces;

public interface IMimeMessageBuilder
{
    byte[] BuildMimeMessage(EmailMessage message);
}

public interface ICredentialProtector
{
    string Protect(string plainText);
    string Unprotect(string cipherText);
}

public interface IRetryPolicy
{
    bool ShouldRetry(SmtpErrorCategory category, int currentRetryCount, int maxRetries);
    TimeSpan CalculateDelay(int retryCount);
}
