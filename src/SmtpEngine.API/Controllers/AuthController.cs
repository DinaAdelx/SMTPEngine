using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SmtpEngine.API.Contracts;
using SmtpEngine.API.Security;
using SmtpEngine.Application.Validation;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Infrastructure.Persistence;

namespace SmtpEngine.API.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController : ControllerBase
{
    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    private readonly SmtpEngineDbContext _db;
    private readonly PasswordHashingService _passwordHasher;
    private readonly JwtTokenService _jwtService;

    public AuthController(
        SmtpEngineDbContext db,
        PasswordHashingService passwordHasher,
        JwtTokenService jwtService)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _jwtService = jwtService;
    }

    [HttpPost("register")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> Register([FromBody] RegisterRequest request, CancellationToken ct)
    {
        var email = request.Email.Trim();
        if (string.IsNullOrWhiteSpace(email) || !EmailSecurityValidator.IsValidEmail(email))
            return BadRequest(new { error = "Invalid email address." });

        if (string.IsNullOrWhiteSpace(request.FullName))
            return BadRequest(new { error = "FullName is required." });

        var (validPassword, passwordError) = PasswordHashingService.ValidatePasswordStrength(request.Password);
        if (!validPassword)
            return BadRequest(new { error = passwordError });

        var normalizedEmail = email.ToUpperInvariant();
        if (await _db.Users.AnyAsync(u => u.NormalizedEmail == normalizedEmail, ct))
            return Conflict(new { error = "An account with this email already exists." });

        // First registered user becomes Admin; subsequent users default to User
        bool isFirstUser = !await _db.Users.AnyAsync(ct);

        var user = new AppUser
        {
            Email = email,
            NormalizedEmail = normalizedEmail,
            FullName = request.FullName.Trim(),
            PasswordHash = _passwordHasher.HashPassword(request.Password),
            Role = isFirstUser ? "Admin" : "User",
            IsActive = true,
            LastLoginAtUtc = DateTime.UtcNow
        };

        _db.Users.Add(user);
        _db.EmailAuditLogs.Add(new EmailAuditLog
        {
            EventType = "UserRegistered",
            EntityType = nameof(AppUser),
            EntityId = user.Id.ToString(),
            Actor = user.Email,
            Details = $"Registered user '{user.Email}' with role '{user.Role}'."
        });

        var authResponse = await IssueTokensAsync(user, ct);
        return Ok(authResponse);
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        var normalizedEmail = request.Email.Trim().ToUpperInvariant();
        var user = await _db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);

        if (user == null || !user.IsActive)
            return Unauthorized(new { error = "Invalid email or password." });

        if (user.LockoutEndUtc.HasValue && user.LockoutEndUtc.Value > DateTime.UtcNow)
        {
            return StatusCode(StatusCodes.Status423Locked, new
            {
                error = $"Account is locked until {user.LockoutEndUtc.Value:O} due to repeated failed login attempts."
            });
        }

        if (!_passwordHasher.VerifyPassword(request.Password, user.PasswordHash))
        {
            user.FailedLoginAttempts += 1;
            if (user.FailedLoginAttempts >= MaxFailedAttempts)
            {
                user.LockoutEndUtc = DateTime.UtcNow.Add(LockoutDuration);
                _db.EmailAuditLogs.Add(new EmailAuditLog
                {
                    EventType = "UserLockedOut",
                    EntityType = nameof(AppUser),
                    EntityId = user.Id.ToString(),
                    Actor = user.Email,
                    Details = $"User locked out for {LockoutDuration.TotalMinutes} minutes after {user.FailedLoginAttempts} failed attempts."
                });
            }
            else
            {
                _db.EmailAuditLogs.Add(new EmailAuditLog
                {
                    EventType = "UserLoginFailed",
                    EntityType = nameof(AppUser),
                    EntityId = user.Id.ToString(),
                    Actor = user.Email,
                    Details = $"Failed login attempt #{user.FailedLoginAttempts}."
                });
            }

            await _db.SaveChangesAsync(ct);
            return Unauthorized(new { error = "Invalid email or password." });
        }

        user.FailedLoginAttempts = 0;
        user.LockoutEndUtc = null;
        user.LastLoginAtUtc = DateTime.UtcNow;

        _db.EmailAuditLogs.Add(new EmailAuditLog
        {
            EventType = "UserLoginSucceeded",
            EntityType = nameof(AppUser),
            EntityId = user.Id.ToString(),
            Actor = user.Email,
            Details = "User authenticated via JWT login."
        });

        var authResponse = await IssueTokensAsync(user, ct);
        return Ok(authResponse);
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<ActionResult<AuthResponse>> Refresh([FromBody] RefreshTokenRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            return Unauthorized(new { error = "Refresh token is required." });

        var tokenHash = JwtTokenService.HashRefreshToken(request.RefreshToken);
        var existing = await _db.RefreshTokens
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

        if (existing == null || existing.User == null || !existing.User.IsActive)
            return Unauthorized(new { error = "Invalid refresh token." });

        if (existing.RevokedAtUtc.HasValue)
        {
            // Token reuse detected: revoke all active refresh tokens for this user
            var activeTokens = await _db.RefreshTokens
                .Where(t => t.UserId == existing.UserId && t.RevokedAtUtc == null)
                .ToListAsync(ct);

            foreach (var token in activeTokens)
                token.RevokedAtUtc = DateTime.UtcNow;

            await _db.SaveChangesAsync(ct);
            return Unauthorized(new { error = "Refresh token has been revoked." });
        }

        if (existing.ExpiresAtUtc <= DateTime.UtcNow)
            return Unauthorized(new { error = "Refresh token has expired." });

        var (rawRefresh, newHash, newExpires) = _jwtService.GenerateRefreshToken();
        existing.RevokedAtUtc = DateTime.UtcNow;
        existing.ReplacedByTokenHash = newHash;

        _db.RefreshTokens.Add(new RefreshToken
        {
            UserId = existing.UserId,
            TokenHash = newHash,
            ExpiresAtUtc = newExpires
        });

        var (accessToken, accessExpires) = _jwtService.GenerateAccessToken(existing.User);
        await _db.SaveChangesAsync(ct);

        return Ok(new AuthResponse(
            accessToken,
            accessExpires,
            rawRefresh,
            new UserInfoDto(existing.User.Id, existing.User.Email, existing.User.FullName, existing.User.Role)));
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout([FromBody] RefreshTokenRequest request, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            var hash = JwtTokenService.HashRefreshToken(request.RefreshToken);
            var token = await _db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
            if (token != null && !token.RevokedAtUtc.HasValue)
            {
                token.RevokedAtUtc = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
            }
        }

        return Ok(new { message = "Logged out." });
    }

    [HttpGet("me")]
    [Authorize]
    public ActionResult<UserInfoDto> Me()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var email = User.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
        var name = User.FindFirstValue(ClaimTypes.Name) ?? string.Empty;
        var role = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;

        return Ok(new UserInfoDto(Guid.TryParse(idStr, out var id) ? id : Guid.Empty, email, name, role));
    }

    private async Task<AuthResponse> IssueTokensAsync(AppUser user, CancellationToken ct)
    {
        var (accessToken, accessExpires) = _jwtService.GenerateAccessToken(user);
        var (rawRefresh, refreshHash, refreshExpires) = _jwtService.GenerateRefreshToken();

        _db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = refreshHash,
            ExpiresAtUtc = refreshExpires
        });

        await _db.SaveChangesAsync(ct);

        return new AuthResponse(
            accessToken,
            accessExpires,
            rawRefresh,
            new UserInfoDto(user.Id, user.Email, user.FullName, user.Role));
    }
}
