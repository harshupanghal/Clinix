using Clinix.Application.Common;
using Clinix.Application.Dtos.UserManagement;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Security;
using Clinix.Domain.Common;
using Clinix.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace Clinix.Application.Services;

/// <summary>Account administration. Every operation requires an administrator.</summary>
public class UserManagementService : IUserManagementService
    {
    private const string GenericError = "Something went wrong on our side. Please try again later.";

    private readonly IUserRepository _userRepo;
    private readonly IDoctorRepository _doctorRepo;
    private readonly IPatientRepository _patientRepo;
    private readonly IStaffRepository _staffRepo;
    private readonly IProviderRepository _providerRepo;
    private readonly IAppointmentRepository _appointments;
    private readonly AccessGuard _guard;
    private readonly IAccessLog _accessLog;
    private readonly IUnitOfWork _uow;
    private readonly TimeProvider _clock;
    private readonly ILogger<UserManagementService> _logger;

    public UserManagementService(
        IUserRepository userRepo,
        IDoctorRepository doctorRepo,
        IPatientRepository patientRepo,
        IStaffRepository staffRepo,
        IProviderRepository providerRepo,
        IAppointmentRepository appointments,
        AccessGuard guard,
        IAccessLog accessLog,
        IUnitOfWork uow,
        TimeProvider clock,
        ILogger<UserManagementService> logger)
        {
        _userRepo = userRepo;
        _doctorRepo = doctorRepo;
        _patientRepo = patientRepo;
        _staffRepo = staffRepo;
        _providerRepo = providerRepo;
        _appointments = appointments;
        _guard = guard;
        _accessLog = accessLog;
        _uow = uow;
        _clock = clock;
        _logger = logger;
        }

    public async Task<UserStatsDto> GetUserStatsAsync(CancellationToken ct = default)
        {
        await _guard.RequireAdminAsync(ct);

        var all = await _userRepo.GetAllAsync(ct);
        var active = all.Where(u => !u.IsDeleted).ToList();

        return new UserStatsDto(
            TotalUsers: all.Count,
            TotalAdmins: active.Count(u => u.Role == Roles.Admin),
            TotalDoctors: active.Count(u => u.Role == Roles.Doctor),
            TotalPatients: active.Count(u => u.Role == Roles.Patient),
            TotalStaff: active.Count(u => u.Role == Roles.Staff),
            ActiveUsers: active.Count,
            ProfileCompletedCount: active.Count(u => u.IsProfileCompleted));
        }

    public async Task<List<UserListDto>> GetAllUsersAsync(CancellationToken ct = default)
        {
        await _guard.RequireAdminAsync(ct);

        var users = await _userRepo.GetAllAsync(ct);
        var doctors = (await _doctorRepo.GetAllAsync(ct)).ToDictionary(d => d.UserId);
        var patients = (await _patientRepo.GetAllAsync(ct)).ToDictionary(p => p.UserId);
        var staff = (await _staffRepo.GetAllAsync(ct)).ToDictionary(s => s.UserId);

        return users
            .Select(user =>
            {
                var doctor = doctors.GetValueOrDefault(user.Id);
                var patient = patients.GetValueOrDefault(user.Id);
                var employee = staff.GetValueOrDefault(user.Id);

                return new UserListDto(
                    user.Id, user.FullName, user.Email, user.Phone, user.Role,
                    user.IsProfileCompleted, user.CreatedAt, user.CreatedBy,
                    Specialty: doctor?.Specialty,
                    Department: employee?.Department,
                    Position: employee?.Position,
                    BloodGroup: patient?.BloodGroup,
                    IsActive: doctor?.IsActive ?? patient?.IsActive ?? employee?.IsActive,
                    IsDeleted: user.IsDeleted);
            })
            .OrderByDescending(u => u.CreatedAt)
            .ToList();
        }

    public async Task<UserDetailDto?> GetUserDetailAsync(long userId, CancellationToken ct = default)
        {
        var admin = await _guard.RequireAdminAsync(ct);

        var user = await _userRepo.GetByIdIncludingDeletedAsync(userId, ct);
        if (user is null) return null;

        var doctor = user.Role == Roles.Doctor ? await _doctorRepo.GetByUserIdAsync(userId, ct) : null;
        var patient = user.Role == Roles.Patient ? await _patientRepo.GetByUserIdAsync(userId, ct) : null;
        if (patient is not null)
            await _accessLog.ViewedAsync(admin, "Patient profile", patient.PatientId, patient.PatientId, ct);

        var staff = user.Role == Roles.Staff ? await _staffRepo.GetByUserIdAsync(userId, ct) : null;

        return new UserDetailDto(
            user.Id, user.FullName, user.Email, user.Phone, user.Role,
            user.IsProfileCompleted, user.IsDeleted,
            user.CreatedAt, user.UpdatedAt, user.CreatedBy, user.UpdatedBy,
            doctor is null ? null : new DoctorDetailDto(
                doctor.Specialty, doctor.Degree, doctor.LicenseNumber, doctor.ExperienceYears,
                doctor.ConsultationFee, doctor.IsOnDuty, doctor.ProviderId),
            patient is null ? null : new PatientDetailDto(
                patient.MedicalRecordNumber, patient.BloodGroup, patient.Gender,
                patient.DateOfBirth, patient.PatientId),
            staff is null ? null : new StaffDetailDto(
                staff.Position, staff.Department, staff.EmployeeCode, staff.DateOfJoining));
        }

    /// <summary>Updates contact details. The role is deliberately not editable here.</summary>
    public async Task<Result> UpdateUserAsync(UpdateUserRequest request, CancellationToken ct = default)
        {
        var admin = await _guard.RequireAdminAsync(ct);

        var fullName = request.FullName?.Trim() ?? string.Empty;
        if (fullName.Length is < 2 or > 100) return Result.Failure("Full name must be between 2 and 100 characters.");

        // The phone number is the login name: storing it unnormalized locks the user out.
        var phone = PhoneNumbers.Normalize(request.Phone);
        if (!PhoneNumbers.IsValid(phone)) return Result.Failure("Enter a phone number with 10 to 15 digits.");

        var email = request.Email?.Trim() ?? string.Empty;

        return await RunAsync("update", request.UserId, async token =>
        {
            var user = await _userRepo.GetByIdAsync(request.UserId, token);
            if (user is null) return Result.Failure("User not found.");

            if (await _userRepo.GetByPhoneAsync(phone, token) is { } byPhone && byPhone.Id != user.Id)
                return Result.Failure("That phone number is already in use.");
            if (await _userRepo.GetByEmailAsync(email, token) is { } byEmail && byEmail.Id != user.Id)
                return Result.Failure("That email address is already in use.");

            user.FullName = fullName;
            user.Email = email;
            user.Phone = phone;
            user.UpdatedBy = admin.Name;
            await _userRepo.UpdateAsync(user, token);

            // Patients book against the provider record, so a doctor's new name must reach it.
            if (user.Role == Roles.Doctor
                && await _doctorRepo.GetByUserIdAsync(user.Id, token) is { } doctor
                && await _providerRepo.GetByIdAsync(doctor.ProviderId, token) is { } provider)
                {
                provider.Rename(fullName);
                }

            return Result.Success("User updated successfully.");
        }, ct);
        }

    /// <summary>
    /// Deactivates an account. Refused while the person still has upcoming
    /// appointments, because the other party would be left waiting.
    /// </summary>
    public async Task<Result> DeleteUserAsync(long userId, CancellationToken ct = default)
        {
        var admin = await _guard.RequireAdminAsync(ct);

        return await RunAsync("deactivate", userId, async token =>
        {
            var user = await _userRepo.GetByIdAsync(userId, token);
            if (user is null) return Result.Failure("User not found.");
            if (user.Role == Roles.Admin) return Result.Failure("Cannot delete admin users.");

            var upcoming = await _appointments.CountUpcomingForUserAsync(userId, _clock.GetUtcNow(), token);
            if (upcoming > 0)
                return Result.Failure(
                    $"{user.FullName} has {upcoming} upcoming appointment(s). Cancel or move them first.");

            await _userRepo.DeleteAsync(userId, admin.Name, token);
            return Result.Success("User deactivated successfully.");
        }, ct);
        }

    public async Task<Result> ReactivateUserAsync(long userId, CancellationToken ct = default)
        {
        var admin = await _guard.RequireAdminAsync(ct);

        return await RunAsync("reactivate", userId, async token =>
        {
            var user = await _userRepo.GetByIdIncludingDeletedAsync(userId, token);
            if (user is null) return Result.Failure("User not found.");
            if (!user.IsDeleted) return Result.Failure("This account is already active.");

            // The phone or email may have been registered again in the meantime.
            if (await _userRepo.GetByPhoneAsync(user.Phone, token) is not null
                || await _userRepo.GetByEmailAsync(user.Email, token) is not null)
                return Result.Failure("Another active account now uses this phone number or email address.");

            await _userRepo.ReactivateAsync(userId, admin.Name, token);
            return Result.Success("User reactivated successfully.");
        }, ct);
        }

    private async Task<Result> RunAsync(
        string action, long userId, Func<CancellationToken, Task<Result>> operation, CancellationToken ct)
        {
        try
            {
            var result = await _uow.ExecuteInTransactionAsync(operation, ct: ct);
            if (result.IsSuccess) _logger.LogInformation("Account {UserId}: {Action} succeeded", userId, action);
            return result;
            }
        catch (UniqueConstraintException)
            {
            return Result.Failure("That phone number or email address is already in use.");
            }
        catch (Exception ex) when (ex is not OperationCanceledException and not ForbiddenException)
            {
            _logger.LogError(ex, "Account {UserId}: {Action} failed", userId, action);
            return Result.Failure(GenericError);
            }
        }
    }
