using Clinix.Application.Common;
using Clinix.Application.Dtos;
using Clinix.Application.Dtos.Patient;
using Clinix.Application.DTOs;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Mappings;
using Clinix.Application.Security;
using Clinix.Domain.Common;
using Clinix.Domain.Entities;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Domain.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace Clinix.Application.Services;

/// <summary>
/// Creates accounts: patient sign-up, and doctors and staff added by an administrator.
/// </summary>
public class RegistrationService : IRegistrationService
    {
    private const string GenericError = "Something went wrong on our side. Please try again later.";
    private const string DuplicateAccount = "That phone number or email address is already in use.";

    private readonly IUserRepository _userRepo;
    private readonly IPatientRepository _patientRepo;
    private readonly IDoctorRepository _doctorRepo;
    private readonly IStaffRepository _staffRepo;
    private readonly IProviderRepository _providerRepo;
    private readonly AccessGuard _guard;
    private readonly IUnitOfWork _uow;
    private readonly PasswordHasher<User> _passwordHasher = new();
    private readonly ILogger<RegistrationService> _logger;

    public RegistrationService(
        IUserRepository userRepo,
        IPatientRepository patientRepo,
        IDoctorRepository doctorRepo,
        IStaffRepository staffRepo,
        IProviderRepository providerRepo,
        AccessGuard guard,
        IUnitOfWork uow,
        ILogger<RegistrationService> logger)
        {
        _userRepo = userRepo;
        _patientRepo = patientRepo;
        _doctorRepo = doctorRepo;
        _staffRepo = staffRepo;
        _providerRepo = providerRepo;
        _guard = guard;
        _uow = uow;
        _logger = logger;
        }

    /// <summary>Self-service sign-up. The one flow here that needs no signed-in user.</summary>
    public Task<Result> RegisterPatientAsync(RegisterPatientRequest request, CancellationToken ct = default)
        => CreateAccountAsync(
            request.FullName, request.Email, request.Phone, request.Password, Roles.Patient, createdBy: "self",
            (user, token) => _patientRepo.AddAsync(PatientMappers.CreateFrom(user, request), token),
            "Registration successful. Please login to continue.", ct);

    public async Task<Result> CreateStaffAsync(CreateStaffRequest request, CancellationToken ct = default)
        {
        var admin = await _guard.RequireAdminAsync(ct);

        // The position becomes a role at sign-in, so it must be one we know.
        if (!Roles.StaffPositions.Contains(request.Position))
            return Result.Failure($"Position must be one of: {string.Join(", ", Roles.StaffPositions)}.");

        return await CreateAccountAsync(
            request.FullName, request.Email, request.Phone, request.Password, Roles.Staff, admin.Name,
            (user, token) => _staffRepo.AddAsync(StaffMappers.CreateFrom(user, request), token),
            "Staff created successfully.", ct);
        }

    public async Task<Result> CreateDoctorAsync(CreateDoctorRequest request, CancellationToken ct = default)
        {
        var admin = await _guard.RequireAdminAsync(ct);

        if (string.IsNullOrWhiteSpace(request.Specialty))
            return Result.Failure("Specialty is required, because patients find doctors by it.");
        if (request.ConsultationFee < 0 || request.ExperienceYears < 0)
            return Result.Failure("Fee and experience cannot be negative.");

        var workingDays = (request.Schedules ?? []).Where(d => d.IsAvailable).ToList();
        if (workingDays.Count == 0)
            return Result.Failure("Select at least one working day.");
        if (workingDays.Any(d => d.EndTime <= d.StartTime))
            return Result.Failure("On every working day the end time must be after the start time.");

        return await CreateAccountAsync(
            request.FullName, request.Email, request.Phone, request.Password, Roles.Doctor, admin.Name,
            async (user, token) =>
            {
                var provider = new Provider(
                    user.FullName,
                    request.Specialty.Trim(),
                    GenerateTagsFromSpecialty(request.Specialty.Trim()),
                    DateTime.Today.Add(workingDays.Min(d => d.StartTime)),
                    DateTime.Today.Add(workingDays.Max(d => d.EndTime)));

                await _providerRepo.AddAsync(provider, token);

                // Flush inside the transaction so the identity value exists
                // before it is assigned to Doctor.ProviderId.
                await _uow.SaveChangesAsync(token);

                var doctor = DoctorMappers.CreateFrom(user, request, admin.Name);
                doctor.ProviderId = provider.Id;
                await _doctorRepo.AddAsync(doctor, token);
            },
            "Doctor added successfully.", ct);
        }

    /// <summary>
    /// Creates a login and its role-specific profile in one transaction, so a
    /// failure part-way never leaves an account without its profile.
    /// </summary>
    private async Task<Result> CreateAccountAsync(
        string? fullName, string? email, string? phone, string? password, string role, string createdBy,
        Func<User, CancellationToken, Task> addProfile, string successMessage, CancellationToken ct)
        {
        if (string.IsNullOrWhiteSpace(fullName)) return Result.Failure("Full name is required.");
        if (fullName.Trim().Length > 100) return Result.Failure("Full name cannot be longer than 100 characters.");

        var normalizedPhone = PhoneNumbers.Normalize(phone);
        if (!PhoneNumbers.IsValid(normalizedPhone)) return Result.Failure("Enter a phone number with 10 to 15 digits.");

        if (PasswordPolicy.Validate(password) is { } weakness) return Result.Failure(weakness);

        try
            {
            var userId = await _uow.ExecuteInTransactionAsync(async token =>
            {
                if (await _userRepo.GetByPhoneAsync(normalizedPhone, token) is not null) return 0;
                if (await _userRepo.GetByEmailAsync(email ?? string.Empty, token) is not null) return 0;

                var user = UserMappers.CreateForRole(fullName, email ?? string.Empty, normalizedPhone, role, createdBy);
                user.UpdatedBy = createdBy;
                user.PasswordHash = _passwordHasher.HashPassword(user, password!);

                await _userRepo.AddAsync(user, token);
                await _uow.SaveChangesAsync(token);
                await addProfile(user, token);

                return user.Id;
            }, ct: ct);

            if (userId == 0) return Result.Failure(DuplicateAccount);

            _logger.LogInformation("Created {Role} account {UserId}", role, userId);
            return Result.Success(successMessage);
            }
        catch (UniqueConstraintException)
            {
            // Two sign-ups raced past the check above; the index let one through.
            return Result.Failure(DuplicateAccount);
            }
        catch (Exception ex) when (ex is not OperationCanceledException)
            {
            _logger.LogError(ex, "Could not create {Role} account for {Phone}", role, Pii.Phone(normalizedPhone));
            return Result.Failure(GenericError);
            }
        }

    private static string GenerateTagsFromSpecialty(string? specialty)
        {
        if (string.IsNullOrWhiteSpace(specialty)) return "";

        return specialty.ToLowerInvariant() switch
            {
                "cardiology" => "chest pain,heart attack,palpitations,angina,hypertension,heart disease",
                "orthopedics" => "bone pain,fracture,joint pain,arthritis,back pain,knee pain,sprain",
                "gynecology" => "pregnancy,menstrual problems,pcos,periods,infertility,prenatal care",
                "dermatology" => "skin rash,acne,eczema,psoriasis,itching,allergy,skin infection",
                "neurology" => "headache,migraine,seizure,stroke,paralysis,tremor,nerve pain",
                "gastroenterology" => "stomach pain,acidity,ulcer,diarrhea,constipation,liver disease",
                "pediatrics" => "child fever,vaccination,newborn,baby cold,infant care,growth issues",
                "ent" => "ear pain,sinus,throat infection,tonsillitis,hearing loss,vertigo",
                "ophthalmology" => "eye pain,blurred vision,cataract,glaucoma,conjunctivitis",
                "pulmonology" => "cough,asthma,breathlessness,pneumonia,lung infection,bronchitis",
                "endocrinology" => "diabetes,thyroid,hormonal imbalance,pcos,weight gain,obesity",
                "urology" => "kidney stone,uti,urinary infection,prostate,bladder pain",
                "psychiatry" => "depression,anxiety,stress,panic attack,bipolar,ocd,insomnia",
                "general medicine" => "fever,fatigue,weakness,cold,flu,body pain,general checkup",
                "rheumatology" => "rheumatoid arthritis,lupus,autoimmune disease,joint inflammation",
                _ => specialty.ToLowerInvariant()
                };
        }


    }

