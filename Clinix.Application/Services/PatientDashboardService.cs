using Clinix.Application.Dtos.Patient;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Security;
using Clinix.Domain.Common;
using Clinix.Domain.Entities.ApplicationUsers;
using Microsoft.Extensions.Logging;

namespace Clinix.Application.Services;

/// <summary>
/// Provides read & update operations for patient dashboard.
/// </summary>
public class PatientDashboardService : IPatientDashboardService
    {
    private readonly IUserRepository _userRepo;
    private readonly IPatientRepository _patientRepo;
    private readonly AccessGuard _guard;
    private readonly IAccessLog _accessLog;
    private readonly IUnitOfWork _uow;
    private readonly ILogger<PatientDashboardService> _logger;

    public PatientDashboardService(
        IUserRepository userRepo,
        IPatientRepository patientRepo,
        AccessGuard guard,
        IAccessLog accessLog,
        IUnitOfWork uow,
        ILogger<PatientDashboardService> logger)
        {
        _userRepo = userRepo;
        _patientRepo = patientRepo;
        _guard = guard;
        _accessLog = accessLog;
        _uow = uow;
        _logger = logger;
        }

    /// <summary>
    /// Retrieves dashboard DTO for the patient. Returns null if user not found.
    /// </summary>
    public async Task<PatientDashboardDto?> GetDashboardAsync(long userId, CancellationToken ct = default)
        {
        var actor = await _guard.RequireSelfOrAdminAsync(userId, ct);

        var user = await _userRepo.GetByIdAsync(userId, ct);
        if (user == null) return null;

        var patient = await _patientRepo.GetByUserIdAsync(userId, ct);
        if (patient is not null)
            await _accessLog.ViewedAsync(actor, "Patient profile", patient.PatientId, patient.PatientId, ct);

        var dto = new PatientDashboardDto
            {
            UserId = user.Id,
            FullName = user.FullName,
            Email = user.Email,
            Phone = user.Phone,
            IsProfileCompleted = user.IsProfileCompleted,
            DateOfBirth = patient?.DateOfBirth,
            Gender = patient?.Gender,
            BloodGroup = patient?.BloodGroup,
            EmergencyContactName = patient?.EmergencyContactName,
            EmergencyContactNumber = patient?.EmergencyContactNumber,
            KnownAllergies = patient?.KnownAllergies,
            ExistingConditions = patient?.ExistingConditions,
            RegisteredAt = patient?.RegisteredAt ?? user.CreatedAt,
            CreatedAt = patient?.CreatedAt ?? user.CreatedAt,
            UpdatedAt = patient?.UpdatedAt ?? user.UpdatedAt
            };

        return dto;
        }

    /// <summary>
    /// Updates or creates the patient's profile (medical + optional name/email).
    /// </summary>
    public async Task<Result> UpdateProfileAsync(PatientUpdateProfileRequest request, CancellationToken ct = default)
        {
        var actor = await _guard.RequireSelfOrAdminAsync(request.UserId, ct);

        var fullName = request.FullName?.Trim();
        if (fullName?.Length > 100) return Result.Failure("Full name cannot be longer than 100 characters.");
        if (request.DateOfBirth > DateTime.Today) return Result.Failure("Date of birth cannot be in the future.");

        try
            {
            return await _uow.ExecuteInTransactionAsync(async token =>
            {
                var user = await _userRepo.GetByIdAsync(request.UserId, token);
                if (user is null) return Result.Failure("User not found.");

                var email = request.Email?.Trim();
                if (!string.IsNullOrEmpty(email)
                    && await _userRepo.GetByEmailAsync(email, token) is { } holder
                    && holder.Id != user.Id)
                    return Result.Failure("Email is already in use by another account.");

                if (!string.IsNullOrEmpty(fullName)) user.FullName = fullName;
                if (!string.IsNullOrEmpty(email)) user.Email = email;

                var patient = await _patientRepo.GetByUserIdAsync(user.Id, token);
                var isNew = patient is null;
                patient ??= new Patient { UserId = user.Id, CreatedBy = actor.Name };

                // The form always posts every field, so a blank one means "clear it".
                // That matters: a patient must be able to remove an allergy entered by mistake.
                patient.DateOfBirth = request.DateOfBirth;
                patient.Gender = request.Gender;
                patient.BloodGroup = request.BloodGroup;
                patient.EmergencyContactName = request.EmergencyContactName;
                patient.EmergencyContactNumber = request.EmergencyContactNumber;
                patient.KnownAllergies = request.KnownAllergies;
                patient.ExistingConditions = request.ExistingConditions;
                patient.UpdatedBy = actor.Name;

                if (isNew) await _patientRepo.AddAsync(patient, token);
                else await _patientRepo.UpdateAsync(patient, token);

                user.IsProfileCompleted = patient.IsProfileComplete();
                user.UpdatedBy = actor.Name;
                await _userRepo.UpdateAsync(user, token);

                return Result.Success("Profile updated successfully.");
            }, ct: ct);
            }
        catch (UniqueConstraintException)
            {
            return Result.Failure("Email is already in use by another account.");
            }
        catch (Exception ex) when (ex is not OperationCanceledException)
            {
            _logger.LogError(ex, "Could not update profile for user {UserId}", request.UserId);
            return Result.Failure("Something went wrong on our side. Please try again later.");
            }
        }
    }
