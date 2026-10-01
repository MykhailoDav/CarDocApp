using CarDoc.Core.Obd;

namespace CarDoc.Core.Tests.Fakes;

/// <summary>
/// A minimal <see cref="IObdTransport"/> that records what it was handed, character for character,
/// and always answers with the same text.
/// </summary>
/// <remarks>
/// Nothing is trimmed, uppercased or normalised here: that is the whole point. A test can assert
/// that the layer under test terminates a command with a bare CR and never emits LF, because CRLF
/// makes the ELM327 go silent. Per <see cref="IObdTransport.SendAsync"/> the CALLER owns the
/// terminator and a transport writes what it is handed VERBATIM, so every command recorded here is
/// literally what would go out over Bluetooth SPP: "0100\r", never a bare "0100".
/// </remarks>
public sealed class RecordingTransport : IObdTransport
{
	readonly List<string> rawCommands = [];

	public RecordingTransport(string response = "OK")
	{
		Response = response;
	}

	/// <summary>The text handed back for every command, prompt excluded.</summary>
	public string Response { get; set; }

	public string? Description { get; set; } = "Recording";

	public bool IsConnected { get; private set; }

	/// <summary>Commands exactly as passed, in order.</summary>
	public IReadOnlyList<string> RawCommands => rawCommands;

	public string? LastCommand => rawCommands.Count == 0 ? null : rawCommands[^1];

	public event EventHandler<bool>? ConnectionStateChanged;

	public Task ConnectAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		IsConnected = true;
		ConnectionStateChanged?.Invoke(this, true);
		return Task.CompletedTask;
	}

	public Task DisconnectAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		IsConnected = false;
		ConnectionStateChanged?.Invoke(this, false);
		return Task.CompletedTask;
	}

	public Task<string> SendAsync(string command, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		rawCommands.Add(command);
		return Task.FromResult(Response);
	}
}
