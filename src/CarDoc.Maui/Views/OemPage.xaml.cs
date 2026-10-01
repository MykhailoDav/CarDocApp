using CarDoc.ViewModels;

namespace CarDoc.Views;

public partial class OemPage : ContentPage
{
	readonly OemViewModel viewModel;

	public OemPage(OemViewModel viewModel)
	{
		ArgumentNullException.ThrowIfNull(viewModel);

		InitializeComponent();
		this.viewModel = viewModel;
		BindingContext = viewModel;
	}

	/// <summary>
	/// The only two members besides the constructor, and both of them only forward.
	/// </summary>
	/// <remarks>
	/// The view model subscribes to the singleton session here and unsubscribes below. That pair
	/// has to be driven by page lifecycle, and MAUI offers no way to bind it without
	/// CommunityToolkit.Maui, which this project does not reference. Nothing is decided here: the
	/// page does no work, makes no service call and holds no state.
	/// </remarks>
	protected override void OnAppearing()
	{
		base.OnAppearing();
		viewModel.AppearingCommand.Execute(null);
	}

	protected override void OnDisappearing()
	{
		viewModel.DisappearingCommand.Execute(null);
		base.OnDisappearing();
	}
}