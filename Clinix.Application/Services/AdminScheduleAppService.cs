namespace Clinix.Application.Services;

using Clinix.Application.Common;
using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Security;
using Clinix.Domain.Entities;
using Clinix.Domain.Enums;
using Clinix.Domain.Interfaces;

public sealed class AdminScheduleAppService : IAdminScheduleAppService
    {
    /// <summary>Each day costs a row per doctor, so an open-ended range would be a self-inflicted outage.</summary>
    public const int MaxRangeDays = 31;

    private readonly IProviderRepository _providers;
    private readonly IAppointmentRepository _appointments;
    private readonly ProviderAvailability _availability;
    private readonly AccessGuard _guard;

    public AdminScheduleAppService(
        IProviderRepository providers,
        IAppointmentRepository appointments,
        ProviderAvailability availability,
        AccessGuard guard)
        {
        _providers = providers;
        _appointments = appointments;
        _availability = availability;
        _guard = guard;
        }

    public async Task<List<DoctorDayViewDto>> GetMasterScheduleAsync(
        AdminScheduleRequest request,
        CancellationToken ct = default)
        {
        await _guard.RequireAdminAsync(ct);

        if (request.EndDate < request.StartDate)
            throw new BusinessRuleException("The end date must be on or after the start date.");
        if (request.EndDate.DayNumber - request.StartDate.DayNumber >= MaxRangeDays)
            throw new BusinessRuleException($"Please choose a range of {MaxRangeDays} days or fewer.");

        var result = new List<DoctorDayViewDto>();

        foreach (var provider in await GetProvidersAsync(request, ct))
            {
            var week = await _availability.GetWeekAsync(provider, ct);

            // One query per doctor for the whole range, not one per day.
            var appointments = await _appointments.GetByProviderAsync(
                provider.Id,
                ClinicTime.At(request.StartDate, TimeSpan.Zero),
                ClinicTime.At(request.EndDate.AddDays(1), TimeSpan.Zero),
                ct);

            for (var date = request.StartDate; date <= request.EndDate; date = date.AddDays(1))
                {
                var view = BuildDay(provider, date, week, appointments, request);

                if (view.UtilizationPercent < request.MinUtilizationPercent) continue;
                if (view.UtilizationPercent > request.MaxUtilizationPercent) continue;

                result.Add(view);
                }
            }

        return result.OrderBy(r => r.Date).ThenBy(r => r.DoctorName).ToList();
        }

    public async Task<AdminScheduleStatsDto> GetDashboardStatsAsync(DateOnly date, CancellationToken ct = default)
        {
        await _guard.RequireAdminAsync(ct);

        var start = ClinicTime.At(date, TimeSpan.Zero);
        var end = ClinicTime.At(date.AddDays(1), TimeSpan.Zero);

        var all = new List<Appointment>();
        var totalSlots = 0;
        var bookedSlots = 0;

        foreach (var provider in await _providers.SearchAsync([], bookableOnly: true, ct))
            {
            var appointments = await _appointments.GetByProviderAsync(provider.Id, start, end, ct);
            all.AddRange(appointments);

            var week = await _availability.GetWeekAsync(provider, ct);
            var slots = BuildSlots(provider, week.WindowOn(date), appointments);

            totalSlots += slots.Count;
            bookedSlots += slots.Count(s => s.Status == SlotStatus.Booked);
            }

        return new AdminScheduleStatsDto(
            all.Count(HoldsTime),
            all.Count(a => a.Status is AppointmentStatus.Pending or AppointmentStatus.Scheduled),
            totalSlots - bookedSlots,
            Percent(bookedSlots, totalSlots),
            all.Count(a => a.Status == AppointmentStatus.NoShow),
            all.Count(a => a.Status == AppointmentStatus.Completed));
        }

    public async Task<List<string>> GetAllSpecialtiesAsync(CancellationToken ct = default)
        {
        await _guard.RequireAdminAsync(ct);

        return (await _providers.SearchAsync([], ct: ct))
            .Select(p => p.Specialty)
            .Distinct()
            .OrderBy(s => s)
            .ToList();
        }

    private async Task<List<Provider>> GetProvidersAsync(AdminScheduleRequest request, CancellationToken ct)
        {
        if (request.ProviderId is { } id)
            return await _providers.GetByIdAsync(id, ct) is { } provider ? [provider] : [];

        var providers = await _providers.SearchAsync([], bookableOnly: true, ct);

        // Exact match. A keyword search would also return doctors who merely mention the specialty in a tag.
        return request.Specialty is null
            ? providers
            : providers.Where(p => p.Specialty == request.Specialty).ToList();
        }

    private static DoctorDayViewDto BuildDay(
        Provider provider, DateOnly date, WorkingWeek week, List<Appointment> appointments, AdminScheduleRequest request)
        {
        var window = week.WindowOn(date);
        var slots = BuildSlots(provider, window, appointments);
        var booked = slots.Count(s => s.Status == SlotStatus.Booked);

        // Filters choose what is listed. Utilization always describes the whole day.
        var visible = slots.Where(s =>
            (!request.ShowOnlyAvailable || s.Status == SlotStatus.Available) &&
            (request.Statuses is not { Count: > 0 } statuses
             || s.AppointmentStatus is null
             || statuses.Contains(s.AppointmentStatus.Value))).ToList();

        return new DoctorDayViewDto(
            provider.Id, provider.Name, provider.Specialty, date, visible,
            slots.Count, booked, Percent(booked, slots.Count), IsWorkingDay: window is not null);
        }

    private static List<DoctorScheduleSlotDto> BuildSlots(
        Provider provider, (DateTimeOffset Start, DateTimeOffset End)? window, List<Appointment> appointments)
        {
        var slots = new List<DoctorScheduleSlotDto>();
        if (window is null) return slots;

        // Cancelled, rejected and no-show appointments do not use up the doctor's time.
        var held = appointments
            .Where(HoldsTime)
            .ToList();

        for (var start = window.Value.Start; start < window.Value.End; start += ProviderAvailability.SlotLength)
            {
            var end = start + ProviderAvailability.SlotLength;
            var holder = held.FirstOrDefault(a => a.When.Start < end && start < a.When.End);

            slots.Add(new DoctorScheduleSlotDto(
                provider.Id, provider.Name, provider.Specialty, start, end,
                holder is null ? SlotStatus.Available : SlotStatus.Booked,
                holder?.Id,
                holder is null ? null : holder.Patient?.User?.FullName ?? $"Patient #{holder.PatientId}",
                holder?.Type,
                holder?.Status));
            }

        return slots;
        }

    private static bool HoldsTime(Appointment a)
        => a.Status.BlocksSlot() || a.Status == AppointmentStatus.Completed;

    private static decimal Percent(int part, int whole)
        => whole > 0 ? Math.Round((decimal)part / whole * 100, 1) : 0;
    }
