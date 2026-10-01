using CarDoc.Core.Pids;

namespace CarDoc.Core.Services;

/// <summary>
/// Polls a set of PIDs in a loop and raises every reading as it arrives.
/// </summary>
/// <remarks>
/// The adapter is half-duplex, so the loop is strictly sequential: one request in flight, ever. That
/// is also why <see cref="RefreshRateHz"/> exists - with roughly 56 ms per request, six subscribed
/// parameters cannot refresh faster than about 3 Hz, and the dashboard should show the measured
/// truth instead of a number we wish were true.
/// </remarks>
public interface ILiveDataPoller
{
	bool IsRunning { get; }

	/// <summary>Measured full-cycle rate over the recent past, not the configured one.</summary>
	double RefreshRateHz { get; }

	/// <summary>Delay between cycles. Zero means "as fast as the adapter allows".</summary>
	TimeSpan Interval { get; set; }

	IReadOnlyList<PidDefinition> Subscriptions { get; }

	/// <summary>
	/// Parameters removed from the rotation because the car answered "not supported" repeatedly.
	/// </summary>
	/// <remarks>
	/// Exposed rather than merely deleted, so a screen can say "not available on this car" for a
	/// tile instead of leaving it blank. Blank means "not polled yet"; being in this list means the
	/// car was asked and said no. The bench Espace puts 2F, 42 and 5C in here.
	/// </remarks>
	IReadOnlyList<PidDefinition> UnsupportedPids { get; }

	/// <summary>Raised once per reading, successful or not, on whatever thread the loop runs on.</summary>
	event EventHandler<PidReading>? ReadingReceived;

	/// <summary>
	/// Raised when a parameter leaves the rotation as unsupported, right after its final reading.
	/// </summary>
	/// <remarks>
	/// That final <see cref="ReadingReceived"/> carries <see cref="PidReading.IsSupported"/> false,
	/// so a view model can react to either one; this event exists so a screen does not have to
	/// re-derive "and it is gone now" from a reading.
	/// </remarks>
	event EventHandler<PidDefinition>? PidDropped;

	/// <summary>Replaces the subscription set and starts the loop.</summary>
	/// <param name="pids">The parameters to poll round robin.</param>
	/// <param name="cancellationToken">
	/// Bounds the LIFETIME of the loop, not just this call: cancelling it stops polling. It must
	/// therefore belong to whoever owns the loop. A page-scoped token - the usual
	/// OnDisappearing habit - would kill the loop the moment the user backgrounds the app, which is
	/// precisely what the Android foreground service exists to prevent. Callers that do not own the
	/// loop pass <see cref="CancellationToken.None"/> and stop it with <see cref="StopAsync"/>.
	/// </param>
	Task StartAsync(IEnumerable<PidDefinition> pids, CancellationToken cancellationToken);

	/// <summary>Stops the loop and waits for the request in flight to finish.</summary>
	Task StopAsync();

	/// <summary>Adds a parameter to the running loop; a duplicate is ignored.</summary>
	void Subscribe(PidDefinition pid);

	void Unsubscribe(PidDefinition pid);
}
