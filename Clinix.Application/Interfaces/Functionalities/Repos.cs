namespace Clinix.Domain.Interfaces;

using Clinix.Domain.Entities;
using Clinix.Domain.Entities.ApplicationUsers;

public interface IAppointmentRepository
    {
    Task<Appointment?> GetByIdAsync(long id, CancellationToken ct = default);

    /// <summary>Untracked read for display. Always reflects the database, never an earlier copy held by this context.</summary>
    Task<Appointment?> GetForDisplayAsync(long id, CancellationToken ct = default);

    /// <summary>Tracked, slot-blocking appointments starting at or after <paramref name="from"/>, earliest first.</summary>
    Task<List<Appointment>> GetOpenFromAsync(long providerId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);

    Task<int> CountUpcomingForUserAsync(long userId, DateTimeOffset now, CancellationToken ct = default);
    Task<List<Appointment>> GetByPatientAsync(long patientId, CancellationToken ct = default);
    Task<List<Appointment>> GetByProviderAsync(long providerId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);

    /// <summary>
    /// Ids of slot-blocking appointments overlapping [from, to) for a provider, range-locked
    /// for the life of the caller's transaction. Must be called inside one.
    /// </summary>
    Task<List<long>> GetBlockingConflictIdsWithLockAsync(long providerId, DateTimeOffset from, DateTimeOffset to, long? excludeAppointmentId = null, CancellationToken ct = default);
    Task AddAsync(Appointment appointment, CancellationToken ct = default);
    Task UpdateAsync(Appointment appointment, CancellationToken ct = default);
    }

public interface IFollowUpRepository
    {
    Task<FollowUp?> GetByIdAsync(long id, CancellationToken ct = default);
    Task<List<FollowUp>> GetByAppointmentAsync(long appointmentId, CancellationToken ct = default);
    Task<List<FollowUp>> GetPendingDueAsync(DateTimeOffset upTo, CancellationToken ct = default);
    Task AddAsync(FollowUp followUp, CancellationToken ct = default);
    Task UpdateAsync(FollowUp followUp, CancellationToken ct = default);
    }

public interface IProviderRepository
    {
    Task<Provider?> GetByIdAsync(long id, CancellationToken ct = default);

    /// <summary>
    /// Providers matching any keyword, or all of them when there are none.
    /// <paramref name="bookableOnly"/> hides providers whose doctors have all left.
    /// </summary>
    Task<List<Provider>> SearchAsync(string[] keywords, bool bookableOnly = false, CancellationToken ct = default);
    Task<bool> IsBookableAsync(long providerId, CancellationToken ct = default);
    Task AddAsync(Provider provider, CancellationToken ct = default);
    Task UpdateAsync(Provider provider, CancellationToken ct = default);
    }

public interface ITimeOffRepository
    {
    /// <summary>Time off that has not ended before <paramref name="day"/>, soonest first.</summary>
    Task<List<ProviderTimeOff>> GetFromAsync(long providerId, DateOnly day, CancellationToken ct = default);
    Task<ProviderTimeOff?> GetByIdAsync(long id, CancellationToken ct = default);
    void Add(ProviderTimeOff timeOff);
    void Remove(ProviderTimeOff timeOff);
    }

public interface IDoctorScheduleRepository
    {
    Task<List<DoctorSchedule>> GetByDoctorAsync(long doctorId, CancellationToken ct = default);
    Task<DoctorSchedule?> GetByDoctorAndDayAsync(long doctorId, DayOfWeek day, CancellationToken ct = default);
    Task<List<DoctorSchedule>> GetByProviderAsync(long providerId, CancellationToken ct = default);

    /// <summary>Applies new hours to every working day of the provider's doctors. Staged; the caller commits.</summary>
    Task SetHoursAsync(long providerId, TimeSpan start, TimeSpan end, CancellationToken ct = default);
    Task<List<DoctorSchedule>> GetByProviderAndDayAsync(long providerId, DayOfWeek day, CancellationToken ct = default);
    Task AddRangeAsync(List<DoctorSchedule> schedules, CancellationToken ct = default);
    Task UpdateAsync(DoctorSchedule schedule, CancellationToken ct = default);
    }

