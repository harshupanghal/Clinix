using Clinix.Application.Dtos;
using Clinix.Application.Dtos.Patient;
using Clinix.Application.DTOs;
using Clinix.Domain.Common;

namespace Clinix.Application.Interfaces.UserRepo;

public interface IRegistrationService
    {
    /// <summary>
    /// Registers someone at the front desk. They get no password, so nobody can
    /// sign in as them until an administrator sets one at their request.
    /// </summary>
    Task<Result<long>> RegisterWalkInAsync(WalkInPatientRequest request, CancellationToken ct = default);
    Task<Result> RegisterPatientAsync(RegisterPatientRequest request, CancellationToken ct = default);
    Task<Result> CreateDoctorAsync(CreateDoctorRequest request, CancellationToken ct = default);
    Task<Result> CreateStaffAsync(CreateStaffRequest request, CancellationToken ct = default);
}

