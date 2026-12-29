namespace Clinix.Application.Services;

using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Security;
using Clinix.Domain.Entities;
using Clinix.Domain.Enums;
using Clinix.Domain.Interfaces;

public sealed class ProviderAppService : IProviderAppService
    {
    private const int MaxTagsLength = 1000;
    private const int MaxKeywords = 10;

    private readonly IProviderRepository _providers;
    private readonly IAppointmentRepository _appointments;
    private readonly IDoctorScheduleRepository _schedules;
    private readonly ProviderAvailability _availability;
    private readonly AccessGuard _guard;
    private readonly IUnitOfWork _uow;
    private readonly TimeProvider _clock;

    public ProviderAppService(
        IProviderRepository providers,
        IAppointmentRepository appointments,
        IDoctorScheduleRepository schedules,
        ProviderAvailability availability,
        AccessGuard guard,
        IUnitOfWork uow,
        TimeProvider clock)
        {
        _providers = providers;
        _appointments = appointments;
        _schedules = schedules;
        _availability = availability;
        _guard = guard;
        _uow = uow;
        _clock = clock;
        }

    public async Task<ProviderDto?> GetByIdAsync(long id, CancellationToken ct = default)
        => await _providers.GetByIdAsync(id, ct) is { } provider ? ToDto(provider) : null;

    public async Task<List<ProviderDto>> GetAllAsync(CancellationToken ct = default)
        => (await _providers.SearchAsync([], ct: ct)).Select(ToDto).ToList();

    /// <summary>
    /// Finds doctors for a description of symptoms, best match first.
    /// The query is health information, so it is never logged.
    /// </summary>
    public async Task<List<ProviderDto>> RecommendAsync(ProviderRecommendationRequest request, CancellationToken ct = default)
        {
        var keywords = (request.Query ?? string.Empty)
            .ToLowerInvariant()
            .Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(k => k.Length >= 2)
            .Distinct()
            .Take(MaxKeywords)
            .ToArray();

        if (keywords.Length == 0) return [];

        var matches = await _providers.SearchAsync(keywords, bookableOnly: true, ct);

        return matches
            .OrderByDescending(p => keywords.Count(k => Matches(p, k)))
            .ThenBy(p => p.Name)
            .Select(ToDto)
            .ToList();
        }

    public async Task<List<(DateTimeOffset Start, DateTimeOffset End)>> GetAvailableSlotsAsync(AvailableSlotsRequest request, CancellationToken ct = default)
        {
        var provider = await _providers.GetByIdAsync(request.ProviderId, ct)
            ?? throw new KeyNotFoundException("Provider not found.");

        var week = await _availability.GetWeekAsync(provider, ct);
        if (week.WindowOn(request.Day) is not { } window) return [];

        // Only open appointments hold a slot. A cancelled or rejected one frees it.
        var busy = (await _appointments.GetByProviderAsync(provider.Id, window.Start, window.End, ct))
            .Where(a => a.Status.BlocksSlot())
            .Select(a => a.When)
            .ToList();

        var now = _clock.GetUtcNow();
        var slots = new List<(DateTimeOffset Start, DateTimeOffset End)>();

        for (var start = window.Start; start + ProviderAvailability.SlotLength <= window.End; start += ProviderAvailability.SlotLength)
            {
            var end = start + ProviderAvailability.SlotLength;
            if (start <= now) continue;
            if (busy.Any(b => start < b.End && b.Start < end)) continue;
            slots.Add((start, end));
            }

        return slots;
        }

    public async Task<bool> UpdateTagsAsync(long providerId, string tags, CancellationToken ct = default)
        {
        await _guard.RequireAdminAsync(ct);

        var cleaned = string.Join(",", (tags ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant())
            .Distinct());

        if (cleaned.Length > MaxTagsLength)
            throw new BusinessRuleException($"Tags cannot be longer than {MaxTagsLength} characters in total.");

        return await _uow.ExecuteInTransactionAsync(async token =>
        {
            var provider = await _providers.GetByIdAsync(providerId, token);
            if (provider is null) return false;

            provider.UpdateTags(cleaned);
            return true;
        }, ct: ct);
        }

    public async Task<bool> UpdateWorkingHoursAsync(UpdateProviderWorkingHoursRequest request, CancellationToken ct = default)
        {
        await _guard.RequireProviderAsync(request.ProviderId, ct);

        if (request.WorkEnd.TimeOfDay <= request.WorkStart.TimeOfDay)
            throw new BusinessRuleException("The end time must be after the start time.");

        return await _uow.ExecuteInTransactionAsync(async token =>
        {
            var provider = await _providers.GetByIdAsync(request.ProviderId, token);
            if (provider is null) return false;

            provider.UpdateWorkingHours(request.WorkStart, request.WorkEnd);

            // The weekly pattern is what booking reads, so the new hours must reach it too.
            await _schedules.SetHoursAsync(
                provider.Id, request.WorkStart.TimeOfDay, request.WorkEnd.TimeOfDay, token);
            return true;
        }, ct: ct);
        }

    private static bool Matches(Provider provider, string keyword)
        => Contains(provider.Tags, keyword)
           || Contains(provider.Specialty, keyword)
           || Contains(provider.Name, keyword);

    private static bool Contains(string? text, string keyword)
        => text?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true;

    private static ProviderDto ToDto(Provider p)
        => new(p.Id, p.Name, p.Specialty, p.Tags ?? string.Empty, p.WorkStartTime, p.WorkEndTime);
    }
