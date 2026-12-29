using Clinix.Application.Common;
using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Security;
using Clinix.Application.Services;
using Clinix.Domain.Entities;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Infrastructure.Services;

public sealed class AccessLog : IAccessLog
    {
    // A page is rendered twice when it opens and reloads after each action.
    // One entry says as much as five.
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(5);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;

    public AccessLog(IServiceScopeFactory scopes, TimeProvider clock)
        {
        _scopes = scopes;
        _clock = clock;
        }

    public async Task ViewedAsync(Actor actor, string subject, long subjectId, long patientId, CancellationToken ct = default)
        {
        if (actor.PatientId == patientId) return;

        // Its own context: the entry must survive whatever the caller does next.
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var since = now - RepeatWindow;

        if (await db.AuditEntries.AnyAsync(e =>
                e.ActorUserId == actor.UserId && e.AtUtc > since && e.Action == AuditEntry.Viewed
                && e.Subject == subject && e.SubjectId == subjectId, ct))
            return;

        db.AuditEntries.Add(new AuditEntry
            {
            AtUtc = now,
            ActorUserId = actor.UserId,
            ActorName = actor.Name,
            ActorRole = actor.Roles.LastOrDefault() ?? "",
            Action = AuditEntry.Viewed,
            Subject = subject,
            SubjectId = subjectId,
            PatientId = patientId
            });
        await db.SaveChangesAsync(ct);
        }
    }

public sealed class AuditLogService : IAuditLogService
    {
    public const int PageSize = 50;

    private readonly ClinixDbContext _db;
    private readonly AccessGuard _guard;

    public AuditLogService(ClinixDbContext db, AccessGuard guard)
        {
        _db = db;
        _guard = guard;
        }

    public async Task<AuditPageDto> SearchAsync(AuditSearchRequest request, CancellationToken ct = default)
        {
        await _guard.RequireAdminAsync(ct);
        if (request.To < request.From) throw new BusinessRuleException("The end date must be on or after the start date.");

        var from = ClinicTime.At(request.From, TimeSpan.Zero).UtcDateTime;
        var to = ClinicTime.At(request.To.AddDays(1), TimeSpan.Zero).UtcDateTime;

        var entries = _db.AuditEntries.AsNoTracking().Where(e => e.AtUtc >= from && e.AtUtc < to);

        if (request.Person?.Trim() is { Length: > 0 } person) entries = entries.Where(e => e.ActorName.Contains(person));
        if (request.PatientId is { } patientId) entries = entries.Where(e => e.PatientId == patientId);
        if (!string.IsNullOrEmpty(request.Action)) entries = entries.Where(e => e.Action == request.Action);

        var total = await entries.CountAsync(ct);
        var pages = Math.Max(1, (total + PageSize - 1) / PageSize);
        var page = Math.Clamp(request.Page, 1, pages);

        var rows = await entries
            .OrderByDescending(e => e.AtUtc).ThenByDescending(e => e.Id)
            .Skip((page - 1) * PageSize)
            .Take(PageSize)
            .Select(e => new
                {
                Entry = e,
                Patient = _db.Patients.Where(p => p.PatientId == e.PatientId).Select(p => p.User.FullName).FirstOrDefault()
                })
            .ToListAsync(ct);

        return new AuditPageDto(
            rows.Select(r => new AuditEntryDto(
                new DateTimeOffset(DateTime.SpecifyKind(r.Entry.AtUtc, DateTimeKind.Utc)),
                r.Entry.ActorName, r.Entry.ActorRole, r.Entry.Action, r.Entry.Subject, r.Entry.SubjectId,
                r.Patient, r.Entry.Details)).ToList(),
            total, page, pages);
        }
    }
