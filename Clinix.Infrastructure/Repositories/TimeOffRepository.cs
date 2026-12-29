using Clinix.Domain.Entities;
using Clinix.Domain.Interfaces;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Repositories;

public sealed class TimeOffRepository : ITimeOffRepository
    {
    private readonly ClinixDbContext _db;

    public TimeOffRepository(ClinixDbContext db) => _db = db;

    public Task<List<ProviderTimeOff>> GetFromAsync(long providerId, DateOnly day, CancellationToken ct = default) =>
        _db.ProviderTimeOff
            .AsNoTracking()
            .Where(t => t.ProviderId == providerId && t.To >= day)
            .OrderBy(t => t.From)
            .ToListAsync(ct);

    public Task<ProviderTimeOff?> GetByIdAsync(long id, CancellationToken ct = default) =>
        _db.ProviderTimeOff.FirstOrDefaultAsync(t => t.Id == id, ct);

    public void Add(ProviderTimeOff timeOff) => _db.ProviderTimeOff.Add(timeOff);

    public void Remove(ProviderTimeOff timeOff) => _db.ProviderTimeOff.Remove(timeOff);
    }
