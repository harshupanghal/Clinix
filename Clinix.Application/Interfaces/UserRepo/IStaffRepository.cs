using Clinix.Domain.Entities.ApplicationUsers;

namespace Clinix.Application.Interfaces.UserRepo;

public interface IStaffRepository
    {
    Task<Staff?> GetByUserIdAsync(long userId, CancellationToken ct = default);
    Task<List<Staff>> GetAllAsync(CancellationToken ct = default);
    Task AddAsync(Staff staff, CancellationToken ct = default);
    }

