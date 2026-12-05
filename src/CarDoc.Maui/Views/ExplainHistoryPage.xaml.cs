using CarDoc.ViewModels;

namespace CarDoc.Views;

/// <summary>The saved explanations. Reloads on every appearance, so a delete elsewhere shows up.</summary>
public partial class ExplainHistoryPage : ContentPage
{
	readonly ExplainHistoryViewModel viewModel;

	public ExplainHistoryPage(ExplainHistoryViewModel viewModel)
	{
		ArgumentNullException.ThrowIfNull(viewModel);

		InitializeComponent();
		this.viewModel = viewModel;
		BindingContext = viewModel;
	}

	protected override void OnAppearing()
	{
		base.OnAppearing();
		viewModel.LoadCommand.Execute(null);
	}

	protected override void OnDisappearing()
	{
		viewModel.LoadCommand.Cancel();
		base.OnDisappearing();
	}

	void OnRowTapped(object? sender, TappedEventArgs e)
	{
		if (sender is BindableObject { BindingContext: ExplainHistoryRow row })
		{
			viewModel.OpenCommand.Execute(row);
		}
	}

	void OnDeleteClicked(object? sender, EventArgs e)
	{
		if (sender is BindableObject { BindingContext: ExplainHistoryRow row })
		{
			viewModel.RequestDeleteCommand.Execute(row);
		}
	}
}
