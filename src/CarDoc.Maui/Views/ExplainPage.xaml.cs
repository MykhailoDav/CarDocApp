using CarDoc.ViewModels;

namespace CarDoc.Views;

/// <summary>The AI explanation screen. Binds, and cancels a request in flight when it is left.</summary>
public partial class ExplainPage : ContentPage
{
	readonly ExplainViewModel viewModel;

	public ExplainPage(ExplainViewModel viewModel)
	{
		ArgumentNullException.ThrowIfNull(viewModel);

		InitializeComponent();
		this.viewModel = viewModel;
		BindingContext = viewModel;
	}

	protected override void OnAppearing()
	{
		base.OnAppearing();
		viewModel.OnAppearing();
	}

	protected override void OnDisappearing()
	{
		viewModel.OnDisappearing();
		base.OnDisappearing();
	}
}
