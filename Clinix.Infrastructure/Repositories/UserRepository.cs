using Clinix.Application.Common;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Repositories;

public class UserRepository : IUserRepository
    {
    private readonly ClinixDbContext _db;

    public UserRepository(ClinixDbContext db) => _db = db;

    public async Task<User?> GetByEmailAsync(string email, CancellationToken ct = default)
        {
        if (string.IsNullOrWhiteSpace(email))
            return null;

        var normalized = email.Trim().ToLowerInvariant();
        return await _db.Users
            .AsNoTracking()
            .Where(u => !u.IsDeleted && u.Email.ToLower() == normalized)
            .FirstOrDefaultAsync(ct);
        }

    public async Task<User?> GetByPhoneAsync(string phone, CancellationToken ct = default)
        {
        if (string.IsNullOrWhiteSpace(phone))
            return null;

        var normalized = PhoneNumbers.Normalize(phone);
        return await _db.Users
            .AsNoTracking()
            .Where(u => !u.IsDeleted && u.Phone == normalized)
            .FirstOrDefaultAsync(ct);
        }

    public async Task AddAsync(User user, CancellationToken ct = default)
        {
        if (user == null) throw new ArgumentNullException(nameof(user));
        user.CreatedAt = DateTime.UtcNow;
        user.UpdatedAt = DateTime.UtcNow;
        await _db.Users.AddAsync(user, ct);
        }

    public async Task<User?> GetByIdAsync(long id, CancellationToken ct = default)
        {
        return await _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => !u.IsDeleted && u.Id == id, ct);
        }

    public async Task UpdateAsync(User user, CancellationToken ct = default)
        {
        var existingUser = await _db.Users
            .FirstOrDefaultAsync(u => u.Id == user.Id && !u.IsDeleted, ct);

        if (existingUser == null)
            {
            throw new KeyNotFoundException($"User with ID {user.Id} not found.");
            }

        existingUser.FullName = user.FullName;
        existingUser.Email = user.Email;
        existingUser.Phone = user.Phone;
        existingUser.Role = user.Role;
        existingUser.UpdatedAt = DateTime.UtcNow;
        existingUser.UpdatedBy = user.UpdatedBy;
        existingUser.IsProfileCompleted = user.IsProfileCompleted;

        }

    public Task<User?> GetByIdIncludingDeletedAsync(long id, CancellationToken ct = default)
        => _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);

    public async Task DeleteAsync(long id, string deletedBy, CancellationToken ct = default)
        {
        var user = await GetTrackedAsync(id, ct);
        user.IsDeleted = true;
        user.SecurityStamp = User.NewSecurityStamp(); // sign them out everywhere
        Touch(user, deletedBy);
        }

    public async Task ReactivateAsync(long id, string reactivatedBy, CancellationToken ct = default)
        {
        var user = await GetTrackedAsync(id, ct);
        user.IsDeleted = false;
        user.FailedLoginCount = 0;
        user.LockoutEndUtc = null;
        Touch(user, reactivatedBy);
        }

    public async Task SetPasswordAsync(long id, string passwordHash, string updatedBy, CancellationToken ct = default)
        {
        var user = await GetTrackedAsync(id, ct);
        user.PasswordHash = passwordHash;
        user.SecurityStamp = User.NewSecurityStamp();
        user.FailedLoginCount = 0;
        user.LockoutEndUtc = null;
        Touch(user, updatedBy);
        }

    public Task<List<User>> GetAllAsync(CancellationToken ct = default)
        => _db.Users.AsNoTracking().OrderByDescending(u => u.CreatedAt).ToListAsync(ct);

    private async Task<User> GetTrackedAsync(long id, CancellationToken ct)
        => await _db.Users.FirstOrDefaultAsync(u => u.Id == id, ct)
           ?? throw new KeyNotFoundException($"User with ID {id} not found.");

    private static void Touch(User user, string by)
        {
        user.UpdatedAt = DateTime.UtcNow;
        user.UpdatedBy = by;
        }
    }
