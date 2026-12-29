using Clinix.Domain.Entities;
using Clinix.Domain.Enums;
using Clinix.Domain.Interfaces;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Repositories;

public sealed class FollowUpRepository : IFollowUpRepository
    {
    /// <summary>Cap on a single reminder scan, so one tick cannot pull an unbounded set into memory.</summary>
    private const int PendingDueScanLimit = 500;

    private readonly ClinixDbContext _db;
    public FollowUpRepository(ClinixDbContext db) => _db = db;

    public Task<FollowUp?> GetByIdAsync(long id, CancellationToken ct = default) =>
        _db.FollowUps.FirstOrDefaultAsync(f => f.Id == id, ct);

    public Task<List<FollowUp>> GetByAppointmentAsync(long appointmentId, CancellationToken ct = default) =>
        _db.FollowUps.AsNoTracking().Where(f => f.AppointmentId == appointmentId).OrderBy(f => f.DueBy).ToListAsync(ct);

    public Task<List<FollowUp>> GetPendingDueAsync(DateTimeOffset upTo, CancellationToken ct = default) =>
        _db.FollowUps
            .Where(f => f.Status == FollowUpStatus.Pending && f.LastRemindedAt == null && f.DueBy <= upTo)
            .OrderBy(f => f.DueBy)
            .Take(PendingDueScanLimit)
            .ToListAsync(ct);

    public async Task AddAsync(FollowUp f, CancellationToken ct = default)
        => await _db.FollowUps.AddAsync(f, ct);

    public Task UpdateAsync(FollowUp f, CancellationToken ct = default)
        {
        if (_db.Entry(f).State == EntityState.Detached)
            _db.FollowUps.Update(f);

        return Task.CompletedTask;
        }
    }
