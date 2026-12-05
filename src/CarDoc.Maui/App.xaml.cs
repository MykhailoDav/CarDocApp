namespace CarDoc;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();

		// Dark only (Resources/Styles/Colors.xaml). Pinning it also keeps the status bar icons light
		// when the phone itself is in light mode: Window.StatusBarTheme follows the app theme.
		UserAppTheme = AppTheme.Dark;
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		return new Window(new AppShell());
	}
}
