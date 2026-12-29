namespace Clinix.Application.Security;

/// <summary>
/// Records who opened a patient's record. Changes need no call here: every save
/// is logged on its own.
/// </summary>
public interface IAccessLog
    {
    /// <summary>
    /// Call before handing the data over. If the entry cannot be written this
    /// throws, so nobody reads a record without leaving a trace. People looking
    /// at their own record are not logged.
    /// </summary>
    Task ViewedAsync(Actor actor, string subject, long subjectId, long patientId, CancellationToken ct = default);
    }
