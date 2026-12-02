using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmtpEngine.API.Contracts;
using SmtpEngine.Infrastructure.Persistence;

namespace SmtpEngine.Tests;

public class AuthAndJwtTests : IClassFixture<AuthAndJwtTests.ApiTestFactory>
{
    private readonly ApiTestFactory _factory;

    public AuthAndJwtTests(ApiTestFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ProtectedEndpoints_WithoutToken_Return401Unauthorized()
    {
        using var client = _factory.CreateClient();
        var resp = await client.GetAsync("/api/configurations");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);

        var monitorResp = await client.GetAsync("/api/monitoring/summary");
        Assert.Equal(HttpStatusCode.Unauthorized, monitorResp.StatusCode);
    }

    [Fact]
    public async Task Register_Login_Refresh_RoleAuthorization_AndLockout_WorkEndToEnd()
    {
        using var client = _factory.CreateClient();

        // 1. Weak password rejected
        var weakResp = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            "weak@example.com", "Weak User", "short"));
        Assert.Equal(HttpStatusCode.BadRequest, weakResp.StatusCode);

        // 2. Bootstrap initial Admin via one-time bootstrap-admin endpoint
        var regAdmin = await client.PostAsJsonAsync("/api/auth/bootstrap-admin", new BootstrapAdminRequest(
            "admin@example.com", "Admin User", "AdminPass123!", "Test-Bootstrap-Token-123!"));
        Assert.Equal(HttpStatusCode.OK, regAdmin.StatusCode);
        var adminAuth = await regAdmin.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(adminAuth);
        Assert.Equal("Admin", adminAuth!.User.Role);

        // 3. Duplicate email rejected
        var dupResp = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            "admin@example.com", "Duplicate", "AdminPass123!"));
        Assert.Equal(HttpStatusCode.Conflict, dupResp.StatusCode);

        // 4. Second user gets User role
        var regUser = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            "user@example.com", "Standard User", "UserPass123!"));
        Assert.Equal(HttpStatusCode.OK, regUser.StatusCode);
        var userAuth = await regUser.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.Equal("User", userAuth!.User.Role);

        // 5. Standard User can read configurations (200) but cannot create (403 Forbidden)
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userAuth.AccessToken);
        var getCfgResp = await client.GetAsync("/api/configurations");
        Assert.Equal(HttpStatusCode.OK, getCfgResp.StatusCode);

        var forbiddenCreate = await client.PostAsJsonAsync("/api/configurations", new
        {
            name = "Blocked",
            host = "localhost",
            port = 25,
            tlsMode = 0,
            authMechanism = 0,
            connectionTimeoutMs = 5000,
            commandTimeoutMs = 5000,
            senderAddress = "a@b.com",
            maxMessageSizeBytes = 1000000,
            maxConcurrentConnections = 2,
            isEnabled = true,
            isDefault = false
        });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenCreate.StatusCode);

        // 6. Refresh token rotation & reuse detection
        var refreshResp = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshTokenRequest(userAuth.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, refreshResp.StatusCode);
        var rotated = await refreshResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotEqual(userAuth.RefreshToken, rotated!.RefreshToken);

        // Reusing old refresh token must fail (401) and revoke family
        var reuseResp = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshTokenRequest(userAuth.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, reuseResp.StatusCode);

        // 7. Lockout after 5 failed login attempts
        client.DefaultRequestHeaders.Authorization = null;
        for (int i = 0; i < 5; i++)
        {
            var badLogin = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("user@example.com", "WrongPass1!"));
            Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);
        }

        // Even correct password is locked out
        var lockedLogin = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("user@example.com", "UserPass123!"));
        Assert.Equal(HttpStatusCode.Locked, lockedLogin.StatusCode);

        // 8. Admin /api/auth/me works with valid JWT
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);
        var meResp = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
        var me = await meResp.Content.ReadFromJsonAsync<UserInfoDto>();
        Assert.Equal("admin@example.com", me!.Email);
    }

    public sealed class ApiTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"SmtpEngineAuthTest_{Guid.NewGuid():N}";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Encryption:MasterKey"] = "Test-Master-Key-At-Least-32-Bytes!!",
                    ["Jwt:Key"] = "Test-Jwt-Signing-Key-At-Least-32-Bytes-Long!!",
                    ["Jwt:Issuer"] = "SmtpEngine",
                    ["Jwt:Audience"] = "SmtpEngine.Clients",
                    ["Auth:BootstrapToken"] = "Test-Bootstrap-Token-123!"
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<SmtpEngineDbContext>>();
                services.AddDbContext<SmtpEngineDbContext>(options =>
                    options.UseInMemoryDatabase(_dbName));
            });
        }
    }
}
