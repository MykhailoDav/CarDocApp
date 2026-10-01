using System.IO.Ports;
using System.Text;
using CarDoc.Core.Obd;

namespace CarDoc.PidScanner;

/// <summary>
/// The desktop byte pipe to the adapter: the SAME RFCOMM link the phone uses, reached through the
/// operating system's serial layer instead of through the Android Bluetooth stack.
/// </summary>
/// <remarks>
/// The app's real transport, ClassicBluetoothTransport, is Android only, so a console utility cannot
/// use it. It does not have to. A paired Bluetooth SPP device is published by the OS as an ordinary
/// serial device - /dev/tty.OBDII-SPPslave on macOS, /dev/rfcomm0 on Linux, a COM port on Windows -
/// and bytes written there travel over exactly the same RFCOMM channel to the same ELM327.
/// <para>
/// This class lives in the TOOLS project and nowhere else: CarDoc.Core must stay free of platform
/// I/O (that is what <see cref="IObdTransport"/> exists for), and the Android app has no tty to open.
/// </para>
/// <para>
/// The contract is the one every other transport obeys, and none of it is negotiable:
/// the command is written VERBATIM, because the caller already terminated it with a single bare CR
/// (see <see cref="Elm327Connection.CommandTerminator"/>) - appending another one makes an ELM327
/// repeat the previous command, and a CRLF makes it go silent altogether;
/// the answer is read until the '&gt;' prompt, never by timeout and never line by line, because one
/// logical answer can be several lines when several modules reply or a transfer is multi-frame;
/// the adapter is HALF-DUPLEX, so a <see cref="SemaphoreSlim"/> keeps exactly one exchange in flight.
/// </para>
/// </remarks>
public sealed class SerialObdTransport : IObdTransport, IDisposable
{
	/// <summary>The ELM327 ends every answer with this. It is the ONLY end-of-answer marker there is.</summary>
	const char promptCharacter = '>';

	const int readBufferSize = 512;

	/// <summary>A write that cannot drain in five seconds means the link is gone, not slow.</summary>
	const int writeTimeoutMilliseconds = 5000;

	/// <summary>
	/// One exchange at a time, ever. Two overlapping requests corrupt the ELM327 receive buffer and
	/// the answers come back interleaved, or not at all.
	/// </summary>
	readonly SemaphoreSlim gate = new(1, 1);
	readonly string portName;
	readonly int baudRate;

	SerialPort? port;

	/// <summary>
	/// Set after a failed exchange. The bytes still in the receive buffer belong to the request that
	/// died, and reading them as the answer to the NEXT command would shift every answer by one for
	/// the rest of the scan - which looks exactly like a car full of undiscovered parameters.
	/// </summary>
	bool resynchronize;

	bool disposed;

	/// <param name="portName">The serial device, e.g. "/dev/tty.OBDII-SPPslave" or "COM5".</param>
	/// <param name="baudRate">Line speed; an ELM327 over SPP uses 38400.</param>
	public SerialObdTransport(string portName, int baudRate)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(portName);
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(baudRate);

		this.portName = portName;
		this.baudRate = baudRate;
	}

	/// <inheritdoc />
	public event EventHandler<bool>? ConnectionStateChanged;

	/// <inheritdoc />
	public bool IsConnected => port is { IsOpen: true };

	/// <inheritdoc />
	public string? Description => $"{portName} @ {baudRate} baud (Bluetooth SPP / RFCOMM via the OS serial layer)";

	/// <summary>
	/// How long one exchange may take before it is declared lost.
	/// </summary>
	/// <remarks>
	/// Generous on purpose: a normal answer takes about 56 ms, but ATZ reboots the adapter and ATSP0
	/// can spend several seconds printing "SEARCHING..." before the car replies. The port's own
	/// ReadTimeout is left infinite so that THIS deadline is the only one that decides.
	/// </remarks>
	public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(10);

	/// <inheritdoc />
	public async Task ConnectAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		var opened = false;
		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (port is { IsOpen: true })
			{
				return;
			}

			var candidate = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
			{
				// Infinite, because ResponseTimeout above is the deadline that matters; a port level
				// timeout firing underneath it would surface as an unexplained TimeoutException in
				// the middle of a perfectly healthy multi-frame answer.
				ReadTimeout = SerialPort.InfiniteTimeout,
				WriteTimeout = writeTimeoutMilliseconds,
				Handshake = Handshake.None,

				// Plenty of ELM327 boards keep their UART asleep until DTR/RTS are asserted. Over an
				// RFCOMM tty these lines are virtual and asserting them costs nothing.
				DtrEnable = true,
				RtsEnable = true,
			};

			try
			{
				// Open() blocks: on a Bluetooth SPP device the RFCOMM channel is established inside
				// this call and that takes a second or two, so it does not run on the caller's thread.
				await Task.Run(candidate.Open, cancellationToken).ConfigureAwait(false);

				// Anything already in the buffers was produced by a previous session (an answer whose
				// reader gave up, the tail of an ATZ banner). Starting a scan on top of it means every
				// answer belongs to the request before it.
				candidate.DiscardInBuffer();
				candidate.DiscardOutBuffer();
			}
			catch
			{
				candidate.Dispose();
				throw;
			}

			port = candidate;
			resynchronize = false;
			opened = true;
		}
		finally
		{
			gate.Release();
		}

		// Raised outside the gate: a handler that sends a command would otherwise dead-lock on it.
		if (opened)
		{
			ConnectionStateChanged?.Invoke(this, true);
		}
	}

	/// <inheritdoc />
	public async Task DisconnectAsync(CancellationToken cancellationToken)
	{
		if (disposed)
		{
			return;
		}

		var closed = false;
		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (port is { } current)
			{
				port = null;
				closed = current.IsOpen;
				Close(current);
			}
		}
		finally
		{
			gate.Release();
		}

		if (closed)
		{
			ConnectionStateChanged?.Invoke(this, false);
		}
	}

	/// <inheritdoc />
	public async Task<string> SendAsync(string command, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(command);
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var current = port ?? throw new InvalidOperationException(
				$"{portName} is not open; call ConnectAsync first.");
			if (!current.IsOpen)
			{
				throw new InvalidOperationException($"{portName} was closed underneath the session.");
			}

			if (resynchronize)
			{
				current.DiscardInBuffer();
				resynchronize = false;
			}

			// VERBATIM. The caller owns the terminator: the string already ends with exactly one bare
			// CR and this method adds nothing, strips nothing and trims nothing.
			var stream = current.BaseStream;
			await stream.WriteAsync(Encoding.ASCII.GetBytes(command), cancellationToken).ConfigureAwait(false);
			await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

			return await ReadUntilPromptAsync(stream, command, cancellationToken).ConfigureAwait(false);
		}
		catch
		{
			// Whatever went wrong, the receive buffer is now out of step with the conversation.
			resynchronize = true;
			throw;
		}
		finally
		{
			// try/finally and not a using-scope: an exception from the port must still hand the gate
			// back, or the very next request dead-locks on a link that is merely flaky.
			gate.Release();
		}
	}

	public void Dispose()
	{
		Dispose(disposing: true);
		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// Reads until the '&gt;' prompt and returns everything before it.
	/// </summary>
	/// <remarks>
	/// Never by timeout and never line by line: one logical answer can be several lines - a
	/// multi-frame transfer, or two modules replying to the same request - and the prompt is the only
	/// thing that says the adapter has finished talking. Bytes that arrive in the same chunk AFTER
	/// the prompt are dropped, which is safe because an ELM327 says nothing more until it is asked.
	/// </remarks>
	async Task<string> ReadUntilPromptAsync(Stream stream, string command, CancellationToken cancellationToken)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(ResponseTimeout);

		var buffer = new byte[readBufferSize];
		var answer = new StringBuilder();
		while (true)
		{
			int read;
			try
			{
				read = await stream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				// Our deadline fired, not the caller's cancellation: report it as what it is, and
				// include what did arrive - a half read answer is the best clue there is.
				throw new TimeoutException(
					$"The adapter did not finish answering '{Describe(command)}' within "
					+ $"{ResponseTimeout.TotalSeconds:0.#} s. Read so far: \"{Describe(answer.ToString())}\".");
			}

			if (read == 0)
			{
				// End of stream on a serial device means the tty went away: the adapter was unpaired,
				// powered down or pulled out of the OBD socket.
				throw new IOException(
					$"{portName} closed while waiting for the '{promptCharacter}' prompt. "
					+ "The adapter lost power or the Bluetooth link dropped.");
			}

			var chunk = Encoding.ASCII.GetString(buffer, 0, read);
			var prompt = chunk.IndexOf(promptCharacter);
			if (prompt >= 0)
			{
				answer.Append(chunk, 0, prompt);
				return answer.ToString();
			}

			answer.Append(chunk);
		}
	}

	/// <summary>Collapses CR/LF so a command or a partial answer fits in one line of a message.</summary>
	static string Describe(string text) =>
		text.Replace('\r', ' ').Replace('\n', ' ').Trim();

	static void Close(SerialPort current)
	{
		try
		{
			current.Dispose();
		}
		catch (Exception)
		{
			// A device that has already vanished - the classic case being an adapter unplugged mid
			// scan - throws on close. There is nothing left to clean up and nothing worth reporting.
		}
	}

	void Dispose(bool disposing)
	{
		if (disposed)
		{
			return;
		}

		disposed = true;
		if (!disposing)
		{
			return;
		}

		if (port is { } current)
		{
			port = null;
			Close(current);
		}

		gate.Dispose();
	}
}
