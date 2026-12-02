using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace SmtpEngine.Infrastructure.Persistence;

public sealed class SmtpEngineDbContextFactory : IDesignTimeDbContextFactory<SmtpEngineDbContext>
{
    public SmtpEngineDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<SmtpEngineDbContext>();
        optionsBuilder.UseSqlServer("Server=localhost;Database=SmtpEngineDb;Trusted_Connection=True;TrustServerCertificate=True;");
        return new SmtpEngineDbContext(optionsBuilder.Options);
    }
}
