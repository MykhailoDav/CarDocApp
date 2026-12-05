using CarDoc.ViewModels;
using CarDoc.Views;
using Microsoft.Extensions.DependencyInjection;

namespace CarDoc.Services;

/// <summary>
/// Registers every page and view model, so Shell and the routing table can resolve them through the
/// container instead of newing them up.
/// </summary>
/// <remarks>
/// Kept apart from <see cref="ServiceRegistration"/> on purpose: that file registers the app's
/// object graph, which exists because of the hardware, while this one registers the UI, which exists
/// because of navigation. They also disagree about lifetimes, and the disagreement is the point.
/// <para>
/// SINGLETON for the two screens whose state must survive navigation. The connection screen owns the
/// live AT handshake log and the paired-device list, and the dashboard owns the tile layout and the
/// readings seeded from <c>IObdSession.LatestReadings</c>; rebuilding either on every tab switch
/// would throw away exactly the thing the user came back to look at. Both are also permanent
/// destinations - one tab, one instance, for the life of the process - so nothing accumulates.
/// </para>
/// <para>
/// TRANSIENT for the rest. A parameter picker, a vehicle sheet, a DTC list and the OEM screen are
/// all "open it, read it, leave it": they hold selections and filters that should start clean, and
/// their view models subscribe to the singleton session only between Appearing and Disappearing.
/// None of them implements IDisposable, which matters here - Microsoft DI tracks every transient
/// IDisposable it resolves from the root provider and never releases it, so a disposable transient
/// view model would leak one instance per navigation.
/// </para>
/// <para>
/// Shell resolves a <c>ContentTemplate</c> page through this container (falling back to
/// ActivatorUtilities), which is what lets every page take its view model as a constructor argument
/// and do nothing else.
/// </para>
/// </remarks>
public static class ViewRegistration
{
	/// <summary>Registers every page and view model the shell can navigate to.</summary>
	public static IServiceCollection AddCarDocViews(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		// ---- Long lived: state that has to survive a tab switch --------------------------
		services.AddSingleton<ConnectionViewModel>();
		services.AddSingleton<DashboardViewModel>();
		services.AddSingleton<ConnectionPage>();
		services.AddSingleton<DashboardPage>();

		// ---- Per visit: opened, read, left ------------------------------------------------
		services.AddTransient<AllParametersViewModel>();
		services.AddTransient<VehicleViewModel>();
		services.AddTransient<DtcViewModel>();
		services.AddTransient<OemViewModel>();
		services.AddTransient<ExplainViewModel>();
		services.AddTransient<ExplainHistoryViewModel>();
		services.AddTransient<ExplainHistoryDetailViewModel>();

		services.AddTransient<AllParametersPage>();
		services.AddTransient<VehiclePage>();
		services.AddTransient<DtcPage>();
		services.AddTransient<OemPage>();
		services.AddTransient<ExplainPage>();
		services.AddTransient<ExplainHistoryPage>();
		services.AddTransient<ExplainHistoryDetailPage>();

		return services;
	}
}