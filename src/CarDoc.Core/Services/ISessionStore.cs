using CarDoc.Core.Models;
using CarDoc.Core.Pids;
using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Services;

/// <summary>
/// One stored measurement. Flattened on purpose: a <see cref="PidReading"/> carries a definition
/// with a delegate in it, which must never reach storage.
/// </summary>
/// <param name="SessionId">The session this sample belongs to.</param>
/// <param name="Timestamp">When the value was measured.</param>
/// <param name="Mode">Request mode, normally 0x01.</param>
/// <param name="Pid">Parameter id inside the mode.</param>
/// <param name="Value">The decoded value, or null when that read failed.</param>
public sealed record SessionSample(
	Guid SessionId,
	DateTimeOffset Timestamp,
	byte Mode,
	byte Pid,
	double? Value);

/// <summary>Persists sessions and their samples. The storage technology is an app concern.</summary>
public interface ISessionStore
{
	/// <summary>Opens a session and returns it with its generated id.</summary>
	Task<DiagnosticSession> StartSessionAsync(
		string? vin,
		ObdProtocol protocol,
		string? adapterIdentifier,
		CancellationToken cancellationToken);

	/// <summary>
	/// Appends one reading. Called at polling rate, so implementations should buffer rather than
	/// hit the disk per sample.
	/// </summary>
	Task AppendReadingAsync(Guid sessionId, PidReading reading, DateTimeOffset timestamp, CancellationToken cancellationToken);

	/// <summary>Closes the session, flushing anything still buffered.</summary>
	Task EndSessionAsync(Guid sessionId, CancellationToken cancellationToken);

	/// <summary>Most recent first.</summary>
	Task<IReadOnlyList<DiagnosticSession>> GetSessionsAsync(CancellationToken cancellationToken);

	Task<IReadOnlyList<SessionSample>> GetSamplesAsync(Guid sessionId, CancellationToken cancellationToken);
}
