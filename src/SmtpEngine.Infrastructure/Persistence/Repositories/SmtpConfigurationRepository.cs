using Microsoft.EntityFrameworkCore;
using SmtpEngine.Domain.Entities;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Infrastructure.Persistence.Repositories;

public sealed class SmtpConfigurationRepository : ISmtpConfigurationRepository
{
    private readonly SmtpEngineDbContext _db;

    public SmtpConfigurationRepository(SmtpEngineDbContext db)
    {
        _db = db;
    }

    public Task<SmtpConfiguration?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        _db.SmtpConfigurations.FirstOrDefaultAsync(x => x.Id == id, ct);

    public Task<SmtpConfiguration?> GetDefaultAsync(CancellationToken ct = default) =>
        _db.SmtpConfigurations.Where(x => x.IsEnabled).OrderByDescending(x => x.IsDefault).FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<SmtpConfiguration>> GetAllAsync(CancellationToken ct = default) =>
        await _db.SmtpConfigurations.OrderBy(x => x.Name).ToListAsync(ct);

    public async Task<SmtpConfiguration> AddAsync(SmtpConfiguration config, CancellationToken ct = default)
    {
        _db.SmtpConfigurations.Add(config);
        await _db.SaveChangesAsync(ct);
        return config;
    }

    public async Task UpdateAsync(SmtpConfiguration config, CancellationToken ct = default)
    {
        config.UpdatedAtUtc = DateTime.UtcNow;
        _db.SmtpConfigurations.Update(config);
        await _db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var entity = await _db.SmtpConfigurations.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (entity != null)
        {
            _db.SmtpConfigurations.Remove(entity);
            await _db.SaveChangesAsync(ct);
        }
    }
}
