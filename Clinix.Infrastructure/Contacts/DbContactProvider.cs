using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Contacts;

/// <summary>Looks up who to notify for a provider's calendar.</summary>
public sealed class DbContactProvider
    {
    private readonly ClinixDbContext _db;

    public DbContactProvider(ClinixDbContext db) => _db = db;

    /// <summary>The active doctor behind a provider record, with their contact details.</summary>
    public Task<Doctor?> GetDoctorByProviderIdAsync(long providerId, CancellationToken ct = default)
        => _db.Doctors
            .Include(d => d.User)
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.ProviderId == providerId && !d.User.IsDeleted, ct);
    }
