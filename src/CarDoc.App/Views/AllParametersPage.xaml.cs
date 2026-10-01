using CarDoc.ViewModels;

namespace CarDoc.Views;

public partial class AllParametersPage : ContentPage
{
    readonly AllParametersViewModel viewModel;

    public AllParametersPage(AllParametersViewModel viewModel)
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
    /// The view model subscribes to the session here and unsubscribes below. That pair has to be
    /// driven by page lifecycle, and MAUI offers no way to bind it without CommunityToolkit.Maui,
    /// which this project does not reference. Nothing is decided here: the page does no work, makes
    /// no service call and holds no state - it hands the event on and the view model does the rest.
    /// Leaving the handlers attached would pin every visited page to the singleton session.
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