using System.Security.Claims;

namespace SmtpEngine.API.Security;

public static class UserContextHelper
{
    public static Guid? GetUserId(this ClaimsPrincipal user)
    {
        var raw = user.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(raw, out var id) ? id : null;
    }

    public static bool IsAdmin(this ClaimsPrincipal user) =>
        user.IsInRole("Admin");

    public static bool IsPrivilegedOperator(this ClaimsPrincipal user) =>
        user.IsInRole("Admin") || user.IsInRole("Operator");
}
