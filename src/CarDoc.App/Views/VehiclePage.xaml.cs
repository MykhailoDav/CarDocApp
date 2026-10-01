using CarDoc.ViewModels;

namespace CarDoc.Views;

/// <summary>
/// The vehicle identity screen. Holds no logic: it binds, and it forwards the two lifecycle
/// callbacks the view model needs in order to subscribe to the session and let go of it again.
/// </summary>
public partial class VehiclePage : ContentPage
{
	readonly VehicleViewModel viewModel;

	public VehiclePage(VehicleViewModel viewModel)
	{
		ArgumentNullException.ThrowIfNull(viewModel);

		InitializeComponent();
		this.viewModel = viewModel;
		BindingContext = viewModel;
	}

	/// <summary>Hands activation to the view model; a leaked session handler would outlive this page.</summary>
	protected override void OnAppearing()
	{
		base.OnAppearing();
		viewModel.OnAppearing();
	}

	/// <inheritdoc cref="OnAppearing" />
	protected override void OnDisappearing()
	{
		viewModel.OnDisappearing();
		base.OnDisappearing();
	}
}
