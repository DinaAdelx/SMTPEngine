using SmtpEngine.Domain.Enums;

namespace SmtpEngine.Domain.Exceptions;

public class SmtpProtocolException : Exception
{
    public int? ResponseCode { get; }
    public SmtpErrorCategory Category { get; }

    public SmtpProtocolException(string message, int? responseCode = null, SmtpErrorCategory category = SmtpErrorCategory.Permanent, Exception? innerException = null)
        : base(message, innerException)
    {
        ResponseCode = responseCode;
        Category = category;
    }
}

public class SmtpAuthenticationException : SmtpProtocolException
{
    public SmtpAuthenticationException(string message, int? responseCode = null, Exception? innerException = null)
        : base(message, responseCode, SmtpErrorCategory.Authentication, innerException)
    {
    }
}
