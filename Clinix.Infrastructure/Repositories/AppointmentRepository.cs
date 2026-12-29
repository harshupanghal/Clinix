using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Storage;
using Clinix.Domain.Entities;
using Clinix.Domain.Enums;
using Clinix.Domain.Interfaces;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Repositories;

public sealed class AppointmentRepository : IAppointmentRepository
    {
    private readonly ClinixDbContext _db;
    public AppointmentRepository(ClinixDbContext db) => _db = db;

    public Task<Appointment?> GetByIdAsync(long id, CancellationToken ct = default) =>
        _db.Appointments
            .Include(a => a.Patient)
                .ThenInclude(p => p!.User)
            .Include(a => a.Provider)
            .Include(a => a.FollowUps)
            .FirstOrDefaultAsync(a => a.Id == id, ct);

    public Task<Appointment?> GetForDisplayAsync(long id, CancellationToken ct = default) =>
        ForDisplay().FirstOrDefaultAsync(a => a.Id == id, ct);

    public Task<List<Appointment>> GetByPatientAsync(long patientId, CancellationToken ct = default) =>
        ForDisplay()
            .Where(a => a.PatientId == patientId)
            .OrderBy(a => a.When.Start)
            .ToListAsync(ct);

    public Task<List<Appointment>> GetByProviderAsync(long providerId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
        ForDisplay()
            .Where(a => a.ProviderId == providerId && a.When.Start < to && a.When.End > from)
            .OrderBy(a => a.When.Start)
            .ToListAsync(ct);

    public Task<List<Appointment>> GetOpenFromAsync(long providerId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
        _db.Appointments
            .Where(a => a.ProviderId == providerId && a.When.Start >= from && a.When.Start < to)
            .Where(a => AppointmentStatusExtensions.SlotBlocking.Contains(a.Status))
            .OrderBy(a => a.When.Start)
            .ToListAsync(ct);

    public Task<int> CountUpcomingForUserAsync(long userId, DateTimeOffset now, CancellationToken ct = default) =>
        _db.Appointments
            .Where(a => a.When.End > now && AppointmentStatusExtensions.SlotBlocking.Contains(a.Status))
            .CountAsync(a => a.Patient!.UserId == userId
                || _db.Doctors.Any(d => d.UserId == userId && d.ProviderId == a.ProviderId), ct);

    // Untracked: a tracked read would hand back whatever copy this context
    // already holds, and a Blazor circuit keeps its context for hours.
    private IQueryable<Appointment> ForDisplay() =>
        _db.Appointments
            .AsNoTracking()
            .Include(a => a.Patient)
                .ThenInclude(p => p!.User)
            .Include(a => a.Provider);

    /// <summary>
    /// Returns the ids of slot-blocking appointments overlapping [from, to) for a
    /// provider, holding a range lock on them until the surrounding transaction
    /// ends.
    ///
    /// This is the read half of the check-then-insert that booking depends on.
    /// Two things independently stop a concurrent booking slipping in between
    /// the check and the insert, and both are verified by
    /// DoubleBookingTests.Only_one_of_many_concurrent_overlapping_bookings_succeeds:
    ///
    ///   1. The caller opens the transaction as Serializable, so SQL Server takes
    ///      key-range locks over the range this query scans.
    ///   2. UPDLOCK + HOLDLOCK requests those same key-range locks at statement
    ///      level, which keeps the guarantee even if a future caller opens the
    ///      transaction at a weaker isolation level.
    ///
    /// Removing both lets 19 of 30 concurrent overlapping bookings through.
    ///
    /// Issued over raw ADO.NET on EF's own connection and transaction: a lock
    /// hint has no LINQ equivalent, and going straight to the command keeps EF's
    /// result buffering out of the way.
    ///
    /// Callers MUST be inside a transaction or the lock is released at once and
    /// the guarantee is gone.
    /// </summary>
    public async Task<List<long>> GetBlockingConflictIdsWithLockAsync(
        long providerId,
        DateTimeOffset from,
        DateTimeOffset to,
        long? excludeAppointmentId = null,
        CancellationToken ct = default)
        {
        var currentTransaction = _db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "GetBlockingConflictIdsWithLockAsync must run inside a transaction, " +
                "otherwise the range lock is released before the insert and the " +
                "double-booking race reopens.");

        // Safe to inline: derived from a compile-time enum list, never user input.
        var blockingStatuses = string.Join(
            ",", AppointmentStatusExtensions.SlotBlocking.Select(s => (int)s));

        var connection = _db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(ct);

        await using var command = connection.CreateCommand();
        command.Transaction = currentTransaction.GetDbTransaction();
        command.CommandText = $@"
            SELECT [Id]
            FROM [Appointments] WITH (UPDLOCK, HOLDLOCK)
            WHERE [ProviderId] = @providerId
              AND [Status] IN ({blockingStatuses})
              AND [Start] < @rangeEnd
              AND [End]   > @rangeStart;";

        AddParameter(command, "@providerId", providerId);
        AddParameter(command, "@rangeEnd", to);
        AddParameter(command, "@rangeStart", from);

        var ids = new List<long>();

        await using (var reader = await command.ExecuteReaderAsync(ct))
            {
            while (await reader.ReadAsync(ct))
                {
                ids.Add(reader.GetInt64(0));
                }
            }

        return excludeAppointmentId is null
            ? ids
            : ids.Where(id => id != excludeAppointmentId.Value).ToList();
        }

    private static void AddParameter(DbCommand command, string name, object value)
        {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
        }

    // Repositories stage work only. IUnitOfWork owns the commit, so a business
    // row and the outbox row it generates share a single transaction.
    public async Task AddAsync(Appointment appointment, CancellationToken ct = default)
        => await _db.Appointments.AddAsync(appointment, ct);

    public Task UpdateAsync(Appointment appointment, CancellationToken ct = default)
        {
        // Already tracked in the common path; calling Update() there would mark
        // every property modified and clobber concurrent edits.
        if (_db.Entry(appointment).State == EntityState.Detached)
            _db.Appointments.Update(appointment);

        return Task.CompletedTask;
        }
    }
