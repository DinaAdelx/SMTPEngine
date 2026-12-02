using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmtpEngine.Application.Policies;
using SmtpEngine.Application.Services;
using SmtpEngine.Application.Validation;
using SmtpEngine.Domain.Interfaces;
using SmtpEngine.Infrastructure.Mime;
using SmtpEngine.Infrastructure.Persistence;
using SmtpEngine.Infrastructure.Persistence.Repositories;
using SmtpEngine.Infrastructure.Security;
using SmtpEngine.Infrastructure.Smtp;

namespace SmtpEngine.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddSmtpEngine(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> configureDb,
        SmtpConnectionPoolOptions? poolOptions = null,
        TimeSpan? retryBaseDelay = null,
        string? masterEncryptionKey = null,
        int rateLimitPerMinute = 1000,
        bool allowInsecurePlaintextAuth = false)
    {
        services.AddDbContext<SmtpEngineDbContext>(configureDb);

        services.AddSingleton<ICredentialProtector>(sp =>
        {
            var key = masterEncryptionKey ?? sp.GetService<IConfiguration>()?["Encryption:MasterKey"];
            return new AesGcmCredentialProtector(key);
        });
        services.AddSingleton<IMimeMessageBuilder, MimeMessageBuilder>();
        services.AddSingleton<ISmtpResponseParser, SmtpResponseParser>();
        services.AddSingleton<ISmtpCommandExecutor, SmtpCommandExecutor>();
        services.AddSingleton<ISmtpAuthenticator>(sp => new SmtpAuthenticator(
            sp.GetRequiredService<ISmtpCommandExecutor>(),
            allowInsecurePlaintextAuth));
        services.AddSingleton<Func<ISmtpConnection>>(_ => () => new TcpSmtpConnection());
        services.AddSingleton(poolOptions ?? new SmtpConnectionPoolOptions());
        services.AddSingleton<ISmtpConnectionPool, SmtpConnectionPool>();
        services.AddSingleton<ISmtpClient, SmtpClient>();

        services.AddSingleton<IRetryPolicy>(_ => new ExponentialBackoffRetryPolicy(retryBaseDelay));
        services.AddSingleton<EmailSecurityValidator>();
        services.AddScoped<IRateLimiter>(sp => new DatabaseRateLimiter(
            sp.GetRequiredService<SmtpEngineDbContext>(),
            rateLimitPerMinute));

        services.AddScoped<ISmtpConfigurationRepository, SmtpConfigurationRepository>();
        services.AddScoped<IEmailDeliveryRepository, EmailDeliveryRepository>();
        services.AddScoped<IEmailQueue, EmailQueueRepository>();

        services.AddScoped<SmtpConfigurationService>();
        services.AddScoped<EmailDeliveryService>();
        services.AddScoped<IEmailDeliveryService>(sp => sp.GetRequiredService<EmailDeliveryService>());
        services.AddScoped<EmailQueueProcessor>();

        return services;
    }
}
