using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SmtpEngine.Infrastructure;
using SmtpEngine.Infrastructure.Persistence;
using SmtpEngine.Infrastructure.Smtp;

namespace SmtpEngine.Tests.Infrastructure;

public sealed class TestEnvironment : IAsyncDisposable
{
    private readonly string _dbPath;
    public ServiceProvider Services { get; }

    public TestEnvironment(
        X509Certificate2? trustedTestCert = null,
        TimeSpan? retryBaseDelay = null,
        int globalMaxConnections = 20,
        int rateLimitPerMinute = 1000,
        string? dbPath = null)
    {
        _dbPath = dbPath ?? Path.Combine(Path.GetTempPath(), $"smtpengine_test_{Guid.NewGuid():N}.db");

        var poolOptions = new SmtpConnectionPoolOptions
        {
            GlobalMaxConcurrentConnections = globalMaxConnections,
            IdleTimeout = TimeSpan.FromSeconds(30),
            CertificateRevocationMode = X509RevocationMode.NoCheck
        };

        if (trustedTestCert != null)
        {
            poolOptions.CertificateValidatorResolver = _ => (_, cert, _, errors) =>
            {
                if (errors == SslPolicyErrors.None) return true;
                if (cert == null) return false;
                // Trust ONLY the specific test server cert AND require CN/SAN match (so T05 wrong-host fails!)
                var x509 = new X509Certificate2(cert);
                bool thumbprintMatches = string.Equals(x509.Thumbprint, trustedTestCert.Thumbprint, StringComparison.OrdinalIgnoreCase);
                bool noNameMismatch = (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0;
                return thumbprintMatches && noNameMismatch;
            };
        }

        var sc = new ServiceCollection();
        sc.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        sc.AddSmtpEngine(
            opt => opt.UseSqlite($"Data Source={_dbPath}"),
            poolOptions: poolOptions,
            retryBaseDelay: retryBaseDelay ?? TimeSpan.FromMilliseconds(20),
            masterEncryptionKey: "TestEnvironment-Explicit-Key-32Bytes!",
            rateLimitPerMinute: rateLimitPerMinute);

        Services = sc.BuildServiceProvider();

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmtpEngineDbContext>();
        db.Database.EnsureCreated();
    }

    public AsyncServiceScope CreateScope() => Services.CreateAsyncScope();

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
    }
}
