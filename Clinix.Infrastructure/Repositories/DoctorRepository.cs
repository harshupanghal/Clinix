using Clinix.Application.Interfaces.UserRepo;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Repositories;

public class DoctorRepository : IDoctorRepository
    {
    private readonly ClinixDbContext _db;

    public DoctorRepository(ClinixDbContext db) => _db = db;

    public async Task AddAsync(Doctor doctor, CancellationToken ct = default)
        {
        if (doctor == null) throw new ArgumentNullException(nameof(doctor));
        await _db.Doctors.AddAsync(doctor, ct);
        }

    public async Task<List<Doctor>> GetByProviderIdAsync(long providerId, CancellationToken ct = default)
        {
        return await _db.Doctors
            .Include(d => d.User)
            .AsNoTracking()
            .Where(d => d.ProviderId == providerId)
            .ToListAsync(ct);
        }

    public async Task<Doctor?> GetByUserIdAsync(long userId, CancellationToken ct = default)
        {
        return await _db.Doctors
            .Include(d => d.User)
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.UserId == userId, ct);
        }

    public async Task<List<Doctor>> GetAllAsync(CancellationToken ct = default)
        {
        return await _db.Doctors
            .Include(d => d.User)
            .AsNoTracking()
            .OrderByDescending(d => d.DoctorId)
            .ToListAsync(ct);
        }

    public Task UpdateAsync(Doctor doctor, CancellationToken ct = default)
        {
        _db.Doctors.Update(doctor);
        return Task.CompletedTask;
        }
    }