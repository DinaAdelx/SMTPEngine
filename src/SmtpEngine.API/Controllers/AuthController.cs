using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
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
    private static readonly SemaphoreSlim BootstrapGate = new(1, 1);
    private static readonly HashSet<string> AllowedRoles = new(StringComparer.Ordinal) { "Admin", "Operator", "User" };

    private readonly SmtpEngineDbContext _db;
    private readonly PasswordHashingService _passwordHasher;
    private readonly JwtTokenService _jwtService;
    private readonly IConfiguration _configuration;

    public AuthController(
        SmtpEngineDbContext db,
        PasswordHashingService passwordHasher,
        JwtTokenService jwtService,
        IConfiguration configuration)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _jwtService = jwtService;
        _configuration = configuration;
    }

    [HttpPost("bootstrap-admin")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-policy")]
    public async Task<ActionResult<AuthResponse>> BootstrapAdmin([FromBody] BootstrapAdminRequest request, CancellationToken ct)
    {
        var configuredToken = _configuration["Auth:BootstrapToken"]
            ?? Environment.GetEnvironmentVariable("AUTH_BOOTSTRAP_TOKEN");

        if (string.IsNullOrWhiteSpace(configuredToken))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Administrator bootstrap is disabled (no BootstrapToken configured)." });

        var providedBytes = Encoding.UTF8.GetBytes(request.BootstrapToken ?? string.Empty);
        var expectedBytes = Encoding.UTF8.GetBytes(configuredToken);
        if (providedBytes.Length != expectedBytes.Length || !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
            return Unauthorized(new { error = "Invalid bootstrap token." });

        var email = request.Email.Trim();
        if (string.IsNullOrWhiteSpace(email) || !EmailSecurityValidator.IsValidEmail(email))
            return BadRequest(new { error = "Invalid email address." });

        if (string.IsNullOrWhiteSpace(request.FullName))
            return BadRequest(new { error = "FullName is required." });

        var (validPassword, passwordError) = PasswordHashingService.ValidatePasswordStrength(request.Password);
        if (!validPassword)
            return BadRequest(new { error = passwordError });

        await BootstrapGate.WaitAsync(ct);
        try
        {
            if (_db.Database.IsRelational())
            {
                await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                if (await _db.Users.AnyAsync(u => u.Role == "Admin", ct))
                    return Conflict(new { error = "Initial administrator has already been provisioned. Bootstrap is disabled." });

                var response = await CreateUserWithRoleAsync(email, request.FullName.Trim(), request.Password, "Admin", "AdminBootstrapped", ct);
                await tx.CommitAsync(ct);
                return Ok(response);
            }

            if (await _db.Users.AnyAsync(u => u.Role == "Admin", ct))
                return Conflict(new { error = "Initial administrator has already been provisioned. Bootstrap is disabled." });

            return Ok(await CreateUserWithRoleAsync(email, request.FullName.Trim(), request.Password, "Admin", "AdminBootstrapped", ct));
        }
        finally
        {
            BootstrapGate.Release();
        }
    }

    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-policy")]
    public async Task<ActionResult<AuthResponse>> Register([FromBody] RegisterRequest request, CancellationToken ct)
    {
        bool allowPublic = !string.Equals(_configuration["Auth:AllowPublicRegistration"], "false", StringComparison.OrdinalIgnoreCase);
        if (!allowPublic)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Public registration is disabled." });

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

        // Public registration ALWAYS creates a standard 'User' account (never 'Admin').
        var authResponse = await CreateUserWithRoleAsync(email, request.FullName.Trim(), request.Password, "User", "UserRegistered", ct);
        return Ok(authResponse);
    }

    [HttpPost("users/{userId:guid}/role")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ChangeRole(Guid userId, [FromBody] ChangeRoleRequest request, CancellationToken ct)
    {
        if (!AllowedRoles.Contains(request.Role))
            return BadRequest(new { error = "Role must be one of: Admin, Operator, User." });

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user == null) return NotFound();

        var previousRole = user.Role;
        user.Role = request.Role;

        _db.EmailAuditLogs.Add(new EmailAuditLog
        {
            EventType = "UserRoleChanged",
            EntityType = nameof(AppUser),
            EntityId = user.Id.ToString(),
            Actor = User.FindFirstValue(ClaimTypes.Email) ?? "Admin",
            Details = $"Changed role for '{user.Email}' from '{previousRole}' to '{request.Role}'."
        });

        await _db.SaveChangesAsync(ct);
        return Ok(new UserInfoDto(user.Id, user.Email, user.FullName, user.Role));
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-policy")]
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

    private async Task<AuthResponse> CreateUserWithRoleAsync(
        string email,
        string fullName,
        string password,
        string role,
        string auditEvent,
        CancellationToken ct)
    {
        var user = new AppUser
        {
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            FullName = fullName,
            PasswordHash = _passwordHasher.HashPassword(password),
            Role = role,
            IsActive = true,
            LastLoginAtUtc = DateTime.UtcNow
        };

        _db.Users.Add(user);
        _db.EmailAuditLogs.Add(new EmailAuditLog
        {
            EventType = auditEvent,
            EntityType = nameof(AppUser),
            EntityId = user.Id.ToString(),
            Actor = user.Email,
            Details = $"Created user '{user.Email}' with role '{user.Role}'."
        });

        return await IssueTokensAsync(user, ct);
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
