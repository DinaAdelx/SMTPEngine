using Microsoft.EntityFrameworkCore;
using SmtpEngine.Domain.Entities;

namespace SmtpEngine.Infrastructure.Persistence;

public class SmtpEngineDbContext : DbContext
{
    public SmtpEngineDbContext(DbContextOptions<SmtpEngineDbContext> options) : base(options)
    {
    }

    public DbSet<SmtpConfiguration> SmtpConfigurations => Set<SmtpConfiguration>();
    public DbSet<EmailMessage> EmailMessages => Set<EmailMessage>();
    public DbSet<EmailRecipient> EmailRecipients => Set<EmailRecipient>();
    public DbSet<EmailAttachment> EmailAttachments => Set<EmailAttachment>();
    public DbSet<EmailDeliveryAttempt> EmailDeliveryAttempts => Set<EmailDeliveryAttempt>();
    public DbSet<EmailQueueItem> EmailQueue => Set<EmailQueueItem>();
    public DbSet<DeadLetterMessage> DeadLetterMessages => Set<DeadLetterMessage>();
    public DbSet<EmailAuditLog> EmailAuditLogs => Set<EmailAuditLog>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<RateLimitBucket> RateLimitBuckets => Set<RateLimitBucket>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<SmtpConfiguration>(b =>
        {
            b.ToTable("SMTPConfigurations");
            b.HasKey(x => x.Id);
            b.Property(x => x.Name).IsRequired().HasMaxLength(200);
            b.Property(x => x.Host).IsRequired().HasMaxLength(255);
            b.Property(x => x.SenderAddress).IsRequired().HasMaxLength(320);
            b.Property(x => x.Username).HasMaxLength(320);
            b.Property(x => x.EncryptedPassword).HasMaxLength(2048);
            b.HasIndex(x => x.Name).IsUnique();
            b.HasIndex(x => x.OwnerUserId);
            b.HasIndex(x => new { x.IsEnabled, x.IsDefault });
        });

        modelBuilder.Entity<EmailMessage>(b =>
        {
            b.ToTable("EmailMessages");
            b.HasKey(x => x.Id);
            b.Property(x => x.FromAddress).IsRequired().HasMaxLength(320);
            b.Property(x => x.Subject).IsRequired().HasMaxLength(998);
            b.Property(x => x.IdempotencyKey).HasMaxLength(200);
            b.HasIndex(x => x.IdempotencyKey).IsUnique().HasFilter("[IdempotencyKey] IS NOT NULL");
            b.HasIndex(x => x.OwnerUserId);
            b.HasIndex(x => new { x.Status, x.CreatedAtUtc });
            b.HasMany(x => x.Recipients).WithOne(r => r.EmailMessage).HasForeignKey(r => r.EmailMessageId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(x => x.Attachments).WithOne(a => a.EmailMessage).HasForeignKey(a => a.EmailMessageId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(x => x.DeliveryAttempts).WithOne(d => d.EmailMessage).HasForeignKey(d => d.EmailMessageId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EmailRecipient>(b =>
        {
            b.ToTable("EmailRecipients");
            b.HasKey(x => x.Id);
            b.Property(x => x.Address).IsRequired().HasMaxLength(320);
            b.HasIndex(x => x.Address);
        });

        modelBuilder.Entity<EmailAttachment>(b =>
        {
            b.ToTable("EmailAttachments");
            b.HasKey(x => x.Id);
            b.Property(x => x.FileName).IsRequired().HasMaxLength(255);
            b.Property(x => x.ContentType).IsRequired().HasMaxLength(200);
        });

        modelBuilder.Entity<EmailDeliveryAttempt>(b =>
        {
            b.ToTable("EmailDeliveryAttempts");
            b.HasKey(x => x.Id);
            b.HasIndex(x => new { x.EmailMessageId, x.AttemptNumber });
            b.HasIndex(x => new { x.SmtpConfigurationId, x.StartedAtUtc });
            b.HasIndex(x => x.Outcome);
        });

        modelBuilder.Entity<EmailQueueItem>(b =>
        {
            b.ToTable("EmailQueue");
            b.HasKey(x => x.Id);
            b.Property(x => x.VersionToken).IsConcurrencyToken();
            b.HasIndex(x => x.EmailMessageId).IsUnique();
            b.HasIndex(x => new { x.Status, x.NextAttemptAtUtc });
            b.HasOne(x => x.EmailMessage).WithMany().HasForeignKey(x => x.EmailMessageId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeadLetterMessage>(b =>
        {
            b.ToTable("DeadLetterMessages");
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.EmailMessageId);
            b.HasIndex(x => x.MovedToDeadLetterAtUtc);
            b.HasOne(x => x.EmailMessage).WithMany().HasForeignKey(x => x.EmailMessageId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EmailAuditLog>(b =>
        {
            b.ToTable("EmailAuditLogs");
            b.HasKey(x => x.Id);
            b.Property(x => x.EventType).IsRequired().HasMaxLength(100);
            b.Property(x => x.EntityType).IsRequired().HasMaxLength(100);
            b.Property(x => x.EntityId).IsRequired().HasMaxLength(100);
            b.HasIndex(x => x.CreatedAtUtc);
        });

        modelBuilder.Entity<AppUser>(b =>
        {
            b.ToTable("Users");
            b.HasKey(x => x.Id);
            b.Property(x => x.Email).IsRequired().HasMaxLength(320);
            b.Property(x => x.NormalizedEmail).IsRequired().HasMaxLength(320);
            b.Property(x => x.FullName).IsRequired().HasMaxLength(200);
            b.Property(x => x.PasswordHash).IsRequired().HasMaxLength(512);
            b.Property(x => x.Role).IsRequired().HasMaxLength(50);
            b.HasIndex(x => x.NormalizedEmail).IsUnique();
            b.HasMany(x => x.RefreshTokens).WithOne(t => t.User).HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RefreshToken>(b =>
        {
            b.ToTable("RefreshTokens");
            b.HasKey(x => x.Id);
            b.Property(x => x.TokenHash).IsRequired().HasMaxLength(128);
            b.HasIndex(x => x.TokenHash).IsUnique();
            b.HasIndex(x => new { x.UserId, x.ExpiresAtUtc });
        });

        modelBuilder.Entity<RateLimitBucket>(b =>
        {
            b.ToTable("RateLimitBuckets");
            b.HasKey(x => x.Id);
            b.HasIndex(x => new { x.SmtpConfigurationId, x.WindowMinuteUtc }).IsUnique();
        });
    }
}
