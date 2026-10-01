using CarDoc.ViewModels;

namespace CarDoc.Views;

/// <summary>
/// The connection screen. Transport choice, adapter picker, the live AT log and the handshake result.
/// </summary>
/// <remarks>
/// No logic lives here on purpose: the page builds itself, takes its view model from the container
/// and forwards exactly two lifecycle moments to it. The forwarding is not optional - the session is
/// a process-wide singleton, so a handler this view model leaves attached would keep the page alive
/// for the rest of the process and every revisit would add another one.
/// </remarks>
public partial class ConnectionPage : ContentPage
{
	readonly ConnectionViewModel viewModel;

	public ConnectionPage(ConnectionViewModel viewModel)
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
