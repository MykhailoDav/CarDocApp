using System.Text;
using Android.Runtime;

namespace CarDoc.Services;

/// <summary>
/// Writes unhandled exceptions to a file on the device so a crash in the car can be read later.
/// </summary>
/// <remarks>
/// This app is used with a phone on a windscreen mount, usually nowhere near a laptop. A crash that
/// only exists in logcat is a crash nobody can report: by the time the phone is plugged into a
/// machine the buffer has rolled over. So every unhandled exception is appended to a plain text
/// file in the app's data directory, which the connection screen can then share.
/// <para>
/// All three sinks are needed and they catch different things: the Android runtime raiser sees
/// exceptions crossing the Java/managed boundary (anything thrown inside an Activity, a Service or
/// a Fragment callback), AppDomain sees managed ones that reach the top of a thread, and the task
/// scheduler sees exceptions from tasks nobody awaited - which is exactly how a fire-and-forget
/// reconnect would fail silently.
/// </para>
/// Nothing here rethrows or suppresses: the process still dies as Android intends. The only job is
/// to leave evidence behind first.
/// </remarks>
public static class CrashLog
{
	const string fileName = "crash.log";

	/// <summary>Keeps the file from growing without bound over a long ownership of the phone.</summary>
	const long maxBytes = 256 * 1024;

	static readonly object writeGate = new();
	static bool installed;

	/// <summary>Full path of the crash file, whether or not it exists yet.</summary>
	public static string Path => System.IO.Path.Combine(FileSystem.AppDataDirectory, fileName);

	/// <summary>True when a previous run left something behind.</summary>
	public static bool Exists => File.Exists(Path);

	/// <summary>Hooks the three sinks. Safe to call more than once.</summary>
	public static void Install()
	{
		if (installed)
		{
			return;
		}

		installed = true;

		AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
			Write("AndroidEnvironment", e.Exception);

		AppDomain.CurrentDomain.UnhandledException += (_, e) =>
			Write("AppDomain", e.ExceptionObject as Exception);

		TaskScheduler.UnobservedTaskException += (_, e) =>
		{
			Write("UnobservedTask", e.Exception);

			// Observed now, so this one does NOT have to take the process down: an unawaited task
			// failing is a bug worth recording, not a reason to kill a live diagnostic session.
			e.SetObserved();
		};
	}

	/// <summary>Reads what has been recorded, or null when the file is absent.</summary>
	public static string? Read()
	{
		try
		{
			return File.Exists(Path) ? File.ReadAllText(Path) : null;
		}
		catch (IOException)
		{
			return null;
		}
		catch (UnauthorizedAccessException)
		{
			return null;
		}
	}

	/// <summary>Drops the file once its contents have been dealt with.</summary>
	public static void Clear()
	{
		try
		{
			if (File.Exists(Path))
			{
				File.Delete(Path);
			}
		}
		catch (IOException)
		{
			// A crash log we cannot delete is not worth a second crash.
		}
		catch (UnauthorizedAccessException)
		{
		}
	}

	static void Write(string source, Exception? exception)
	{
		if (exception is null)
		{
			return;
		}

		Android.Util.Log.Error("CarDoc", $"{source}: {exception}");

		try
		{
			var entry = new StringBuilder()
				.AppendLine("================================================================")
				.Append("when   : ").AppendLine(DateTimeOffset.Now.ToString("u"))
				.Append("source : ").AppendLine(source)
				.Append("app    : ").AppendLine(AppInfo.VersionString)
				.Append("android: ").AppendLine(DeviceInfo.VersionString)
				.Append("device : ").Append(DeviceInfo.Manufacturer).Append(' ').AppendLine(DeviceInfo.Model)
				.AppendLine()
				.AppendLine(exception.ToString())
				.AppendLine()
				.ToString();

			// One writer at a time: two threads dying together would interleave their stacks and
			// leave a trace nobody can read, which defeats the whole point of the file.
			lock (writeGate)
			{
				TrimIfHuge();
				File.AppendAllText(Path, entry);
			}
		}
		catch (Exception)
		{
			// The process is already going down. A failure to record that must not mask the cause.
		}
	}

	static void TrimIfHuge()
	{
		try
		{
			var file = new FileInfo(Path);
			if (file.Exists && file.Length > maxBytes)
			{
				File.Delete(Path);
			}
		}
		catch (IOException)
		{
		}
	}
}
