using CarDoc.ViewModels;

namespace CarDoc.Views;

/// <summary>
/// The main dashboard. All of its behaviour lives in <see cref="DashboardViewModel"/>.
/// </summary>
/// <remarks>
/// The two overrides below forward the page's lifecycle and nothing else: no service is called and
/// no decision is taken here. They exist because the view model must not know that a Page - let
/// alone a Shell - is what is showing it, and MAUI has no other way to tell it that the screen came
/// or went. Activation is where the dashboard subscribes to the session and seeds itself from the
/// latest-reading snapshot; deactivation is where it drops those handlers again, which on a
/// singleton session is the difference between a working app and one that keeps every page it has
/// ever shown alive.
/// </remarks>
public partial class DashboardPage : ContentPage
{
	readonly DashboardViewModel viewModel;

	public DashboardPage(DashboardViewModel viewModel)
	{
		ArgumentNullException.ThrowIfNull(viewModel);

		InitializeComponent();
		this.viewModel = viewModel;
		BindingContext = viewModel;
	}

	/// <inheritdoc />
	protected override void OnAppearing()
	{
		base.OnAppearing();
		viewModel.Activate();
	}

	/// <inheritdoc />
	protected override void OnDisappearing()
	{
		viewModel.Deactivate();
		base.OnDisappearing();
	}
}