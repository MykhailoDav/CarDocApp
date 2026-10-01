namespace CarDoc.Core.Obd;

/// <summary>
/// The one thing every OBD caller really needs: hand the adapter a command, get its answer back.
/// </summary>
/// <remarks>
/// It exists as its own interface so that <see cref="IObdConnection.RunExclusiveAsync"/> has
/// something to hand a caller that is ALREADY inside the half-duplex gate. A sequence that has to
/// stay atomic - ATSH, the flow control triple, the request and the closing bare ATCRA - asks for
/// the gate once and then talks through this handle; nothing else can slip an exchange in between.
/// <para>
/// A handle is only valid for the duration of the body it was handed to. Storing it and using it
/// afterwards talks to the adapter WITHOUT the gate, which is exactly the bug this exists to
/// prevent, and fanning out inside the body (Task.Run, Task.WhenAll over several commands) does the
/// same: the region is exclusive per call chain, not per object.
/// </para>
/// </remarks>
public interface IObdExchange
{
	/// <summary>Sends any command (AT or OBD) and parses the answer.</summary>
	Task<ObdResponse> SendRawAsync(string command, CancellationToken cancellationToken);
}
