using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Services;
using Clinix.Domain.Entities;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Domain.Enums;
using Clinix.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Tests.Integration.Scheduling;

/// <summary>
/// The invariant a hospital scheduler cannot get wrong: one provider, one slot,
/// one patient.
///
/// Each concurrent booking runs in its own DI scope, so it gets its own
/// DbContext and its own transaction - the same isolation two real HTTP
/// requests would have. Sharing a context here would make the test pass for the
/// wrong reason.
/// </summary>
[Collection(nameof(ClinixDatabaseCollection))]
public class DoubleBookingTests
    {
    private static int _uniqueSeed;

    private readonly ClinixDatabaseFixture _fixture;

    public DoubleBookingTests(ClinixDatabaseFixture fixture) => _fixture = fixture;

    [SkippableFact]
    public async Task Only_one_of_many_concurrent_bookings_for_the_same_slot_succeeds()
        {
        Skip.IfNot(_fixture.IsAvailable, $"LocalDB unavailable: {_fixture.UnavailableReason}");

        const int concurrentAttempts = 50;
        var providerId = await SeedProviderAsync("Race Test Provider");
        var patientIds = await SeedPatientsAsync(concurrentAttempts);
        var slotStart = new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero);
        var slotEnd = slotStart.AddMinutes(30);

        // A barrier makes every task attempt the insert at genuinely the same
        // moment, instead of trickling in as the loop starts them.
        using var gate = new SemaphoreSlim(0, concurrentAttempts);

        var attempts = Enumerable.Range(0, concurrentAttempts).Select(async i =>
        {
            await gate.WaitAsync();

            using var scope = _fixture.Services.CreateScope();
            var appointments = scope.ServiceProvider.GetRequiredService<IAppointmentAppService>();

            try
                {
                await appointments.ScheduleAsync(new ScheduleAppointmentRequest(
                    PatientId: patientIds[i],
                    ProviderId: providerId,
                    Type: AppointmentType.Consultation,
                    Start: slotStart,
                    End: slotEnd,
                    Notes: null));

                return (Succeeded: true, Error: (Exception?)null);
                }
            catch (Exception ex)
                {
                return (Succeeded: false, Error: ex);
                }
        }).ToList();

        gate.Release(concurrentAttempts);
        var results = await Task.WhenAll(attempts);

        var winners = results.Count(r => r.Succeeded);
        var losers = results.Where(r => !r.Succeeded).ToList();

        winners.Should().Be(1,
            "exactly one patient may hold a given provider slot; " +
            $"losing attempts failed with: {DescribeErrors(losers.Select(l => l.Error!))}");

        // Every loser must fail because the slot was taken - not because
        // something blew up unexpectedly.
        losers.Should().OnlyContain(
            r => IsExpectedConflict(r.Error!),
            $"conflicts must surface as a slot-unavailable failure; saw: {DescribeErrors(losers.Select(l => l.Error!))}");

        await AssertStoredAppointmentCountAsync(providerId, slotStart, expected: 1);
        }

    /// <summary>
    /// The discriminating test for the range lock.
    ///
    /// Every attempt uses a DIFFERENT start time, so the unique filtered index
    /// on (ProviderId, Start) cannot reject any of them - they are all distinct
    /// keys. The only thing standing between these and fifty overlapping
    /// appointments on one doctor is the UPDLOCK/HOLDLOCK range lock plus the
    /// serializable transaction. If that were removed, this test fails while
    /// the identical-slot test would still pass on the index alone.
    /// </summary>
    [SkippableFact]
    public async Task Only_one_of_many_concurrent_overlapping_bookings_succeeds()
        {
        Skip.IfNot(_fixture.IsAvailable, $"LocalDB unavailable: {_fixture.UnavailableReason}");

        const int concurrentAttempts = 30;
        var providerId = await SeedProviderAsync("Overlap Race Provider");
        var patientIds = await SeedPatientsAsync(concurrentAttempts);
        var baseStart = new DateTimeOffset(2027, 6, 7, 9, 0, 0, TimeSpan.Zero);

        using var gate = new SemaphoreSlim(0, concurrentAttempts);

        var attempts = Enumerable.Range(0, concurrentAttempts).Select(async i =>
        {
            await gate.WaitAsync();

            // Staggered by a minute each, but all two hours long, so every pair
            // overlaps while no two share a start time.
            var start = baseStart.AddMinutes(i);

            using var scope = _fixture.Services.CreateScope();
            var appointments = scope.ServiceProvider.GetRequiredService<IAppointmentAppService>();

            try
                {
                await appointments.ScheduleAsync(new ScheduleAppointmentRequest(
                    PatientId: patientIds[i],
                    ProviderId: providerId,
                    Type: AppointmentType.Consultation,
                    Start: start,
                    End: start.AddHours(2),
                    Notes: null));

                return (Succeeded: true, Error: (Exception?)null);
                }
            catch (Exception ex)
                {
                return (Succeeded: false, Error: ex);
                }
        }).ToList();

        gate.Release(concurrentAttempts);
        var results = await Task.WhenAll(attempts);

        var losers = results.Where(r => !r.Succeeded).ToList();

        results.Count(r => r.Succeeded).Should().Be(1,
            "overlapping windows must serialise even though every start time differs; " +
            $"failures were: {DescribeErrors(losers.Select(l => l.Error!))}");

        using var verifyScope = _fixture.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<ClinixDbContext>();

        var stored = await db.Appointments
            .AsNoTracking()
            .CountAsync(a => a.ProviderId == providerId);

        stored.Should().Be(1, "the database must hold exactly one appointment for this provider");
        }

    [SkippableFact]
    public async Task A_freed_slot_can_be_rebooked()
        {
        Skip.IfNot(_fixture.IsAvailable, $"LocalDB unavailable: {_fixture.UnavailableReason}");

        var providerId = await SeedProviderAsync("Rebooking Test Provider");
        var slotStart = new DateTimeOffset(2027, 2, 8, 11, 0, 0, TimeSpan.Zero);
        var slotEnd = slotStart.AddMinutes(30);

        var patientA = await SeedPatientAsync();
        var patientB = await SeedPatientAsync();
        var patientC = await SeedPatientAsync();

        var first = await ScheduleAsync(providerId, patientA, slotStart, slotEnd);

        // The slot is taken.
        var blocked = await Record.ExceptionAsync(() => ScheduleAsync(providerId, patientB, slotStart, slotEnd));
        blocked.Should().BeOfType<SlotUnavailableException>();

        await CancelAsync(first.Id);

        // Cancelling releases it, and the unique filtered index must not block
        // the replacement booking.
        var replacement = await Record.ExceptionAsync(() => ScheduleAsync(providerId, patientC, slotStart, slotEnd));
        replacement.Should().BeNull("a cancelled appointment frees its slot for rebooking");
        }

    [SkippableFact]
    public async Task Adjacent_slots_are_not_treated_as_conflicts()
        {
        Skip.IfNot(_fixture.IsAvailable, $"LocalDB unavailable: {_fixture.UnavailableReason}");

        var providerId = await SeedProviderAsync("Adjacent Slot Provider");
        var start = new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

        var firstPatient = await SeedPatientAsync();
        var secondPatient = await SeedPatientAsync();

        await ScheduleAsync(providerId, firstPatient, start, start.AddMinutes(30));

        // Back-to-back bookings are normal clinic behaviour, not a collision.
        var adjacent = await Record.ExceptionAsync(
            () => ScheduleAsync(providerId, secondPatient, start.AddMinutes(30), start.AddHours(1)));

        adjacent.Should().BeNull("half-open intervals mean 09:30 starts after a 09:00-09:30 slot ends");
        }

    [SkippableFact]
    public async Task A_partial_overlap_is_rejected()
        {
        Skip.IfNot(_fixture.IsAvailable, $"LocalDB unavailable: {_fixture.UnavailableReason}");

        var providerId = await SeedProviderAsync("Overlap Test Provider");
        var start = new DateTimeOffset(2027, 4, 5, 14, 0, 0, TimeSpan.Zero);

        var holder = await SeedPatientAsync();
        var challenger = await SeedPatientAsync();

        await ScheduleAsync(providerId, holder, start, start.AddHours(1));

        // Different start time, so the unique index does not catch this - the
        // range lock and overlap predicate have to.
        var overlapping = await Record.ExceptionAsync(
            () => ScheduleAsync(providerId, challenger, start.AddMinutes(30), start.AddMinutes(90)));

        overlapping.Should().BeOfType<SlotUnavailableException>();
        }

    // Must be async/await, not a bare `return service.ScheduleAsync(...)`:
    // `using var scope` would dispose the DbContext the moment the Task is
    // returned, long before the work on it finishes.
    private async Task<AppointmentDto> ScheduleAsync(
        long providerId, long patientId, DateTimeOffset start, DateTimeOffset end)
        {
        using var scope = _fixture.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IAppointmentAppService>();

        return await service.ScheduleAsync(new ScheduleAppointmentRequest(
            PatientId: patientId,
            ProviderId: providerId,
            Type: AppointmentType.Consultation,
            Start: start,
            End: end,
            Notes: null));
        }

    private async Task CancelAsync(long appointmentId)
        {
        using var scope = _fixture.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IAppointmentAppService>();

        await service.CancelAsync(new CancelAppointmentRequest(appointmentId, "freeing the slot"));
        }

    /// <summary>
    /// Creates real User + Patient rows. Appointments carry a foreign key to
    /// Patients, so invented ids would fail on the constraint rather than on
    /// the behaviour under test.
    /// </summary>
    private async Task<List<long>> SeedPatientsAsync(int count)
        {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();

        var patients = new List<Patient>(count);

        for (var i = 0; i < count; i++)
            {
            var unique = Interlocked.Increment(ref _uniqueSeed);

            var user = new User
                {
                FullName = $"Test Patient {unique}",
                Email = $"patient{unique}@example.com",
                // Unique and inside a reserved test range.
                Phone = $"99{unique:D8}",
                PasswordHash = "not-a-real-hash",
                Role = "Patient"
                };

            patients.Add(new Patient { User = user, Gender = "Other" });
            }

        db.Patients.AddRange(patients);
        await db.SaveChangesAsync();

        return patients.Select(p => p.PatientId).ToList();
        }

    private async Task<long> SeedPatientAsync() => (await SeedPatientsAsync(1))[0];

    private async Task<long> SeedProviderAsync(string name)
        {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();

        var provider = new Provider(
            name, "General Medicine", "test",
            DateTime.Today.AddHours(8), DateTime.Today.AddHours(18));

        db.Providers.Add(provider);
        await db.SaveChangesAsync();

        return provider.Id;
        }

    private async Task AssertStoredAppointmentCountAsync(long providerId, DateTimeOffset slotStart, int expected)
        {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();

        var stored = await db.Appointments
            .AsNoTracking()
            .CountAsync(a => a.ProviderId == providerId && a.When.Start == slotStart);

        stored.Should().Be(expected, "the database is the source of truth, not the return values");
        }

    private static bool IsExpectedConflict(Exception ex)
        => ex is SlotUnavailableException
           || ex is DbUpdateException                      // unique index caught it
           || ex.InnerException is DbUpdateException;

    private static string DescribeErrors(IEnumerable<Exception> errors)
        {
        var grouped = errors
            .GroupBy(e => e.GetType().Name)
            .Select(g => $"{g.Key} x{g.Count()} (e.g. \"{Trim(g.First().Message)}\")");

        return string.Join("; ", grouped);
        }

    private static string Trim(string message)
        => message.Length <= 160 ? message : message[..160] + "...";
    }
