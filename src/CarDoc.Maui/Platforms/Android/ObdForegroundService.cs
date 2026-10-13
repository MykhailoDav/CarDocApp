using System.Diagnostics;
using Android.App;
using Android.Content;
using Android.OS;
using CarDoc.Core.Vehicles;
using Microsoft.Extensions.DependencyInjection;
using AndroidApplication = Android.App.Application;

// Android.OS also defines a Debug type, so the unqualified name is ambiguous in this file.
// Aliasing once beats fully qualifying every call site.
using Debug = System.Diagnostics.Debug;

namespace CarDoc.Services;

/// <summary>
/// The Android host that keeps the process - and with it the RFCOMM socket - alive while the app is
/// in the background.
/// </summary>
/// <remarks>
/// The namespace is CarDoc.Services and NOT CarDoc.Platforms.Android on purpose: a namespace whose
/// last segment is "Android" shadows the binding's own <c>Android.*</c> root inside this file. The
/// file lives under Platforms/Android, so it is only compiled for the android TFM.
/// This service deliberately holds NO logic of its own. <see cref="ObdSession"/> owns the transport,
/// the ELM327 session, the poller and the retry policy; this class only gives that object a reason
/// for Android not to freeze the process, and renders its state into a notification. Duplicating any
/// of the session's behaviour here would mean two things believing they own a half-duplex socket.
/// Why a foreground service at all: the live dashboard is exactly the screen a phone gets locked on
/// while it sits on a windscreen mount, and Android suspends background processes with open sockets
/// within seconds. A "connectedDevice" foreground service is the sanctioned way to keep it.
/// </remarks>
[Service(ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeConnectedDevice, Exported = false)]
public sealed class ObdForegroundService : Service
{
	/// <summary>
	/// The notification channel. API 26 is this app's minimum, so a channel is ALWAYS required: a
	/// notification posted without one is dropped and the foreground start then fails.
	/// </summary>
	const string channelId = "cardoc.obd.session";

	const string channelName = "OBD connection";

	/// <summary>Any non-zero id - StartForeground rejects 0 - and a constant one, so that every
	/// update replaces the ongoing notification instead of stacking a new one.</summary>
	const int notificationId = 1327;

	/// <summary>Identifies the lock in "adb shell dumpsys power", which is how it gets diagnosed.</summary>
	const string wakeLockTag = "CarDoc::ObdPolling";

	static readonly object wakeLockGate = new();

	/// <summary>Guards the start/stop handshake between the session and this service.</summary>
	static readonly object hostGate = new();

	/// <summary>True once startForeground has actually succeeded on a live instance.</summary>
	static bool foregroundActive;

	/// <summary>Set when a stop arrives while a start is still in flight and unacknowledged.</summary>
	static bool stopRequested;

	/// <summary>Static so a recreated Service instance cannot orphan a held lock.</summary>
	static PowerManager.WakeLock? wakeLock;

	/// <summary>The session this instance is hosting; null when Android recreated us without one.</summary>
	IObdSession? session;

	bool foregroundStarted;

	/// <summary>
	/// Asks Android to host the session. Called by <see cref="ObdSession"/> when a connection begins.
	/// </summary>
	/// <remarks>
	/// StartForegroundService (API 26+, and 26 is this app's minimum) is a promise that the service
	/// posts its notification within about five seconds; <see cref="OnStartCommand"/> keeps it.
	/// </remarks>
	public static void Start()
	{
		try
		{
			lock (hostGate)
			{
				// A stop that arrived before the previous start was acknowledged must not cancel
				// this one.
				stopRequested = false;
			}

			var context = AndroidApplication.Context;
			var intent = new Intent(context, typeof(ObdForegroundService));
			context.StartForegroundService(intent);
		}
		catch (Exception ex)
		{
			// ForegroundServiceStartNotAllowedException (API 31+) when the app is not visible, or a
			// SecurityException on a locked down ROM. Degrade instead of failing the connection: the
			// session still works, it just loses its protection against being killed in the
			// background.
			Debug.WriteLine($"ObdForegroundService: could not start the foreground host: {ex.Message}");
		}
	}

	/// <summary>Stops the host again. Called when the user disconnects or the session gives up.</summary>
	public static void Stop()
	{
		try
		{
			lock (hostGate)
			{
				stopRequested = true;

				if (!foregroundActive)
				{
					// The service was started but has not called startForeground yet. Calling
					// StopService now breaks the promise Context.startForegroundService() made on
					// our behalf, and Android answers that by killing the process - which is
					// exactly the crash this guard exists to prevent. The flag is enough: as soon
					// as OnStartCommand has posted its notification it reads it and stops itself.
					return;
				}
			}

			var context = AndroidApplication.Context;
			var intent = new Intent(context, typeof(ObdForegroundService));
			context.StopService(intent);
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"ObdForegroundService: could not stop the foreground host: {ex.Message}");
		}
	}

	/// <summary>Not a bound service: the session is shared through DI, not through a binder.</summary>
	public override IBinder? OnBind(Intent? intent) => null;

	public override void OnCreate()
	{
		base.OnCreate();
		EnsureNotificationChannel();
	}

	/// <summary>
	/// Attaches to the singleton session, posts the ongoing notification and keeps running.
	/// </summary>
	/// <param name="intent">
	/// Null when Android recreated a <see cref="StartCommandResult.Sticky"/> service after killing
	/// the process, which is precisely the case that must not be assumed to have a live session.
	/// </param>
	public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
	{
		// The channel must exist before ANY notification is posted on API 26+, including the
		// fallback one below, so it is the very first thing that happens here.
		EnsureNotificationChannel();

		// Attached first, so the very first notification already says what the session is doing.
		AttachSession();

		if (!TryStartForeground())
		{
			// Context.StartForegroundService is a PROMISE to the system that this service posts a
			// notification within about five seconds. Breaking it is not a soft failure: ActivityManager
			// still has fgRequired set and kills the process with
			// "Context.startForegroundService() did not then call Service.startForeground()".
			// Stopping here without having posted anything is therefore a guaranteed crash on the
			// one path that is most likely to fail - a phone where notifications were refused.
			// So the promise is satisfied with a bare notification first, and only then do we stop.
			SatisfyForegroundPromise();
			StopHost(startId);
			return StartCommandResult.NotSticky;
		}

		lock (hostGate)
		{
			foregroundActive = true;
		}

		bool stopNow;
		lock (hostGate)
		{
			stopNow = stopRequested;
		}

		if (stopNow)
		{
			// A stop arrived while we were starting. The promise is kept now, so stopping is safe.
			StopHost(startId);
			return StartCommandResult.NotSticky;
		}

		AcquireWakeLock();

		if (session is null || session.State is ObdSessionState.Disconnected or ObdSessionState.Failed)
		{
			// A restart after the process was killed. The RFCOMM socket did not survive that, and
			// this service is not allowed to open one - only the session is, and only when the user
			// asks. Stopping is the honest answer; the UI reconnects.
			StopHost(startId);
			return StartCommandResult.NotSticky;
		}

		// Sticky: a phone on a windscreen mount with the screen off is a prime candidate for a
		// low-memory kill, and being restarted (to then find no session and stop) is far better than
		// leaving the user with a dead notification and no process at all.
		return StartCommandResult.Sticky;
	}

	public override void OnDestroy()
	{
		lock (hostGate)
		{
			foregroundActive = false;
		}

		ReleaseWakeLock();

		var current = session;
		session = null;
		if (current is not null)
		{
			current.StateChanged -= OnSessionStateChanged;
		}

		if (foregroundStarted)
		{
			foregroundStarted = false;
			try
			{
				// Remove, not Detach: an ongoing notification for a service that no longer exists is
				// exactly the kind of ghost users uninstall an app over.
				StopForeground(StopForegroundFlags.Remove);
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"ObdForegroundService: StopForeground failed: {ex.Message}");
			}
		}

		base.OnDestroy();
	}

	static string DescribeState(ObdSessionState state) => state switch
	{
		ObdSessionState.Connecting => "Connecting to the adapter",
		ObdSessionState.Initialising => "Initialising the adapter",
		ObdSessionState.Connected => "Connected to the car",
		ObdSessionState.Reconnecting => "Reconnecting to the adapter",
		ObdSessionState.Failed => "Connection lost",
		_ => "Not connected",
	};

	/// <summary>The second notification line: the protocol, plus whatever the session is saying.</summary>
	static string DescribeDetail(IObdSession? session)
	{
		if (session is null)
		{
			return "No diagnostic session is running.";
		}

		// The protocol is a property of the CAR, so before the handshake there is genuinely nothing
		// to show and printing "Automatic" would be a lie.
		var protocol = session.Protocol == ObdProtocol.Auto
			? "Protocol not established yet"
			: session.Protocol.ToHumanName();

		var message = session.StatusMessage;
		return string.IsNullOrWhiteSpace(message) ? protocol : $"{protocol} - {message}";
	}

	/// <summary>
	/// Resolves the ONE session object from the MAUI container.
	/// </summary>
	/// <remarks>
	/// Resolved, never constructed: exactly one thing in the process may hold a half-duplex socket,
	/// and it has to be the same object the view models are bound to. GetService and not
	/// GetRequiredService, because a service started while the process is being rebuilt legitimately
	/// finds nothing and must stop rather than throw inside a system callback.
	/// </remarks>
	void AttachSession()
	{
		if (session is not null)
		{
			return;
		}

		try
		{
			var services = Microsoft.Maui.IPlatformApplication.Current?.Services;
			if (services is null)
			{
				return;
			}

			var resolved = services.GetService<IObdSession>();
			if (resolved is null)
			{
				return;
			}

			session = resolved;
			resolved.StateChanged += OnSessionStateChanged;
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"ObdForegroundService: resolving the session failed: {ex.Message}");
		}
	}

	void OnSessionStateChanged(object? sender, ObdSessionState state) => UpdateNotification();

	/// <summary>
	/// Posts the simplest possible notification so the startForegroundService promise is kept.
	/// </summary>
	/// <remarks>
	/// Deliberately depends on nothing: no session lookup, no content intent, no dynamic text. It
	/// runs on the path where the normal notification could NOT be built, so every extra dependency
	/// is another way to fail while the five second clock is running.
	/// If even this fails there is nothing further to try, and the exception is swallowed rather
	/// than being allowed to replace the real cause in the crash report.
	/// </remarks>
	void SatisfyForegroundPromise()
	{
		try
		{
			EnsureNotificationChannel();

			// The platform builder, matching BuildNotification: one statement per setter, because the
			// binding's setters are annotated nullable and chaining them only buys null warnings.
			var builder = new Notification.Builder(this, channelId);
			builder.SetContentTitle("CarDoc");
			builder.SetContentText("Завершення роботи зі службою підключення…");
			builder.SetSmallIcon(global::Android.Resource.Drawable.StatNotifySync);
			builder.SetOngoing(false);
			var notification = builder.Build();

			if (OperatingSystem.IsAndroidVersionAtLeast(29))
			{
				StartForeground(
					notificationId,
					notification,
					global::Android.Content.PM.ForegroundService.TypeConnectedDevice);
			}
			else
			{
				StartForeground(notificationId, notification);
			}

			foregroundStarted = true;
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"ObdForegroundService: could not satisfy the foreground promise: {ex.Message}");
		}
	}

	/// <summary>
	/// Holds a PARTIAL_WAKE_LOCK while the session is live.
	/// </summary>
	/// <remarks>
	/// A foreground service stops the PROCESS being reclaimed; it does NOT keep the CPU out of
	/// suspend. The polling loop is an await Task.Delay and the RFCOMM reader is a blocking stream
	/// read, and both simply stop making progress under Doze - which is the state a phone enters
	/// minutes after the screen goes off on a windscreen mount.
	/// STATIC on purpose: Android may destroy and recreate the Service object inside one process,
	/// and an instance field would leave the first lock held with nothing able to release it.
	/// Reference counting is off and the release is guarded, so a double release cannot throw
	/// "WakeLock under-locked".
	/// </remarks>
	static void AcquireWakeLock()
	{
		lock (wakeLockGate)
		{
			if (wakeLock is { IsHeld: true })
			{
				return;
			}

			try
			{
				if (AndroidApplication.Context.GetSystemService(PowerService) is not PowerManager power)
				{
					return;
				}

				wakeLock ??= power.NewWakeLock(WakeLockFlags.Partial, wakeLockTag);
				if (wakeLock is null)
				{
					return;
				}

				wakeLock.SetReferenceCounted(false);
				wakeLock.Acquire();
			}
			catch (Exception ex)
			{
				// Without it polling still works while the screen is on, which is better than
				// refusing to connect at all.
				Debug.WriteLine($"ObdForegroundService: wake lock not acquired: {ex.Message}");
			}
		}
	}

	/// <summary>Releases the wake lock. Safe to call when none is held.</summary>
	static void ReleaseWakeLock()
	{
		lock (wakeLockGate)
		{
			try
			{
				if (wakeLock is { IsHeld: true })
				{
					wakeLock.Release();
				}
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"ObdForegroundService: wake lock not released: {ex.Message}");
			}
		}
	}

	bool TryStartForeground()
	{
		try
		{
			var notification = BuildNotification();
			if (notification is null)
			{
				return false;
			}

			if (OperatingSystem.IsAndroidVersionAtLeast(29))
			{
				// The typed overload only exists from API 29 while this app still supports 26, and
				// from API 34 the type is MANDATORY when the manifest declares one - which it does
				// (FOREGROUND_SERVICE_CONNECTED_DEVICE). Hence the guard rather than either extreme.
				StartForeground(
					notificationId,
					notification,
					global::Android.Content.PM.ForegroundService.TypeConnectedDevice);
			}
			else
			{
				StartForeground(notificationId, notification);
			}

			foregroundStarted = true;
			return true;
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"ObdForegroundService: StartForeground failed: {ex.Message}");
			return false;
		}
	}

	/// <summary>Re-renders the ongoing notification after a state change.</summary>
	void UpdateNotification()
	{
		if (!foregroundStarted)
		{
			return;
		}

		try
		{
			var notification = BuildNotification();
			if (notification is null || GetSystemService(NotificationService) is not NotificationManager manager)
			{
				return;
			}

			// The SAME id as StartForeground used: this replaces the ongoing notification in place.
			manager.Notify(notificationId, notification);
		}
		catch (Exception ex)
		{
			// A notification that cannot be shown (POST_NOTIFICATIONS denied on API 33+, channel
			// blocked by the user) must never take the link down with it.
			Debug.WriteLine($"ObdForegroundService: updating the notification failed: {ex.Message}");
		}
	}

	Notification? BuildNotification()
	{
		var current = session;

		// Statement per setter rather than a fluent chain: the binding's setters are annotated
		// nullable, so chaining them buys nothing but a line of null warnings. They all mutate the
		// same builder anyway.
		var builder = new Notification.Builder(this, channelId);
		builder.SetContentTitle(DescribeState(current?.State ?? ObdSessionState.Disconnected));
		builder.SetContentText(DescribeDetail(current));
		builder.SetSmallIcon(global::Android.Resource.Drawable.StatNotifySync);
		builder.SetOngoing(true);

		// The text changes on every state transition; alerting once keeps a reconnect sequence from
		// buzzing the phone five times while the driver is driving.
		builder.SetOnlyAlertOnce(true);

		var contentIntent = BuildContentIntent();
		if (contentIntent is not null)
		{
			builder.SetContentIntent(contentIntent);
		}

		return builder.Build();
	}

	/// <summary>Tapping the notification brings the existing task forward, never a second copy.</summary>
	PendingIntent? BuildContentIntent()
	{
		try
		{
			var launch = PackageManager?.GetLaunchIntentForPackage(PackageName ?? string.Empty);
			if (launch is null)
			{
				return null;
			}

			// Immutable is mandatory from API 31 and harmless before it: the system never needs to
			// fill anything in, it only has to reopen MainActivity, which is SingleTop.
			return PendingIntent.GetActivity(
				this,
				0,
				launch,
				PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"ObdForegroundService: building the content intent failed: {ex.Message}");
			return null;
		}
	}

	void EnsureNotificationChannel()
	{
		try
		{
			if (GetSystemService(NotificationService) is not NotificationManager manager)
			{
				return;
			}

			if (manager.GetNotificationChannel(channelId) is not null)
			{
				return;
			}

			// Low importance on purpose: the notification is a status line, not an alert. Anything
			// higher makes the phone chirp every time the link state changes.
			var channel = new NotificationChannel(channelId, channelName, NotificationImportance.Low)
			{
				Description = "Keeps the connection to the OBD-II adapter alive in the background.",
			};

			channel.SetShowBadge(false);
			channel.EnableVibration(false);
			manager.CreateNotificationChannel(channel);
		}
		catch (Exception ex)
		{
			// Without a channel the notification cannot be shown; TryStartForeground reports that and
			// the session degrades to foreground-only operation instead of crashing here.
			Debug.WriteLine($"ObdForegroundService: creating the notification channel failed: {ex.Message}");
		}
	}

	/// <summary>Takes the notification down and ends this service instance.</summary>
	void StopHost(int startId)
	{
		lock (hostGate)
		{
			foregroundActive = false;
		}

		// First, before anything can throw: a leaked PARTIAL_WAKE_LOCK drains the battery of a
		// phone the user has left on the windscreen and gives no sign that it is doing so.
		ReleaseWakeLock();

		if (foregroundStarted)
		{
			foregroundStarted = false;
			try
			{
				StopForeground(StopForegroundFlags.Remove);
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"ObdForegroundService: StopForeground failed: {ex.Message}");
			}
		}

		// StopSelf(startId) and not StopSelf(): it only stops us if no newer start command is
		// pending, so a connect that arrives while we are giving up is not thrown away with us.
		StopSelf(startId);
	}
}
