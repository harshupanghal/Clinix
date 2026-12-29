using Clinix.Domain.Entities;

namespace Clinix.Application.Security;

/// <summary>
/// Authorization at the service boundary.
///
/// Pages carry [Authorize] too, but that only decides who can open a page. These
/// checks decide who can act on a given record, and they hold for any caller:
/// a new page, an API, or a component that forgot to check.
/// </summary>
public sealed class AccessGuard
    {
    private readonly IActorProvider _actors;

    public AccessGuard(IActorProvider actors) => _actors = actors;

    public async Task<Actor> RequireSignedInAsync(CancellationToken ct = default)
        => await _actors.GetAsync(ct) ?? throw new ForbiddenException("Please sign in to continue.");

    public async Task<Actor> RequireAnyRoleAsync(CancellationToken ct, params string[] roles)
        {
        var actor = await RequireSignedInAsync(ct);
        return roles.Any(actor.IsInRole) ? actor : throw new ForbiddenException();
        }

    public Task<Actor> RequireAdminAsync(CancellationToken ct = default)
        => RequireAnyRoleAsync(ct, Roles.Admin);

    /// <summary>The patient themselves, or an administrator.</summary>
    public async Task<Actor> RequirePatientAsync(long patientId, CancellationToken ct = default)
        {
        var actor = await RequireSignedInAsync(ct);
        return actor.IsAdmin || IsPatient(actor, patientId) ? actor : throw new ForbiddenException();
        }

    /// <summary>Reception, or an administrator.</summary>
    public Task<Actor> RequireFrontDeskAsync(CancellationToken ct = default)
        => RequireAnyRoleAsync(ct, Roles.Admin, Roles.Receptionist);

    /// <summary>The pharmacy, or an administrator.</summary>
    public Task<Actor> RequirePharmacyAsync(CancellationToken ct = default)
        => RequireAnyRoleAsync(ct, Roles.Admin, Roles.Chemist);

    /// <summary>The patient themselves, or someone who arranges appointments for them.</summary>
    public async Task<Actor> RequirePatientOrFrontDeskAsync(long patientId, CancellationToken ct = default)
        {
        var actor = await RequireSignedInAsync(ct);
        return actor.IsAdmin || actor.IsInRole(Roles.Receptionist) || IsPatient(actor, patientId)
            ? actor
            : throw new ForbiddenException();
        }

    /// <summary>Either party to the appointment, or someone who arranges appointments for them.</summary>
    public async Task<Actor> RequireAppointmentPartyOrFrontDeskAsync(Appointment appointment, CancellationToken ct = default)
        {
        var actor = await RequireSignedInAsync(ct);
        return actor.IsInRole(Roles.Receptionist) ? actor : await RequireAppointmentPartyAsync(appointment, ct);
        }

    /// <summary>The doctor who owns this calendar, or an administrator.</summary>
    public async Task<Actor> RequireProviderAsync(long providerId, CancellationToken ct = default)
        {
        var actor = await RequireSignedInAsync(ct);
        return actor.IsAdmin || IsProvider(actor, providerId) ? actor : throw new ForbiddenException();
        }

    /// <summary>Only the doctor who sees the patient. Administrators do not write medical records.</summary>
    public async Task<Actor> RequireTreatingDoctorAsync(long providerId, CancellationToken ct = default)
        {
        var actor = await RequireSignedInAsync(ct);
        return IsProvider(actor, providerId) ? actor : throw new ForbiddenException();
        }

    /// <summary>Either party to the appointment, or an administrator.</summary>
    public async Task<Actor> RequireAppointmentPartyAsync(Appointment appointment, CancellationToken ct = default)
        {
        var actor = await RequireSignedInAsync(ct);
        return actor.IsAdmin
               || IsPatient(actor, appointment.PatientId)
               || IsProvider(actor, appointment.ProviderId)
            ? actor
            : throw new ForbiddenException();
        }

    /// <summary>The account holder, or an administrator.</summary>
    public async Task<Actor> RequireSelfOrAdminAsync(long userId, CancellationToken ct = default)
        {
        var actor = await RequireSignedInAsync(ct);
        return actor.IsAdmin || actor.UserId == userId ? actor : throw new ForbiddenException();
        }

    private static bool IsPatient(Actor actor, long patientId)
        => actor.IsInRole(Roles.Patient) && actor.PatientId == patientId;

    private static bool IsProvider(Actor actor, long providerId)
        => actor.IsInRole(Roles.Doctor) && actor.ProviderId == providerId;
    }
