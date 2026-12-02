using Microsoft.EntityFrameworkCore;
using SmtpEngine.Infrastructure;
using SmtpEngine.Infrastructure.Persistence;
using SmtpEngine.Worker;

var builder = Host.CreateApplicationBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Server=localhost;Database=SmtpEngineDb;Trusted_Connection=True;TrustServerCertificate=True;";

builder.Services.AddSmtpEngine(options => options.UseSqlServer(connectionString));
builder.Services.AddHostedService<EmailQueueWorker>();

var host = builder.Build();

using (var scope = host.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<SmtpEngineDbContext>();
    await db.Database.MigrateAsync();
}

await host.RunAsync();
