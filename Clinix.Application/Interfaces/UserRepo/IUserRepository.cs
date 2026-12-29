using Clinix.Domain.Entities.ApplicationUsers;

namespace Clinix.Application.Interfaces.UserRepo;

public interface IUserRepository
    {
    Task<User?> GetByIdAsync(long id, CancellationToken ct = default);
    Task<User?> GetByEmailAsync(string email, CancellationToken ct = default);
    Task<User?> GetByPhoneAsync(string phone, CancellationToken ct = default);
    Task AddAsync(User user, CancellationToken ct = default);
    Task UpdateAsync(User user, CancellationToken ct = default);

    /// <summary>Includes deactivated accounts, for administration screens.</summary>
    Task<User?> GetByIdIncludingDeletedAsync(long id, CancellationToken ct = default);
    Task DeleteAsync(long id, string deletedBy, CancellationToken ct = default);
    Task ReactivateAsync(long id, string reactivatedBy, CancellationToken ct = default);

    /// <summary>Replaces the hash, ends existing sessions and clears any lockout.</summary>
    Task SetPasswordAsync(long id, string passwordHash, string updatedBy, CancellationToken ct = default);

    /// <summary>Every account, including deactivated ones.</summary>
    Task<List<User>> GetAllAsync(CancellationToken ct = default);
    }

