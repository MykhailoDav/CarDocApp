using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Android.Bluetooth;
using Android.Content;
using CarDoc.Core.Obd;
using AndroidApplication = Android.App.Application;
using UUID = Java.Util.UUID;

namespace CarDoc.Services;

/// <summary>
/// The one real transport: Bluetooth Classic RFCOMM/SPP to an ELM327 adapter.
/// </summary>
/// <remarks>
/// The namespace is CarDoc.Services and NOT CarDoc.Platforms.Android on purpose. A namespace whose
/// last segment is "Android" shadows the binding's own <c>Android.*</c> root for every qualified
/// name written inside it, which turns ordinary lines like <c>Android.Content.Context</c> into
/// CS0234. The file still lives under Platforms/Android, so it is only compiled for the android TFM
/// - the only TFM this project has.
/// Three hardware facts shape this class and must not be "improved":
/// the adapter is HALF-DUPLEX, so every write+read exchange is serialised through one semaphore and
/// there is no code path around it;
/// an answer ends at the '>' prompt - never after a fixed number of bytes, never at a newline (one
/// logical answer can be several lines) and never by timeout, which is only the give-up limit;
/// a command arrives ALREADY terminated by a bare CR (see <see cref="IObdTransport.SendAsync"/>) and
/// is written VERBATIM - appending a second CR makes an ELM327 repeat the previous command, which
/// silently doubles every request.
/// Incoming bytes are pumped by a dedicated read loop into a channel instead of being read straight
/// from the socket inside the exchange. That is what makes a hard timeout possible at all: the
/// Android stream wrappers are synchronous underneath, so a blocking read cannot be cancelled, and
/// a "cancelled" read would otherwise stay parked on the socket and steal the NEXT answer.
/// </remarks>
public sealed class ClassicBluetoothTransport : IObdTransport, IDisposable, IAsyncDisposable
{
	/// <summary>
	/// The Serial Port Profile service record. Every ELM327, genuine or clone, exposes RFCOMM here.
	/// </summary>
	public const string SerialPortServiceUuid = "00001101-0000-1000-8000-00805F9B34FB";

	/// <summary>The ELM327 prompt. Its arrival - and nothing else - ends an answer.</summary>
	const byte promptByte = (byte)'>';

	/// <summary>Some clone firmwares pad frames with NUL, which is never part of the ASCII answer.</summary>
	const byte paddingByte = 0x00;

	/// <summary>One CAN answer is tens of bytes; 256 covers a multi-frame VIN in a single read.</summary>
	const int readBufferSize = 256;

	/// <summary>Typical answer length, used only to size the StringBuilder.</summary>
	const int responseHint = 96;

	/// <summary>
	/// How long the stack is given to settle between a failed secure attempt and the insecure one.
	/// </summary>
	/// <remarks>
	/// Closing an RFCOMM socket and immediately opening another one to the same device is a known
	/// flake on several OEM stacks; a short pause turns a random failure into a reliable connect.
	/// </remarks>
	static readonly TimeSpan insecureRetryDelay = TimeSpan.FromMilliseconds(300);

	/// <summary>logcat tag of the adapter trace: <c>adb logcat -s CarDoc</c>.</summary>
	const string traceTag = "CarDoc";

	/// <summary>How long a disconnect waits for the read loop to notice the closed socket.</summary>
	static readonly TimeSpan readerShutdownTimeout = TimeSpan.FromSeconds(2);

	/// <summary>
	/// How long the next exchange waits for the prompt of an exchange that never finished.
	/// </summary>
	/// <remarks>
	/// Bounded, and deliberately much shorter than <see cref="DefaultTimeout"/>: the answer we are
	/// waiting for was already late, and the adapter has at most the rest of one round trip left to
	/// send. Two seconds covers a multi-frame answer arriving on a slow SPP link with room to spare,
	/// while keeping the cost of ONE stale read to one noticeable pause instead of a stuck session.
	/// </remarks>
	static readonly TimeSpan resynchronisationTimeout = TimeSpan.FromSeconds(2);

	/// <summary>
	/// One exchange in flight, ever.
	/// </summary>
	/// <remarks>
	/// The adapter is half-duplex: two overlapping exchanges corrupt its receive buffer and the
	/// answers come back interleaved or not at all. Connect and disconnect take the same gate, so a
	/// teardown can never pull the socket out from under a request that is still reading.
	/// </remarks>
	readonly SemaphoreSlim gate = new(1, 1);

	/// <summary>Guards the connected flag, which the read loop flips from its own thread.</summary>
	readonly object stateGate = new();

	BluetoothSocket? socket;
	Stream? input;
	Stream? output;
	Channel<byte>? inbox;
	Task? readerTask;
	volatile bool connected;

	/// <summary>
	/// True while the next OBD request may still have to sit through "SEARCHING...".
	/// </summary>
	/// <remarks>
	/// Only touched inside the gate. ATZ and ATSPn drop the selected protocol, so the first real
	/// request after either of them can take many seconds while the adapter tries the protocols in
	/// turn; every later request is back to the ~56 ms round trip the bench measured.
	/// </remarks>
	bool protocolSearchPending = true;

	/// <summary>
	/// True while the adapter may still be sending the answer to a PREVIOUS command.
	/// </summary>
	/// <remarks>
	/// Only touched inside the gate. This is the flag that fixes the nastiest half-duplex failure
	/// mode there is. An exchange is synchronised again only when its '>' prompt has been consumed;
	/// a timeout, a cancellation or a write that failed all leave the adapter STILL TRANSMITTING -
	/// its remaining bytes and its prompt have not reached the channel yet, so a drain at that
	/// moment sweeps up nothing at all. The next request then writes, reads, and gets the PREVIOUS
	/// command's answer, and every value from then on is exactly one request stale: coolant showing
	/// the rpm frame, a dashboard that looks alive and lies. The cure is to treat the link as
	/// desynchronised until the pending prompt has actually been seen.
	/// </remarks>
	bool linkDesynchronised;

	bool disposed;

	/// <summary>Creates a transport with no adapter chosen yet; DI friendly.</summary>
	public ClassicBluetoothTransport()
	{
	}

	/// <summary>Creates a transport bound to a specific paired adapter.</summary>
	public ClassicBluetoothTransport(BluetoothDeviceInfo device)
	{
		ArgumentNullException.ThrowIfNull(device);

		SelectedDevice = device;
	}

	/// <inheritdoc />
	public event EventHandler<bool>? ConnectionStateChanged;

	/// <inheritdoc />
	public bool IsConnected => connected;

	/// <inheritdoc />
	public string? Description { get; private set; }

	/// <summary>The adapter this transport connects to, or null to auto-pick the paired one.</summary>
	public BluetoothDeviceInfo? SelectedDevice { get; private set; }

	/// <summary>Why the last <see cref="GetPairedDevicesAsync"/> returned what it returned.</summary>
	/// <remarks>
	/// An empty list means four different things to a user, and only one of them is fixed by pairing
	/// the adapter. This carries the reason so the picker can say the right sentence.
	/// </remarks>
	public BluetoothDeviceListStatus LastPairedDeviceStatus { get; private set; } =
		BluetoothDeviceListStatus.NotRead;

	/// <summary>Give-up limit for an ordinary exchange. Not a framing rule - '>' ends the answer.</summary>
	public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromSeconds(5);

	/// <summary>ATZ reboots the adapter, so its banner takes far longer than a PID read.</summary>
	public TimeSpan ResetTimeout { get; set; } = TimeSpan.FromSeconds(10);

	/// <summary>The first request after ATZ/ATSP0 can sit in "SEARCHING..." for seconds.</summary>
	public TimeSpan ProtocolSearchTimeout { get; set; } = TimeSpan.FromSeconds(20);

	/// <summary>
	/// The paired Bluetooth Classic devices, OBD candidates first.
	/// </summary>
	/// <remarks>
	/// Not an async method with no await (CS1998 is an error here): reading the bond list is a
	/// binder round trip to the system Bluetooth service, so it goes to the pool with Task.Run and
	/// the UI thread never waits on it.
	/// Requires BLUETOOTH_CONNECT on API 31+; without it the platform throws a SecurityException,
	/// which is deliberately not swallowed - a silently empty list would look like "no adapter
	/// paired" and send the user to the wrong settings screen.
	/// </remarks>
	public Task<IReadOnlyList<BluetoothDeviceInfo>> GetPairedDevicesAsync() =>
		Task.Run<IReadOnlyList<BluetoothDeviceInfo>>(ReadPairedDevices);

	/// <summary>Chooses the adapter a later <see cref="ConnectAsync(CancellationToken)"/> will open.</summary>
	public void SelectDevice(BluetoothDeviceInfo device)
	{
		ArgumentNullException.ThrowIfNull(device);
		ObjectDisposedException.ThrowIf(disposed, this);

		if (connected)
		{
			// Swapping the target under a live socket would leave the old one open for ever.
			throw new InvalidOperationException(
				"Disconnect before selecting a different Bluetooth adapter.");
		}

		SelectedDevice = device;
		Description = BuildDescription(device);
	}

	/// <summary>Selects <paramref name="device"/> and opens the socket.</summary>
	public Task ConnectAsync(BluetoothDeviceInfo device, CancellationToken cancellationToken)
	{
		SelectDevice(device);
		return ConnectAsync(cancellationToken);
	}

	/// <inheritdoc />
	public async Task ConnectAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);

		var target = await ResolveTargetAsync().ConfigureAwait(false);

		// State changes are collected here and announced AFTER the gate is released. Raising
		// ConnectionStateChanged while holding a non-reentrant semaphore would deadlock any handler
		// that calls straight back in - which is exactly what the session's reconnect path does.
		var transitions = new List<bool>();

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (connected)
			{
				return;
			}

			// A previous session may have left a dead socket behind; opening a second one to the
			// same device while the first is still bound fails with "service discovery failed".
			Record(transitions, CloseLink());

			var adapter = ResolveAdapter()
				?? throw new InvalidOperationException("This phone has no Bluetooth adapter.");
			if (!adapter.IsEnabled)
			{
				throw new InvalidOperationException("Bluetooth is switched off.");
			}

			var device = adapter.GetRemoteDevice(target.Address)
				?? throw new InvalidOperationException(
					$"The Bluetooth stack does not know a device at {target.Address}.");

			var opened = await OpenSocketAsync(adapter, device, cancellationToken).ConfigureAwait(false);
			try
			{
				socket = opened;
				input = opened.InputStream
					?? throw new IOException("The RFCOMM socket has no input stream.");
				output = opened.OutputStream
					?? throw new IOException("The RFCOMM socket has no output stream.");

				// SingleWriter: only the read loop writes. SingleReader: only a gated exchange reads.
				inbox = Channel.CreateUnbounded<byte>(
					new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

				var pump = input;
				var writer = inbox.Writer;

				// Assigned, not discarded: CS4014 is an error here, and the field is what lets a
				// disconnect wait for the loop to end. The loop never throws - it reports instead.
				// CancellationToken.None on purpose (CA2016 is an error here): the connect token
				// bounds the HANDSHAKE, while the read loop must outlive it and keep draining the
				// socket for the whole session. It ends when CloseLink disposes the stream.
				readerTask = Task.Run(() => ReadLoop(pump, writer), CancellationToken.None);

				// A freshly opened adapter has no protocol selected yet.
				protocolSearchPending = true;

				// A brand new channel: nothing of a previous answer can still be on its way.
				linkDesynchronised = false;
				SelectedDevice = target;
				Description = BuildDescription(target);
				Record(transitions, ApplyConnectedState(true));
			}
			catch
			{
				// Half-open is worse than closed: the next attempt would inherit a bound socket.
				Record(transitions, CloseLink());
				throw;
			}
		}
		finally
		{
			gate.Release();

			// Off the gate, and in the order the transitions happened: a handler that calls straight
			// back into SendAsync, DisconnectAsync or ConnectAsync - which is exactly what the
			// session layer's reconnect does - would otherwise wait for a semaphore this very call
			// chain is holding, and the whole session would stop for good.
			Announce(transitions);
		}
	}

	/// <inheritdoc />
	public async Task DisconnectAsync(CancellationToken cancellationToken)
	{
		if (disposed)
		{
			// Disconnecting an already disposed transport is a no-op, not an error: teardown paths
			// call it from several places and none of them should have to check first.
			return;
		}

		List<bool> transitions = [];

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			Record(transitions, CloseLink());
			await WaitForReaderAsync().ConfigureAwait(false);
		}
		finally
		{
			gate.Release();

			// Announced only once the gate is back: a handler that disconnects or reconnects from
			// inside the callback must not queue behind the very call that is notifying it.
			Announce(transitions);
		}
	}

	/// <inheritdoc />
	public async Task<string> SendAsync(string command, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrEmpty(command);
		ObjectDisposedException.ThrowIf(disposed, this);

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (!connected || output is not { } stream || inbox is not { } channel)
			{
				throw new InvalidOperationException(
					"The Bluetooth transport is not connected to an adapter.");
			}

			// Whatever is still in the buffer belongs to a PREVIOUS command - the late answer to one
			// that timed out. Leaving it there would hand it to this request and desynchronise every
			// following exchange by exactly one message, which is the classic ELM327 bug: the car
			// looks alive but every value is one request stale.
			await DrainStaleBytesAsync(channel.Reader, command, cancellationToken).ConfigureAwait(false);

			var searchWindow = protocolSearchPending && !IsAtCommand(command);
			var timeout = ResolveTimeout(command, searchWindow);

			// Pessimistic from here to the prompt: the moment the command is on the wire the adapter
			// owes us an answer that ends in '>', and anything that stops us consuming it - a
			// timeout, a cancellation, a failed write - leaves the link out of step. Only the read
			// below, having actually seen the prompt, is allowed to clear this again.
			linkDesynchronised = true;

			// VERBATIM. The caller owns the terminator (Elm327Connection.CommandTerminator): the CR
			// is already on the string and this transport adds, strips and trims nothing.
			var payload = Encoding.ASCII.GetBytes(command);
			await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
			await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

			var answer = await ReadUntilPromptAsync(channel.Reader, timeout, cancellationToken)
				.ConfigureAwait(false);

			// Release builds strip Debug.WriteLine; this is the only adapter trace a field test leaves.
			Android.Util.Log.Info(traceTag, $"{command.Trim()} -> {answer.Trim().ReplaceLineEndings(" | ")}");

			// The prompt arrived and was consumed: everything the adapter had to say is now ours and
			// the channel is empty again. This is the ONLY place the link counts as in step.
			linkDesynchronised = false;

			if (searchWindow)
			{
				// The protocol is settled: back to the normal timeout.
				protocolSearchPending = false;
			}

			if (ResetsProtocol(command))
			{
				protocolSearchPending = true;
			}

			return answer;
		}
		catch (Exception ex)
		{
			Android.Util.Log.Warn(traceTag, $"{command.Trim()} !! {ex.GetType().Name}: {ex.Message}");
			throw;
		}
		finally
		{
			// try/finally and not a using-scope: an exception from the socket must still hand the
			// gate back or the session dead-locks on the very next request.
			gate.Release();
		}
	}

	public void Dispose()
	{
		Dispose(disposing: true);
		GC.SuppressFinalize(this);
	}

	/// <summary>Closes the link and releases everything. Preferred over <see cref="Dispose()"/>.</summary>
	public async ValueTask DisposeAsync()
	{
		if (disposed)
		{
			return;
		}

		try
		{
			// CancellationToken.None on purpose: a teardown that gives up half way leaves the
			// adapter with a live RFCOMM socket that the next session cannot reopen.
			await DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			// A link that is already gone is not a reason for disposal to throw.
			Debug.WriteLine($"ClassicBluetoothTransport: disconnect during disposal failed: {ex.Message}");
		}
		finally
		{
			Dispose();
		}
	}

	/// <summary>
	/// Opens the RFCOMM socket, with the insecure fallback.
	/// </summary>
	/// <remarks>
	/// CancelDiscovery FIRST, before every attempt. An inquiry in flight starves the RFCOMM connect
	/// on most stacks, and that is the single most common cause of a connect that simply hangs -
	/// including a discovery some other app started.
	/// The secure record is tried first because it is the one that goes through the bond. Several
	/// clone adapters and a few OEM ROMs answer only on the INSECURE record (no encryption, no PIN
	/// re-check), so a failure there is retried insecurely before giving up; that fallback is what
	/// makes the difference between "works" and "pairs but never connects" on those devices.
	/// </remarks>
	/// <summary>
	/// Stops any inquiry in flight, tolerating a refusal.
	/// </summary>
	/// <remarks>
	/// cancelDiscovery() is guarded by BLUETOOTH_SCAN on API 31+ even though it only STOPS a scan.
	/// The manifest declares SCAN and the permission service asks for it, but a user can revoke a
	/// single permission from the Nearby devices group at any time, and losing a best-effort
	/// optimisation must not cost the connection: a discovery in flight makes RFCOMM slower and
	/// flakier, it does not make it impossible.
	/// </remarks>
	static void TryCancelDiscovery(BluetoothAdapter adapter)
	{
		try
		{
			adapter.CancelDiscovery();
		}
		catch (Java.Lang.SecurityException ex)
		{
			Debug.WriteLine(
				$"ClassicBluetoothTransport: cancelDiscovery refused ({ex.Message}); connecting anyway.");
		}
	}

	async Task<BluetoothSocket> OpenSocketAsync(
		BluetoothAdapter adapter,
		BluetoothDevice device,
		CancellationToken cancellationToken)
	{
		var serviceId = UUID.FromString(SerialPortServiceUuid)
			?? throw new InvalidOperationException("The SPP service UUID could not be parsed.");

		TryCancelDiscovery(adapter);
		try
		{
			return await Task
				.Run(() => Connect(device.CreateRfcommSocketToServiceRecord(serviceId), cancellationToken), cancellationToken)
				.ConfigureAwait(false);
		}
		catch (Exception secureFailure) when (secureFailure is not OperationCanceledException)
		{
			// A cancelled connect surfaces as an IOException, because closing the socket is the only
			// way to interrupt one - so ask the token before treating this as a hardware quirk.
			cancellationToken.ThrowIfCancellationRequested();

			Debug.WriteLine(
				$"ClassicBluetoothTransport: secure RFCOMM to {device.Address} failed ({secureFailure.Message}); trying the insecure record.");
			await Task.Delay(insecureRetryDelay, cancellationToken).ConfigureAwait(false);

			TryCancelDiscovery(adapter);
			try
			{
				return await Task
					.Run(() => Connect(device.CreateInsecureRfcommSocketToServiceRecord(serviceId), cancellationToken), cancellationToken)
					.ConfigureAwait(false);
			}
			catch (Exception insecureFailure) when (insecureFailure is not OperationCanceledException)
			{
				throw new IOException(
					$"Could not open an RFCOMM channel to {device.Name ?? device.Address}. "
					+ $"Secure attempt: {secureFailure.Message}. Insecure attempt: {insecureFailure.Message}. "
					+ "Check that the adapter is powered (ignition on) and not already connected to another phone.",
					insecureFailure);
			}
		}
	}

	/// <summary>
	/// Pumps the socket into the inbox until the adapter goes away.
	/// </summary>
	/// <remarks>
	/// Synchronous reads on a dedicated pool thread, because the Android stream wrappers are
	/// synchronous underneath anyway: an async read would only hide a blocked thread. The loop never
	/// throws - a drop is REPORTED (channel completed with the fault, IsConnected false) and the
	/// session layer decides whether to retry. Retrying in here would reconnect under a caller that
	/// still believes its request is in flight.
	/// </remarks>
	void ReadLoop(Stream stream, ChannelWriter<byte> writer)
	{
		var buffer = new byte[readBufferSize];
		Exception? fault = null;
		try
		{
			while (true)
			{
				var count = stream.Read(buffer, 0, buffer.Length);
				if (count <= 0)
				{
					// The Java read() returned -1: the remote end closed the RFCOMM channel. The
					// adapter has been unplugged, switched off or taken by another phone.
					Debug.WriteLine("ClassicBluetoothTransport: the adapter closed the link (end of stream).");
					break;
				}

				for (var i = 0; i < count; i++)
				{
					writer.TryWrite(buffer[i]);
				}
			}
		}
		catch (Exception ex)
		{
			// IOException on a dropped link, ObjectDisposedException when we closed the stream
			// ourselves. Both end the loop; only the state change tells them apart.
			fault = ex;
		}
		finally
		{
			// The fault travels to whoever is waiting in ReadUntilPromptAsync, so a dropped link
			// surfaces as a failed exchange immediately instead of a five second timeout.
			writer.TryComplete(fault);

			// A no-op after a deliberate disconnect, which already flipped the flag.
			SetConnected(false);
		}
	}

	/// <summary>
	/// Reads until the '>' prompt, or gives up.
	/// </summary>
	/// <remarks>
	/// The prompt is the ONLY framing rule: a single logical answer can arrive as several lines
	/// (multi-frame ISO-TP, or one line per answering ECU), so neither a newline nor a byte count
	/// may end it. The timeout is a give-up limit, never a framing rule.
	/// </remarks>
	static async Task<string> ReadUntilPromptAsync(
		ChannelReader<byte> reader,
		TimeSpan timeout,
		CancellationToken cancellationToken)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(timeout);

		var text = new StringBuilder(responseHint);
		try
		{
			while (true)
			{
				var value = await reader.ReadAsync(deadline.Token).ConfigureAwait(false);
				if (value == promptByte)
				{
					// Prompt removed: the caller wants the answer, not the adapter's punctuation.
					return text.ToString();
				}

				if (value == paddingByte)
				{
					continue;
				}

				// The adapter speaks 7-bit ASCII, so a byte is a char; no decoder state to carry
				// across reads and no chance of a split multi-byte sequence.
				text.Append((char)value);
			}
		}
		catch (ChannelClosedException closed)
		{
			throw new IOException(
				"The Bluetooth link dropped while waiting for the adapter's answer.",
				closed.InnerException ?? closed);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			throw new TimeoutException(
				$"The adapter did not send a '>' prompt within {timeout.TotalSeconds:0.#} s. "
				+ $"Partial answer: \"{Summarize(text)}\".");
		}
	}

	/// <summary>
	/// Throws away everything that belongs to an earlier, unfinished command.
	/// </summary>
	/// <remarks>
	/// Two different jobs, and the second one is the one that was missing.
	/// <para>
	/// When the link is IN STEP, whatever is sitting in the channel is unsolicited noise (a clone
	/// adapter's padding, a stray banner) and a non-blocking sweep is exactly right.
	/// </para>
	/// <para>
	/// When the link is OUT OF STEP - the previous exchange timed out or was cancelled - sweeping
	/// what has already arrived is WORSE THAN NOTHING. The adapter is still transmitting: at the
	/// instant the previous request gave up, its remaining bytes and its '>' prompt had not reached
	/// the channel yet, so the sweep drops nothing, this request writes, and the read that follows
	/// consumes the PREVIOUS answer. Every value from then on is one request stale - the single
	/// nastiest half-duplex failure mode there is, because nothing looks broken: the car answers,
	/// the rate is normal, and the numbers belong to the wrong PID.
	/// So we WAIT for that pending prompt, bounded by <see cref="resynchronisationTimeout"/>,
	/// and only then write. The wait is given up after the timeout rather than retried for ever: if
	/// the prompt never comes the adapter was reset or unplugged, and the exchange that follows will
	/// fail on its own terms with an error the session layer can act on.
	/// </para>
	/// </remarks>
	async Task DrainStaleBytesAsync(ChannelReader<byte> reader, string command, CancellationToken cancellationToken)
	{
		if (linkDesynchronised)
		{
			var (sawPrompt, waited) = await DrainUntilPromptAsync(reader, resynchronisationTimeout, cancellationToken)
				.ConfigureAwait(false);

			// Cleared whatever the outcome: one bounded attempt per stale answer, never a penalty
			// paid by every request from here to the end of the session.
			linkDesynchronised = false;

			Debug.WriteLine(sawPrompt
				? $"ClassicBluetoothTransport: re-synchronised before '{Describe(command)}' after {waited} late byte(s)."
				: $"ClassicBluetoothTransport: no pending prompt within {resynchronisationTimeout.TotalSeconds:0.#} s "
					+ $"before '{Describe(command)}'; {waited} byte(s) dropped and carrying on.");
		}

		var dropped = 0;
		while (reader.TryRead(out _))
		{
			dropped++;
		}

		if (dropped > 0)
		{
			Debug.WriteLine(
				$"ClassicBluetoothTransport: dropped {dropped} stale byte(s) before '{Describe(command)}'.");
		}
	}

	/// <summary>
	/// Reads and discards until the pending '>' arrives, or the bounded window runs out.
	/// </summary>
	/// <returns>Whether the prompt was seen, and how many bytes were thrown away.</returns>
	/// <remarks>
	/// The caller's own token still cancels this: a user who backs out of the screen must not be
	/// held here. A link that died while we waited reports "no prompt" rather than throwing, because
	/// the exchange that follows is where a dead link belongs and it has the better error message.
	/// </remarks>
	static async Task<(bool SawPrompt, int Dropped)> DrainUntilPromptAsync(
		ChannelReader<byte> reader,
		TimeSpan timeout,
		CancellationToken cancellationToken)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(timeout);

		var dropped = 0;
		try
		{
			while (true)
			{
				var value = await reader.ReadAsync(deadline.Token).ConfigureAwait(false);
				dropped++;
				if (value == promptByte)
				{
					return (true, dropped);
				}
			}
		}
		catch (ChannelClosedException)
		{
			return (false, dropped);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			// Our own deadline, not the caller's: the prompt never came.
			return (false, dropped);
		}
	}

	/// <summary>
	/// Blocking connect on a pool thread, with the token wired to the only thing that can stop it.
	/// </summary>
	/// <remarks>
	/// BluetoothSocket.Connect() ignores everything but a close, so cancellation is implemented by
	/// closing the socket from the registration - the call then fails with an IOException, which the
	/// caller re-reads as cancellation. The registration is disposed BEFORE the socket is, so the
	/// callback can never touch a released JNI handle.
	/// </remarks>
	static BluetoothSocket Connect(BluetoothSocket? candidate, CancellationToken cancellationToken)
	{
		if (candidate is null)
		{
			throw new IOException("The Bluetooth stack refused to create an RFCOMM socket.");
		}

		try
		{
			using (cancellationToken.Register(static state => CloseQuietly((BluetoothSocket)state!), candidate))
			{
				candidate.Connect();
			}

			cancellationToken.ThrowIfCancellationRequested();
			return candidate;
		}
		catch
		{
			CloseQuietly(candidate);
			candidate.Dispose();
			throw;
		}
	}

	/// <summary>The bonded devices, OBD candidates first. Runs on a pool thread.</summary>
	IReadOnlyList<BluetoothDeviceInfo> ReadPairedDevices()
	{
		var adapter = ResolveAdapter();
		if (adapter is null)
		{
			LastPairedDeviceStatus = BluetoothDeviceListStatus.NoAdapter;
			return [];
		}

		System.Collections.Generic.ICollection<global::Android.Bluetooth.BluetoothDevice>? bonded;
		try
		{
			if (!adapter.IsEnabled)
			{
				LastPairedDeviceStatus = BluetoothDeviceListStatus.AdapterDisabled;
				return [];
			}

			bonded = adapter.BondedDevices;
		}
		catch (Java.Lang.SecurityException)
		{
			// API 31+ throws instead of returning nothing when BLUETOOTH_CONNECT is missing. Letting
			// it escape would fault a task awaited on the UI thread; reporting it as a typed status
			// lets the picker say "grant the permission" instead of "nothing is paired", which sends
			// the user to the wrong settings screen.
			LastPairedDeviceStatus = BluetoothDeviceListStatus.PermissionDenied;
			return [];
		}

		LastPairedDeviceStatus = BluetoothDeviceListStatus.Ok;

		if (bonded is null || bonded.Count == 0)
		{
			return [];
		}

		var devices = new List<BluetoothDeviceInfo>(bonded.Count);
		foreach (var device in bonded)
		{
			// A bonded entry without an address cannot be connected to; there is nothing to show.
			if (device?.Address is not { Length: > 0 } address)
			{
				continue;
			}

			devices.Add(BluetoothDeviceInfo.Create(device.Name, address));
		}

		// Candidates first so the picker opens on the adapter and not on the user's headphones.
		return
		[
			.. devices
				.OrderByDescending(static device => device.IsObdCandidate)
				.ThenBy(static device => device.Name, StringComparer.OrdinalIgnoreCase)
		];
	}

	/// <summary>
	/// The system Bluetooth adapter.
	/// </summary>
	/// <remarks>
	/// BluetoothManager first: BluetoothAdapter.DefaultAdapter is deprecated from API 31 and is only
	/// kept as a fallback for the older ROMs this app still supports (minSdk 26).
	/// </remarks>
	static BluetoothAdapter? ResolveAdapter()
	{
		var context = AndroidApplication.Context;
		if (context.GetSystemService(Context.BluetoothService) is BluetoothManager manager
			&& manager.Adapter is { } adapter)
		{
			return adapter;
		}

#pragma warning disable CA1422, CS0618 // Deprecated on API 31+; this is the fallback, not the first choice.
		return BluetoothAdapter.DefaultAdapter;
#pragma warning restore CA1422, CS0618
	}

	static void CloseQuietly(BluetoothSocket target)
	{
		try
		{
			target.Close();
		}
		catch (Exception ex)
		{
			// A socket that is already dead is exactly what we wanted; nothing to recover from.
			Debug.WriteLine($"ClassicBluetoothTransport: closing the socket failed: {ex.Message}");
		}
	}

	static void DisposeQuietly(Stream? stream)
	{
		try
		{
			stream?.Dispose();
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"ClassicBluetoothTransport: closing a stream failed: {ex.Message}");
		}
	}

	/// <summary>True for adapter housekeeping, which never waits for the car.</summary>
	static bool IsAtCommand(string command) =>
		command.TrimStart().StartsWith("AT", StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// True for commands that drop the selected protocol, so the next request may have to search.
	/// </summary>
	/// <remarks>
	/// ATZ resets EVERYTHING - echo, headers, ATSH, ATCRA and the protocol - and ATWS is the warm
	/// start that does the same without the reboot delay. ATSPn selects a protocol, and with ATSP0
	/// the search is deferred to the first real request.
	/// </remarks>
	static bool ResetsProtocol(string command)
	{
		var text = command.Trim();
		return text.StartsWith("ATZ", StringComparison.OrdinalIgnoreCase)
			|| text.StartsWith("ATWS", StringComparison.OrdinalIgnoreCase)
			|| text.StartsWith("ATSP", StringComparison.OrdinalIgnoreCase);
	}

	TimeSpan ResolveTimeout(string command, bool searchWindow)
	{
		var text = command.Trim();
		if (text.StartsWith("ATZ", StringComparison.OrdinalIgnoreCase)
			|| text.StartsWith("ATWS", StringComparison.OrdinalIgnoreCase))
		{
			// ATZ reboots the adapter; the banner takes far longer than any data request.
			return ResetTimeout;
		}

		return searchWindow ? ProtocolSearchTimeout : DefaultTimeout;
	}

	/// <summary>The command without its terminator, for a log line or an error message.</summary>
	static string Describe(string command) => command.Trim();

	/// <summary>Collapses a partial answer into one short line for a timeout message.</summary>
	static string Summarize(StringBuilder text)
	{
		var flat = text.ToString().Replace('\r', ' ').Replace('\n', ' ').Trim();
		return flat.Length <= 60 ? flat : flat[..60];
	}

	static string BuildDescription(BluetoothDeviceInfo device) =>
		$"{device.Name} ({device.Address}) - Bluetooth SPP";

	/// <summary>The adapter to open: the selected one, or the single paired candidate.</summary>
	async Task<BluetoothDeviceInfo> ResolveTargetAsync()
	{
		if (SelectedDevice is { } selected)
		{
			return selected;
		}

		// Auto-pick only when there is nothing to pick between. Guessing among several adapters
		// would silently connect to the wrong one and blame the car for the silence.
		var paired = await GetPairedDevicesAsync().ConfigureAwait(false);
		var candidates = paired.Where(static device => device.IsObdCandidate).ToList();
		return candidates.Count switch
		{
			1 => candidates[0],
			0 => throw new InvalidOperationException(
				"No paired Bluetooth device looks like an OBD adapter. Pair the adapter in the "
				+ "Android Bluetooth settings first (the bench FNIRSI appears as \"OBDII\", PIN 1234)."),
			_ => throw new InvalidOperationException(
				$"Several paired devices look like OBD adapters ({string.Join(", ", candidates)}); "
				+ "choose one explicitly before connecting."),
		};
	}

	/// <summary>
	/// Applies the transition under <see cref="stateGate"/> and returns what is left to announce.
	/// </summary>
	/// <returns>The new state when it really changed, or null when there was nothing to change.</returns>
	/// <remarks>
	/// The read loop and a caller's disconnect can both notice the same drop, so who wins is decided
	/// under the lock and only the winner gets to announce anything.
	/// </remarks>
	bool? ApplyConnectedState(bool value)
	{
		lock (stateGate)
		{
			if (connected == value)
			{
				return null;
			}

			connected = value;
			return value;
		}
	}

	/// <summary>
	/// Raises <see cref="ConnectionStateChanged"/> for a transition, once.
	/// </summary>
	/// <remarks>
	/// THE CONTRACT: call this with NEITHER <see cref="gate"/> NOR <see cref="stateGate"/> held.
	/// Handlers run synchronously on whatever thread noticed - marshalling to the UI thread is the
	/// app's job, exactly as in CarDoc.Core - and the session layer's handler reacts to a drop by
	/// reconnecting, which connects, which takes the gate. Raising it from inside the gate would
	/// therefore park that handler on a semaphore its own call chain is holding, and the session
	/// would never move again. It used to be raised from inside, which made that a latent bug; only
	/// the current handler's habit of never calling straight back kept it from firing.
	/// </remarks>
	void Announce(bool? transition)
	{
		if (transition is { } value)
		{
			ConnectionStateChanged?.Invoke(this, value);
		}
	}

	/// <summary>Announces several transitions in the order they happened.</summary>
	void Announce(List<bool> transitions)
	{
		foreach (var value in transitions)
		{
			ConnectionStateChanged?.Invoke(this, value);
		}
	}

	/// <summary>Applies and announces in one step. Only for callers that hold no gate.</summary>
	void SetConnected(bool value) => Announce(ApplyConnectedState(value));

	/// <summary>
	/// Tears the link down. Idempotent, and safe to call from a half-built connect.
	/// </summary>
	/// <returns>The state transition the CALLER still has to announce, off the gate, or null.</returns>
	/// <remarks>
	/// The state change comes FIRST so that the read loop, which is about to see its stream close,
	/// finds the flag already false and stays quiet: a deliberate disconnect is not a dropped link
	/// and must not be reported as one. The flag is flipped here; the EVENT is deliberately not
	/// raised here, because every caller but Dispose holds the gate - see <see cref="Announce(bool?)"/>.
	/// Streams before the socket: closing the socket under a live stream wrapper surfaces as a JNI
	/// level error instead of the clean end-of-stream the read loop expects.
	/// </remarks>
	bool? CloseLink()
	{
		var transition = ApplyConnectedState(false);

		// Whatever the adapter may still have been sending belongs to a channel that is about to be
		// thrown away, so the next link starts synchronised by definition.
		linkDesynchronised = false;

		DisposeQuietly(input);
		input = null;
		DisposeQuietly(output);
		output = null;

		var open = socket;
		socket = null;
		if (open is not null)
		{
			CloseQuietly(open);
			open.Dispose();
		}

		// TryComplete is idempotent; the read loop completes the same channel when it unwinds.
		inbox?.Writer.TryComplete();
		inbox = null;

		return transition;
	}

	/// <summary>Remembers a transition for <see cref="Announce(List{bool})"/>, ignoring non-events.</summary>
	static void Record(List<bool> transitions, bool? transition)
	{
		if (transition is { } value)
		{
			transitions.Add(value);
		}
	}

	async Task WaitForReaderAsync()
	{
		var reader = readerTask;
		readerTask = null;
		if (reader is null)
		{
			return;
		}

		try
		{
			// The loop unblocks as soon as the closed stream fails its read.
			await reader.WaitAsync(readerShutdownTimeout).ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
			// Nothing to do about it: the thread is parked in a native read and will end when the
			// handle is released. Blocking the caller any longer would not help.
			Debug.WriteLine("ClassicBluetoothTransport: the read loop did not stop within the shutdown window.");
		}
	}

	/// <summary>
	/// Marks the transport dead and closes the socket, without ever blocking.
	/// </summary>
	/// <remarks>
	/// <see cref="DisposeAsync"/> is the orderly path: it disconnects UNDER THE GATE first, so by
	/// the time it lands here nobody is inside. This path has to survive being called directly, and
	/// the rule it follows is the one that matters: a semaphore is never disposed while a caller may
	/// still be in it. An exchange that is inside calls <c>gate.Release()</c> from its finally, and
	/// releasing a disposed semaphore throws ObjectDisposedException FROM THAT FINALLY - which
	/// replaces the IOException that actually broke the link with a bookkeeping error, so the
	/// session layer sees a bug in itself instead of a dropped socket.
	/// </remarks>
	void Dispose(bool disposing)
	{
		if (disposed)
		{
			return;
		}

		// Marked dead FIRST: a caller that is about to start an exchange then bounces off
		// ObjectDisposedException at the door instead of ending up inside a gate that is going away.
		disposed = true;
		if (!disposing)
		{
			return;
		}

		// Closing the socket is what ends the read loop; it is not awaited here because a
		// synchronous Dispose must not block on a native read.
		var transition = CloseLink();
		readerTask = null;

		// Taking the gate is how we prove nobody is inside it. It is never released again - the
		// object is dead - and the semaphore is disposed while we still hold it.
		if (gate.Wait(TimeSpan.Zero))
		{
			gate.Dispose();
		}
		else
		{
			// An exchange is still in flight, parked on a read that the socket we just closed is
			// about to fail. Its finally must find a live semaphore, so the gate is left to the GC:
			// a SemaphoreSlim whose AvailableWaitHandle was never asked for holds nothing unmanaged.
			Debug.WriteLine(
				"ClassicBluetoothTransport: an exchange was still in flight at Dispose; "
				+ "the gate is left to the GC rather than disposed under its owner.");
		}

		// Last, and off every gate: the UI still deserves to hear that the pipe is gone.
		Announce(transition);
	}
}