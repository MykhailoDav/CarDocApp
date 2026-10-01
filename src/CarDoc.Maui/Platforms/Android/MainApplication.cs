using Android.App;
using Android.Runtime;
using CarDoc.Services;

namespace CarDoc;

[Application]
public class MainApplication : MauiApplication
{
	public MainApplication(IntPtr handle, JniHandleOwnership ownership)
		: base(handle, ownership)
	{
	}

	public override void OnCreate()
	{
		// Installed before the MAUI app is built, so a failure during startup is recorded too.
		CrashLog.Install();
		base.OnCreate();
	}

	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
