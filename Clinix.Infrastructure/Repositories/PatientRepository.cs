using Clinix.Application.Interfaces.UserRepo;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Repositories;

public class PatientRepository : IPatientRepository
    {
    private readonly ClinixDbContext _db;

    public PatientRepository(ClinixDbContext db) => _db = db;

    public async Task<List<Patient>> GetAllAsync(CancellationToken ct = default)
        {
        return await _db.Patients.AsNoTracking().ToListAsync(ct);
        }

    public async Task AddAsync(Patient patient, CancellationToken ct = default)
        {
        if (patient == null) throw new ArgumentNullException(nameof(patient));
        patient.CreatedAt = DateTime.UtcNow;
        patient.UpdatedAt = DateTime.UtcNow;
        await _db.Patients.AddAsync(patient, ct);
        }

    public async Task<Patient?> GetByUserIdAsync(long id, CancellationToken ct = default)
        {
        return await _db.Patients
            .Include(p => p.User)
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == id, ct);
        }
    public async Task UpdateAsync(Patient patient, CancellationToken ct = default)
        {
        if (patient == null) throw new ArgumentNullException(nameof(patient));

        var existing = await _db.Patients.FirstOrDefaultAsync(p => p.PatientId == patient.PatientId, ct);
        if (existing == null)
            throw new KeyNotFoundException($"Patient with ID {patient.PatientId} not found.");

        existing.DateOfBirth = patient.DateOfBirth;
        existing.Gender = patient.Gender;
        existing.BloodGroup = patient.BloodGroup;
        existing.KnownAllergies = patient.KnownAllergies;
        existing.ExistingConditions = patient.ExistingConditions;
        existing.EmergencyContactName = patient.EmergencyContactName;
        existing.EmergencyContactNumber = patient.EmergencyContactNumber;
        existing.UpdatedAt = DateTime.UtcNow;
        existing.UpdatedBy = patient.UpdatedBy;

        }
    }
