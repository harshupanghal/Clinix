using System.Data;
using Clinix.Application.Common;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Security;
using Clinix.Application.Services;
using Clinix.Domain.Entities;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Domain.Entities.Clinical;
using Clinix.Domain.Entities.Inventory;
using Clinix.Domain.Entities.System;
using Clinix.Domain.Enums;
using Clinix.Domain.ValueObjects;
using Clinix.Infrastructure.Events;
using Clinix.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Clinix.Infrastructure.Data;

/// <summary>
/// Prepares a new database: the first administrator, and optional demo data.
///
/// The two are separate on purpose. A real deployment needs an administrator to
/// sign in with, and must never receive fifteen doctors with a shared password.
///
/// It writes through the DbContext rather than the application services, because
/// those check who is signed in and at startup nobody is.
/// </summary>
public static class DataSeeder
    {
    private const string SeedName = "ClinixComprehensiveData";
    private const string SeedVersion = "3.0.0";

    private static readonly PasswordHasher<User> Hasher = new();

    public static async Task SeedAsync(IServiceProvider services, CancellationToken ct = default)
        {
        using var scope = services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DataSeeder).FullName!);
        var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        await EnsureAdminAsync(db, uow, config, logger, ct);

        if (config.GetValue("Seeding:Enabled", false))
            await SeedDemoDataAsync(db, uow, config, logger, ct);
        }

    /// <summary>Creates the first administrator if there is none and a password is configured.</summary>
    private static async Task EnsureAdminAsync(
        ClinixDbContext db, IUnitOfWork uow, IConfiguration config, ILogger logger, CancellationToken ct)
        {
        if (await db.Users.AnyAsync(u => u.Role == Roles.Admin && !u.IsDeleted, ct)) return;

        var password = config["SeedAdmin:Password"];
        if (string.IsNullOrWhiteSpace(password))
            {
            logger.LogWarning(
                "There is no administrator account. Set SeedAdmin:Password (environment variable " +
                "SeedAdmin__Password) and restart to create one.");
            return;
            }

        if (PasswordPolicy.Validate(password) is { } weakness)
            throw new InvalidOperationException($"SeedAdmin:Password is not acceptable. {weakness}");

        var phone = PhoneNumbers.Normalize(config["SeedAdmin:Phone"] ?? "9876543210");
        if (!PhoneNumbers.IsValid(phone))
            throw new InvalidOperationException("SeedAdmin:Phone must have 10 to 15 digits.");

        await uow.ExecuteInTransactionAsync(async token =>
        {
            db.Users.Add(NewUser(
                config["SeedAdmin:Name"] ?? "Administrator",
                config["SeedAdmin:Email"] ?? "admin@clinix.local",
                phone, Roles.Admin, password));
            await uow.SaveChangesAsync(token);
            return true;
        }, ct: ct);

        logger.LogInformation("Administrator account created. Sign in with the configured phone number.");
        }

    /// <summary>All or nothing: a failure rolls everything back and the next start tries again.</summary>
    private static async Task SeedDemoDataAsync(
        ClinixDbContext db, IUnitOfWork uow, IConfiguration config, ILogger logger, CancellationToken ct)
        {
        if (await db.SeedStatuses.AnyAsync(s => s.SeedName == SeedName && s.Version == SeedVersion && s.IsCompleted, ct))
            {
            logger.LogInformation("Demo data is already present.");
            return;
            }

        var password = config["Seeding:DefaultUserPassword"];
        if (string.IsNullOrWhiteSpace(password))
            {
            logger.LogWarning(
                "Demo data was skipped: Seeding:DefaultUserPassword is not set.");
            return;
            }

        if (PasswordPolicy.Validate(password) is { } weakness)
            throw new InvalidOperationException($"Seeding:DefaultUserPassword is not acceptable. {weakness}");

        var demoPhones = SeedData.Doctors.Select(d => d.Phone).ToList();
        if (await db.Users.AnyAsync(u => demoPhones.Contains(u.Phone), ct))
            {
            logger.LogWarning("Demo data was skipped: some demo accounts already exist in this database.");
            return;
            }

        // Nobody should be emailed about appointments that never happened.
        DomainEventDispatcher.IsSeeding = true;
        try
            {
            await uow.ExecuteInTransactionAsync(async token =>
            {
                var calendars = await AddDoctorsAsync(db, uow, password, token);
                var patients = await AddPatientsAsync(db, uow, password, token);
                AddStaff(db, password);
                AddInventory(db);
                var completed = AddAppointments(db, calendars, patients);
                await uow.SaveChangesAsync(token); // the records need the appointments' ids
                AddVisitRecords(db, calendars, completed);

                var status = await db.SeedStatuses
                    .FirstOrDefaultAsync(s => s.SeedName == SeedName && s.Version == SeedVersion, token);
                if (status is null)
                    {
                    status = new SeedStatus { SeedName = SeedName, Version = SeedVersion, ExecutedBy = "System" };
                    db.SeedStatuses.Add(status);
                    }

                status.ExecutedAt = DateTime.UtcNow;
                status.IsCompleted = true;
                status.ErrorMessage = null;

                await uow.SaveChangesAsync(token);
                return true;
            }, ct: ct);
            }
        finally
            {
            DomainEventDispatcher.IsSeeding = false;
            }

        logger.LogInformation(
            "Demo data created: {Doctors} doctors, {Patients} patients, {Staff} staff",
            SeedData.Doctors.Count, SeedData.Patients.Count, SeedData.Staff.Count);
        }

    private sealed record Calendar(Provider Provider, WorkingWeek Week);

    private static async Task<List<Calendar>> AddDoctorsAsync(
        ClinixDbContext db, IUnitOfWork uow, string password, CancellationToken ct)
        {
        var calendars = new List<Calendar>();

        for (var i = 0; i < SeedData.Doctors.Count; i++)
            {
            var person = SeedData.Doctors[i];
            var field = SeedData.Providers[i];
            var profile = SeedData.DoctorProfiles[i];

            var week = WeekFor(field.Specialty);
            var working = week.Where(d => d.IsAvailable).ToList();

            var provider = new Provider(
                person.FullName, field.Specialty, field.Keywords,
                DateTime.Today.Add(working.Min(d => d.StartTime)),
                DateTime.Today.Add(working.Max(d => d.EndTime)));
            db.Providers.Add(provider);
            await uow.SaveChangesAsync(ct); // Doctor.ProviderId is a plain column, so the id must exist first

            db.Doctors.Add(new Doctor
                {
                User = NewUser(person.FullName, person.Email, person.Phone, Roles.Doctor, password),
                ProviderId = provider.Id,
                Degree = profile.Degree,
                Specialty = field.Specialty,
                LicenseNumber = profile.LicenseNumber,
                ExperienceYears = profile.ExperienceYears,
                RoomNumber = profile.RoomNumber,
                ConsultationFee = profile.ConsultationFee,
                IsActive = true,
                IsOnDuty = true,
                CreatedBy = "system",
                Schedules = week
                });

            calendars.Add(new Calendar(provider, new WorkingWeek(
                working.ToDictionary(d => d.DayOfWeek, d => new WorkingHours(d.StartTime, d.EndTime)))));
            }

        await uow.SaveChangesAsync(ct);
        return calendars;
        }

    private static async Task<List<Patient>> AddPatientsAsync(
        ClinixDbContext db, IUnitOfWork uow, string password, CancellationToken ct)
        {
        var patients = SeedData.Patients.Zip(SeedData.PatientProfiles, (person, profile) =>
            {
            var user = NewUser(person.FullName, person.Email, person.Phone, Roles.Patient, password);
            user.IsProfileCompleted = true;

            return new Patient
                {
                User = user,
                Gender = profile.Gender,
                DateOfBirth = profile.DateOfBirth,
                BloodGroup = profile.BloodGroup,
                EmergencyContactName = profile.EmergencyName,
                EmergencyContactNumber = profile.EmergencyPhone,
                MedicalRecordNumber = profile.MRN,
                KnownAllergies = profile.Allergies
                };
            }).ToList();

        db.Patients.AddRange(patients);
        await uow.SaveChangesAsync(ct);
        return patients;
        }

    private static void AddStaff(ClinixDbContext db, string password)
        => db.Staffs.AddRange(SeedData.Staff.Select(person => new Staff
            {
            User = NewUser(person.FullName, person.Email, person.Phone, Roles.Staff, password),
            Position = person.Position,
            Department = person.Department,
            IsActive = true
            }));

    private static void AddInventory(ClinixDbContext db)
        => db.InventoryItems.AddRange(SeedData.Inventory.Select(item => new InventoryItem
            {
            Name = item.Name,
            Type = item.Type,
            Category = item.Category,
            Unit = item.Unit,
            MinStock = item.MinStock,
            CurrentStock = item.CurrentStock
            }));

    /// <summary>
    /// A month of history and a month ahead for every doctor, always inside
    /// their working hours so the demo calendar looks like a real one.
    /// </summary>
    private static List<Appointment> AddAppointments(ClinixDbContext db, List<Calendar> calendars, List<Patient> patients)
        {
        AppointmentType[] types =
            [AppointmentType.Consultation, AppointmentType.Consultation, AppointmentType.FollowUp,
             AppointmentType.Procedure, AppointmentType.Telehealth];

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var takenByPatient = new HashSet<(long PatientId, DateTimeOffset Start)>();
        var completed = new List<Appointment>();
        var n = 0;

        for (var doctor = 0; doctor < calendars.Count; doctor++)
            {
            var (provider, week) = calendars[doctor];

            for (var offset = -28; offset <= 28; offset++)
                {
                // Busier around today, sparser further away.
                var perDay = Math.Abs(offset) <= 1 ? 4 : (offset + doctor + 60) % 4 == 0 ? 1 : 0;
                if (perDay == 0 || week.WindowOn(today.AddDays(offset)) is not { } window) continue;

                var slots = (int)((window.End - window.Start) / ProviderAvailability.SlotLength);

                for (var k = 0; k < perDay; k++, n++)
                    {
                    var start = window.Start + ProviderAvailability.SlotLength * ((doctor * 3 + k * 4 + n % 3) % slots);
                    var patient = patients[n % patients.Count];

                    // Nobody can be in two consulting rooms at once.
                    if (!takenByPatient.Add((patient.PatientId, start))) continue;

                    var appointment = Appointment.Schedule(
                        patient.PatientId, provider.Id, types[n % types.Length],
                        new DateRange(start, start + ProviderAvailability.SlotLength),
                        $"Demo visit: {provider.Specialty}");

                    if (start + ProviderAvailability.SlotLength < now)
                        {
                        if (n % 9 == 0) appointment.MarkNoShow(now);
                        else if (n % 7 == 0) appointment.Cancel("Patient asked to cancel");
                        else
                            {
                            appointment.Complete();
                            completed.Add(appointment);
                            }
                        }
                    else if (n % 3 != 0)
                        {
                        appointment.Approve();
                        }

                    db.Appointments.Add(appointment);
                    }
                }
            }

        return completed;
        }

    /// <summary>
    /// A record and a prescription for every past visit. The latest ones still
    /// wait at the pharmacy, so its queue is not empty.
    /// </summary>
    private static void AddVisitRecords(ClinixDbContext db, List<Calendar> calendars, List<Appointment> completed)
        {
        var specialtyOf = calendars.ToDictionary(c => c.Provider.Id, c => c.Provider.Specialty);
        var chemist = SeedData.Staff.First(s => s.Position == Roles.Chemist).FullName;
        var waitingSince = DateTimeOffset.UtcNow.AddDays(-2);

        foreach (var appointment in completed)
            {
            var (diagnosis, medicine, dosage, quantity, days) = SeedData.Visits[specialtyOf[appointment.ProviderId]];
            var written = appointment.When.End;

            var record = VisitRecord.For(appointment, written);
            record.Write(diagnosis, null, "Come back if it does not improve.",
                VitalSigns.Create(36.8m, 122, 79, 74, null), written, isDraft: false);

            var item = PrescriptionItem.Create(medicine, dosage, quantity, days, "After food");
            if (written < waitingSince) item.Dispense(quantity, chemist, written);
            record.Prescribe([item]);

            db.VisitRecords.Add(record);
            }
        }

    private static User NewUser(string name, string email, string phone, string role, string password)
        {
        var user = new User
            {
            FullName = name,
            Email = email,
            Phone = phone,
            Role = role,
            CreatedBy = "system",
            UpdatedBy = "system",
            CreatedAt = DateTime.UtcNow
            };
        user.PasswordHash = Hasher.HashPassword(user, password);
        return user;
        }

    private static List<DoctorSchedule> WeekFor(string specialty)
        {
        var schedules = new List<DoctorSchedule>();
        DayOfWeek[] workingDays;
        TimeSpan startTime, endTime;

        switch (specialty)
            {
            case "Psychiatry":
                workingDays = new[] { DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday, DayOfWeek.Saturday };
                startTime = new TimeSpan(11, 0, 0);
                endTime = new TimeSpan(19, 0, 0);
                break;
            case "General Medicine":
                workingDays = Enum.GetValues<DayOfWeek>();
                startTime = new TimeSpan(8, 0, 0);
                endTime = new TimeSpan(20, 0, 0);
                break;
            case "Pediatrics":
            case "Gynecology":
                workingDays = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday };
                startTime = new TimeSpan(9, 0, 0);
                endTime = new TimeSpan(17, 0, 0);
                break;
            default:
                workingDays = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday };
                startTime = new TimeSpan(9, 0, 0);
                endTime = new TimeSpan(17, 0, 0);
                break;
            }

        foreach (var day in Enum.GetValues<DayOfWeek>())
            {
            var isWorking = workingDays.Contains(day);
            schedules.Add(new DoctorSchedule
                {
                DayOfWeek = day,
                StartTime = isWorking ? startTime : TimeSpan.Zero,
                EndTime = isWorking ? endTime : TimeSpan.Zero,
                IsAvailable = isWorking,
                Notes = isWorking ? $"Regular {specialty} hours" : "Day off"
                });
            }

        return schedules;
        }

    #region Demo data

    private static class SeedData
        {
        /// <summary>
        /// Doctor users - Phone numbers are the login names
        /// </summary>
        public static readonly List<UserSeedData> Doctors = new()
        {
            new("Dr. Ramesh Gupta", "ramesh.gupta@example.com", "9100000001"),
            new("Dr. Himanshu Jhajaria", "himanshu.jhajaria@example.com", "9100000016"),
            new("Dr. Priya Nair", "priya.nair@example.com", "9100000002"),
            new("Dr. Arjun Verma", "arjun.verma@example.com", "9100000003"),
            new("Dr. Anjali Reddy", "anjali.reddy@example.com", "9100000004"),
            new("Dr. Vikram Menon", "vikram.menon@example.com", "9100000005"),
            new("Dr. Sunil Iyer", "sunil.iyer@example.com", "9100000006"),
            new("Dr. Meera Joshi", "meera.joshi@example.com", "9100000007"),
            new("Dr. Rajesh Kumar", "rajesh.kumar@example.com", "9100000008"),
            new("Dr. Kavita Shah", "kavita.shah@example.com", "9100000009"),
            new("Dr. Ashok Pillai", "ashok.pillai@example.com", "9100000010"),
            new("Dr. Lakshmi Rao", "lakshmi.rao@example.com", "9100000011"),
            new("Dr. Karan Desai", "karan.desai@example.com", "9100000012"),
            new("Dr. Ritu Bansal", "ritu.bansal@example.com", "9100000013"),
            new("Dr. Anil Shetty", "anil.shetty@example.com", "9100000014")
        };

        /// <summary>
        /// Patient users - Phone numbers are the login names
        /// </summary>
        public static readonly List<UserSeedData> Patients = new()
        {
            new("Ravi Mehta", "ravi.mehta@example.com", "9200000001"),
            new("Neha Sharma", "neha.sharma@example.com", "9200000002"),
            new("Harsh Panghal", "harsh.panghal@example.com", "9200000006"),
            new("Anjali Desai", "anjali.desai@example.com", "9200000004"),
            new("Karan Singh", "karan.singh@example.com", "9200000005"),
            new("Suresh Kumar", "suresh.kumar@example.com", "9200000003")
        };

        /// <summary>
        /// Staff users - Phone numbers are the login names
        /// </summary>
        public static readonly List<StaffSeedData> Staff = new()
        {
            new("Pooja Joshi", "pooja.joshi@example.com", "9300000001", "Receptionist", "Front Desk"),
            new("Vikram Singh", "vikram.singh@example.com", "9300000002", "Chemist", "Pharmacy")
        };

        /// <summary>
        /// 15 Provider specialties - Maps 1:1 with Doctors
        /// </summary>
        public static readonly List<ProviderSeedData> Providers = new()
        {
            new("Cardiology", "chest pain,heart attack,palpitations,angina,cardiac arrest,hypertension"),
            new("Orthopedics", "bone pain,fracture,joint pain,arthritis,back pain,knee pain,sprain"),
            new("Gynecology", "pregnancy,menstrual problems,pcos,periods,cramps,ovarian cyst,fertility"),
            new("Dermatology", "skin rash,acne,eczema,psoriasis,itching,allergy,dermatitis,hives"),
            new("Neurology", "headache,migraine,seizure,stroke,paralysis,tremor,parkinson,epilepsy"),
            new("Gastroenterology", "stomach pain,acidity,gastritis,ulcer,diarrhea,constipation,ibs"),
            new("Pediatrics", "child fever,vaccination,newborn,baby cold,infant care,immunization"),
            new("ENT", "ear pain,sinus,throat infection,tonsillitis,hearing loss,vertigo"),
            new("Ophthalmology", "eye pain,blurred vision,cataract,glaucoma,pink eye,vision loss"),
            new("Pulmonology", "cough,asthma,breathlessness,copd,pneumonia,bronchitis"),
            new("Endocrinology", "diabetes,thyroid,hormonal imbalance,pcos,weight gain,metabolic"),
            new("Urology", "kidney stone,uti,urinary infection,prostate,bladder pain,kidney pain"),
            new("Psychiatry", "depression,anxiety,stress,panic attack,bipolar,ocd,mental health"),
            new("General Medicine", "fever,fatigue,weakness,cold,flu,body pain,general checkup"),
            new("Rheumatology", "rheumatoid arthritis,lupus,autoimmune disease,joint inflammation")
        };

        /// <summary>
        /// Patient profiles - Maps 1:1 with Patients
        /// </summary>
        public static readonly List<PatientProfileData> PatientProfiles = new()
        {
            new("Male", new DateTime(1985, 5, 15), "B+", "Sunita Mehta", "9400000001", "MRN1000"),
            new("Female", new DateTime(1992, 8, 22), "O+", "Raj Sharma", "9400000002", "MRN1001", "Penicillin"),
            new("Male", new DateTime(1978, 3, 10), "A-", "Manish Kumar", "9400000003", "MRN1002"),
            new("Female", new DateTime(1995, 11, 5), "AB+", "Vikram Desai", "9400000004", "MRN1003", "Sulfa drugs"),
            new("Male", new DateTime(1988, 7, 30), "O-", "Priya Singh", "9400000005", "MRN1004"),
            new("Male", new DateTime(2001, 1, 19), "A+", "Arun Rao", "9400000006", "MRN1005")
        };

        /// <summary>
        /// Doctor profiles with unique license numbers
        /// </summary>
        public static readonly List<DoctorProfileData> DoctorProfiles = new()
        {
            new("MBBS, MD (Cardiology)", 12, "A101", 800m, "LIC100001"),
            new("MBBS, MS (Orthopedics)", 10, "A102", 750m, "LIC100002"),
            new("MBBS, DGO", 8, "B101", 700m, "LIC100003"),
            new("MBBS, MD (Dermatology)", 7, "B102", 650m, "LIC100004"),
            new("MBBS, DM (Neurology)", 15, "C101", 1000m, "LIC100005"),
            new("MBBS, MD (Gastroenterology)", 11, "C102", 850m, "LIC100006"),
            new("MBBS, MD (Pediatrics)", 9, "D101", 700m, "LIC100007"),
            new("MBBS, MS (ENT)", 8, "D102", 650m, "LIC100008"),
            new("MBBS, MS (Ophthalmology)", 10, "E101", 700m, "LIC100009"),
            new("MBBS, MD (Pulmonology)", 12, "E102", 800m, "LIC100010"),
            new("MBBS, MD (Endocrinology)", 9, "A103", 750m, "LIC100011"),
            new("MBBS, MS (Urology)", 11, "B103", 850m, "LIC100012"),
            new("MBBS, MD (Psychiatry)", 14, "C103", 900m, "LIC100013"),
            new("MBBS, MD", 6, "D103", 600m, "LIC100014"),
            new("MBBS, MD (Rheumatology)", 10, "E103", 750m, "LIC100015")
        };

        /// <summary>One plausible visit per specialty. Invented, and not medical advice.</summary>
        public static readonly Dictionary<string, (string Diagnosis, string Medicine, string Dosage, int Quantity, int Days)> Visits = new()
        {
            ["Cardiology"] = ("Hypertension, stage 1", "Amlodipine", "1 tablet in the morning", 30, 30),
            ["Orthopedics"] = ("Knee strain", "Ibuprofen", "1 tablet twice a day", 10, 5),
            ["Gynecology"] = ("Menstrual cramps", "Paracetamol", "1 tablet up to three times a day", 9, 3),
            ["Dermatology"] = ("Contact dermatitis", "Cetirizine", "1 tablet at night", 10, 10),
            ["Neurology"] = ("Tension headache", "Paracetamol", "1 tablet up to three times a day", 12, 4),
            ["Gastroenterology"] = ("Gastritis", "Omeprazole", "1 capsule before breakfast", 14, 14),
            ["Pediatrics"] = ("Viral fever", "Paracetamol", "Half a tablet up to three times a day", 5, 3),
            ["ENT"] = ("Allergic rhinitis", "Cetirizine", "1 tablet at night", 14, 14),
            ["Ophthalmology"] = ("Dry eyes", "Artificial Tears", "1 drop in each eye, four times a day", 1, 14),
            ["Pulmonology"] = ("Mild asthma", "Salbutamol Inhaler", "2 puffs when needed", 1, 30),
            ["Endocrinology"] = ("Type 2 diabetes", "Metformin", "1 tablet with dinner", 30, 30),
            ["Urology"] = ("Kidney stone, small", "Ibuprofen", "1 tablet twice a day", 10, 5),
            ["Psychiatry"] = ("Stress and poor sleep", "Vitamin B Complex", "1 tablet with breakfast", 30, 30),
            ["General Medicine"] = ("Common cold", "Paracetamol", "1 tablet up to three times a day", 9, 3),
            ["Rheumatology"] = ("Joint inflammation", "Ibuprofen", "1 tablet twice a day", 14, 7)
        };

        /// <summary>
        /// Inventory, including every medicine the demo visits prescribe
        /// </summary>
        public static readonly List<InventorySeedData> Inventory = new()
        {
            new("Paracetamol", "Medicine", "Analgesic", "Tablets", 50, 200),
            new("Amoxicillin", "Medicine", "Antibiotic", "Capsules", 40, 120),
            new("Ibuprofen", "Medicine", "Analgesic", "Tablets", 50, 300),
            new("Cetirizine", "Medicine", "Antihistamine", "Tablets", 30, 150),
            new("Omeprazole", "Medicine", "Antacid", "Capsules", 40, 160),
            new("Amlodipine", "Medicine", "Antihypertensive", "Tablets", 40, 180),
            new("Metformin", "Medicine", "Antidiabetic", "Tablets", 60, 240),
            new("Salbutamol Inhaler", "Medicine", "Bronchodilator", "Pieces", 10, 12),
            new("Artificial Tears", "Medicine", "Eye Drops", "Bottles", 10, 25),
            new("Vitamin B Complex", "Medicine", "Supplement", "Tablets", 30, 200),
            new("Syringe 5ml", "Consumable", "Injection", "Pieces", 100, 500),
            new("Glucose Bottle", "Consumable", "IV Fluid", "Bottles", 30, 80),
            new("Stethoscope", "Equipment", "Diagnostic", "Pieces", 5, 15),
            new("Blood Pressure Monitor", "Equipment", "Diagnostic", "Pieces", 10, 25),
            new("Surgical Gloves", "Consumable", "PPE", "Pairs", 200, 1000),
            new("Face Masks", "Consumable", "PPE", "Pieces", 500, 2000)
        };
        }

    private record UserSeedData(string FullName, string Email, string Phone);
    private record StaffSeedData(string FullName, string Email, string Phone, string Position, string Department);
    private record ProviderSeedData(string Specialty, string Keywords);
    private record PatientProfileData(string Gender, DateTime DateOfBirth, string BloodGroup, string EmergencyName, string EmergencyPhone, string MRN, string? Allergies = null);
    private record DoctorProfileData(string Degree, int ExperienceYears, string RoomNumber, decimal ConsultationFee, string LicenseNumber);
    private record InventorySeedData(string Name, string Type, string Category, string Unit, int MinStock, int CurrentStock);

    #endregion
    }
