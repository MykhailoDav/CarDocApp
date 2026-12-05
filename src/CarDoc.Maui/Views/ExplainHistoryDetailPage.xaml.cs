using CarDoc.ViewModels;

namespace CarDoc.Views;

/// <summary>One saved explanation. The id arrives through Shell query parameters.</summary>
public partial class ExplainHistoryDetailPage : ContentPage
{
	public ExplainHistoryDetailPage(ExplainHistoryDetailViewModel viewModel)
	{
		ArgumentNullException.ThrowIfNull(viewModel);

		InitializeComponent();
		BindingContext = viewModel;
	}
}
