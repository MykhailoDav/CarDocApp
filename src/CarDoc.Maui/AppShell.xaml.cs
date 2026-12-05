using System.Diagnostics;
using CarDoc.Core.Oem;
using CarDoc.Services;
using CarDoc.Views;
using CommunityToolkit.Mvvm.Input;

namespace CarDoc;

/// <summary>
/// The app's navigation chrome: four data tabs, a connection chip in the title bar, and an OEM tab
/// that only exists when there is something to put in it.
/// </summary>
/// <remarks>
/// This is the one place in the app with logic outside a view model, and the reason is that all of
/// it is about the SHELL itself rather than about a screen: which tabs exist, what the title bar
/// says, and where the connection route lives. None of it can be expressed in XAML, and none of it
/// belongs to any single page.
/// <para>
/// The shell lives as long as the process does, which is why the session subscription below is
/// never removed: there is nothing for it to leak into. Every page-scoped subscription in this app
/// is paired with an unsubscribe - this one is the deliberate exception, not an oversight.
/// </para>
/// </remarks>
public partial class AppShell : Shell
{
	/// <summary>The global route the connection screen is registered under.</summary>
	const string connectionRoute = "connection";

	/// <summary>
	/// Where the connection screen is pushed, ALWAYS - never merely "connection" relative to
	/// wherever the user happens to be.
	/// </summary>
	/// <remarks>
	/// ConnectionPage is a DI singleton (it has to be: its AT log and device list must survive
	/// navigation), and Shell keeps one navigation stack PER tab. A relative push would therefore
	/// put the very same Page object on a second tab's stack the moment the user pressed the chip
	/// from a different tab, and a native view cannot have two parents - it crashes. Pinning the
	/// route to one section gives that single instance exactly one home. Coming back lands on the
	/// dashboard, which is where somebody who just connected wanted to be anyway.
	/// </remarks>
	const string connectionLocation = "//dashboard/connection";

	const string oemTabRoute = "oem";
	const string oemContentRoute = "oem-parameters";
	const string pulseAnimationName = "ConnectionPulse";
	const string fallbackTitle = "CarDoc";

	readonly IObdSession session;
	readonly IOemParameterProvider oemParameters;

	/// <summary>Built once and reused, so adding it back is never a second Page object.</summary>
	ShellSection? oemTab;

	ObdSessionState connectionState;
	string connectionStateText = string.Empty;
	string screenTitle = fallbackTitle;
	bool pulsing;

	/// <summary>
	/// The constructor MAUI itself uses, because <c>App.CreateWindow</c> news up the shell.
	/// </summary>
	/// <remarks>
	/// A Shell is not resolved through the container the way a page is, so the two services it needs
	/// are pulled from the platform's provider here rather than being injected. The real constructor
	/// below stays public so that a future host - or a test - can hand them in directly.
	/// </remarks>
	public AppShell()
		: this(Resolve<IObdSession>(), Resolve<IOemParameterProvider>())
	{
	}

	public AppShell(IObdSession session, IOemParameterProvider oemParameters)
	{
		ArgumentNullException.ThrowIfNull(session);
		ArgumentNullException.ThrowIfNull(oemParameters);

		this.session = session;
		this.oemParameters = oemParameters;

		InitializeComponent();

		// Bound explicitly rather than through Shell.BindingContext: setting the shell's own context
		// would propagate down to every page that has not yet assigned one of its own, and a page
		// silently bound to the shell is a whole class of bindings that "work" against the wrong
		// object.
		shellTitleView.BindingContext = this;

		// Registered here and not in MauiProgram because this is the only type that navigates to it.
		// Re-registering the same route with the same target type is a no-op, so a second shell
		// (a new window, a restart) does not trip the duplicate route check.
		Routing.RegisterRoute(connectionRoute, typeof(ConnectionPage));
		Routing.RegisterRoute(AppRoutes.Explain, typeof(ExplainPage));
		Routing.RegisterRoute(AppRoutes.ExplainHistory, typeof(ExplainHistoryPage));
		Routing.RegisterRoute(AppRoutes.ExplainHistoryDetail, typeof(ExplainHistoryDetailPage));

		ApplyState(session.State);
		session.StateChanged += OnSessionStateChanged;

		// Fire and forget on purpose: the shell must be usable before a catalog lookup answers, and
		// the tab appears by itself when it does.
		_ = RefreshOemTabAsync();
	}

	/// <summary>Where the session is, as the title bar's dot renders it.</summary>
	public ObdSessionState ConnectionState
	{
		get => connectionState;
		private set
		{
			if (connectionState == value)
			{
				return;
			}

			connectionState = value;
			OnPropertyChanged();
		}
	}

	/// <summary>The Ukrainian one-word summary next to the dot.</summary>
	public string ConnectionStateText
	{
		get => connectionStateText;
		private set
		{
			if (string.Equals(connectionStateText, value, StringComparison.Ordinal))
			{
				return;
			}

			connectionStateText = value;
			OnPropertyChanged();
		}
	}

	/// <summary>
	/// The current page's title, carried by hand because a TitleView blanks the toolbar's own.
	/// </summary>
	public string ScreenTitle
	{
		get => screenTitle;
		private set
		{
			if (string.Equals(screenTitle, value, StringComparison.Ordinal))
			{
				return;
			}

			screenTitle = value;
			OnPropertyChanged();
		}
	}

	/// <inheritdoc />
	protected override void OnNavigated(ShellNavigatedEventArgs args)
	{
		base.OnNavigated(args);
		ScreenTitle = CurrentPage?.Title is { Length: > 0 } title ? title : fallbackTitle;
	}

	/// <summary>Opens the connection screen from the title bar chip.</summary>
	[RelayCommand]
	async Task OpenConnectionAsync()
	{
		// Pressing the chip while already on the connection screen must not push a second copy of
		// the same singleton page.
		if (CurrentState.Location.OriginalString.EndsWith(connectionRoute, StringComparison.Ordinal))
		{
			return;
		}

		try
		{
			await GoToAsync(connectionLocation);
		}
		catch (Exception exception)
		{
			// A failed navigation is not worth taking the app down for; the chip simply does
			// nothing and the user is still on a working screen.
			Debug.WriteLine($"AppShell: navigating to the connection screen failed: {exception.Message}");
		}
	}

	static T Resolve<T>()
		where T : notnull =>
		(IPlatformApplication.Current?.Services
			?? throw new InvalidOperationException(
				"AppShell was created before the MAUI service provider existed."))
		.GetRequiredService<T>();

	/// <summary>State changes arrive on whatever thread caused them, so they are marshalled.</summary>
	void OnSessionStateChanged(object? sender, ObdSessionState state) =>
		MainThread.BeginInvokeOnMainThread(() =>
		{
			ApplyState(state);

			// Which OEM parameters apply follows the car, and the car is only known once the
			// handshake has read its VIN.
			_ = RefreshOemTabAsync();
		});

	void ApplyState(ObdSessionState state)
	{
		ConnectionState = state;
		ConnectionStateText = Describe(state);
		SetPulsing(state is ObdSessionState.Connecting
			or ObdSessionState.Initialising
			or ObdSessionState.Reconnecting);
	}

	static string Describe(ObdSessionState state) => state switch
	{
		ObdSessionState.Connecting => "Підключення",
		ObdSessionState.Initialising => "Ініціалізація",
		ObdSessionState.Connected => "На зв'язку",
		ObdSessionState.Reconnecting => "Відновлення",
		ObdSessionState.Failed => "Збій",
		ObdSessionState.PermissionDenied => "Немає дозволу",
		_ => "Не підключено",
	};

	/// <summary>
	/// Breathes the dot while the link is being established, and stops dead when it is not.
	/// </summary>
	/// <remarks>
	/// Two halves rather than one repeating fade, so the dot returns to full opacity smoothly
	/// instead of snapping back at the end of every cycle.
	/// </remarks>
	void SetPulsing(bool shouldPulse)
	{
		if (shouldPulse == pulsing)
		{
			return;
		}

		pulsing = shouldPulse;

		if (!shouldPulse)
		{
			this.AbortAnimation(pulseAnimationName);
			connectionDot.Opacity = 1d;
			return;
		}

		var pulse = new Animation();
		pulse.Add(0d, 0.5d, new Animation(opacity => connectionDot.Opacity = opacity, 1d, 0.25d, Easing.SinInOut));
		pulse.Add(0.5d, 1d, new Animation(opacity => connectionDot.Opacity = opacity, 0.25d, 1d, Easing.SinInOut));
		pulse.Commit(this, pulseAnimationName, length: 1200, repeat: static () => true);
	}

	/// <summary>
	/// Asks the catalog whether this car has any OEM parameters at all, and shows or hides the tab.
	/// </summary>
	/// <remarks>
	/// A car with no catalog entry gets no tab - the CORRECT answer, not a gap to paper over. An
	/// always-visible OEM tab that opened on an empty list would claim a capability we do not have.
	/// </remarks>
	async Task RefreshOemTabAsync()
	{
		bool hasParameters;
		try
		{
			var profile = session.Profile;
			hasParameters = await oemParameters
				.HasParametersForAsync(profile?.Vin, profile?.Make, CancellationToken.None)
				.ConfigureAwait(false);
		}
		catch (Exception exception)
		{
			Debug.WriteLine($"AppShell: deciding on the OEM tab failed: {exception.Message}");
			hasParameters = false;
		}

		MainThread.BeginInvokeOnMainThread(() => ApplyOemTab(hasParameters));
	}

	void ApplyOemTab(bool hasParameters)
	{
		if (hasParameters)
		{
			oemTab ??= CreateOemTab();
			if (!mainTabBar.Items.Contains(oemTab))
			{
				mainTabBar.Items.Add(oemTab);
			}

			return;
		}

		if (oemTab is null || !mainTabBar.Items.Contains(oemTab))
		{
			return;
		}

		// Move off the tab before removing it, so Shell is never asked to render a section that is
		// no longer in the tree.
		if (ReferenceEquals(mainTabBar.CurrentItem, oemTab) && mainTabBar.Items.Count > 1)
		{
			mainTabBar.CurrentItem = mainTabBar.Items[0];
		}

		mainTabBar.Items.Remove(oemTab);
	}

	static ShellSection CreateOemTab()
	{
		// ContentTemplate, not Content: Shell resolves a templated page through the DI container and
		// caches it, so OemPage still gets its view model by constructor injection and is not built
		// until the tab is actually opened.
		var content = new ShellContent
		{
			Title = "OEM",
			Route = oemContentRoute,
			ContentTemplate = new DataTemplate(typeof(OemPage)),
		};

		var tab = new Tab
		{
			Title = "OEM",
			Icon = "tab_oem.png",
			Route = oemTabRoute,
		};

		tab.Items.Add(content);
		return tab;
	}
}