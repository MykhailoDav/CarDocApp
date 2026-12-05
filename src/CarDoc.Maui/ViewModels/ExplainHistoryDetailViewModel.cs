using CarDoc.Core.Explanations;
using CarDoc.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CarDoc.ViewModels;

/// <summary>
/// One saved explanation, shown exactly as it was received.
/// </summary>
/// <remarks>
/// It is a historical record: this screen never calls the backend. "Запитати ще раз" opens the
/// live explain screen for the same code and produces a NEW history entry; the one shown here is
/// never overwritten.
/// </remarks>
public partial class ExplainHistoryDetailViewModel : ObservableObject, IQueryAttributable
{
	readonly IExplanationHistory history;
	readonly INavigationService navigation;

	int id;

	public ExplainHistoryDetailViewModel(IExplanationHistory history, INavigationService navigation)
	{
		ArgumentNullException.ThrowIfNull(history);
		ArgumentNullException.ThrowIfNull(navigation);

		this.history = history;
		this.navigation = navigation;

		SavedText = string.Empty;
		StatusMessage = string.Empty;
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasItem))]
	[NotifyPropertyChangedFor(nameof(SeverityText))]
	[NotifyPropertyChangedFor(nameof(DriveAdviceText))]
	[NotifyPropertyChangedFor(nameof(VehicleText))]
	[NotifyPropertyChangedFor(nameof(HasVehicle))]
	[NotifyPropertyChangedFor(nameof(GroundingText))]
	public partial DtcExplanation? Item { get; set; }

	public bool HasItem => Item is not null;

	public string SeverityText => ExplanationText.SeverityText(Item?.Severity);

	public string DriveAdviceText => ExplanationText.DriveAdviceText(Item?.DriveAdvice);

	public string VehicleText => ExplanationText.VehicleText(Item?.VehicleLabel);

	public bool HasVehicle => VehicleText.Length > 0;

	public string GroundingText => ExplanationText.GroundingText(Item?.Grounding);

	/// <summary>"Збережено 05.12.2026 16:42 · gemini-3.8-flash".</summary>
	[ObservableProperty]
	public partial string SavedText { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasStatus))]
	public partial string StatusMessage { get; set; }

	public bool HasStatus => StatusMessage.Length > 0;

	[ObservableProperty]
	public partial bool IsConfirmVisible { get; set; }

	public void ApplyQueryAttributes(IDictionary<string, object> query)
	{
		ArgumentNullException.ThrowIfNull(query);

		if (query.TryGetValue("id", out var value) && value is int requested)
		{
			id = requested;
			LoadCommand.Execute(null);
		}
	}

	[RelayCommand]
	async Task LoadAsync(CancellationToken cancellationToken)
	{
		try
		{
			var item = await history.GetAsync(id, cancellationToken);
			if (item is null)
			{
				Item = null;
				StatusMessage = "Запис не знайдено: можливо, його вже видалено.";
				return;
			}

			Item = item.Explanation;
			SavedText = $"Збережено {ExplanationText.Timestamp(item.CreatedAt)} · {item.Explanation.Model}";
			StatusMessage = string.Empty;
		}
		catch (OperationCanceledException)
		{
			// Page left before the read finished.
		}
		catch (Exception)
		{
			StatusMessage = "Не вдалося прочитати запис.";
		}
	}

	/// <summary>Opens the live explain screen for the same code. Creates a new entry, never edits this one.</summary>
	[RelayCommand]
	async Task AskAgainAsync()
	{
		if (Item is null)
		{
			return;
		}

		try
		{
			await navigation.GoToAsync($"../{AppRoutes.Explain}", new Dictionary<string, object> { ["code"] = Item.Code });
		}
		catch (Exception)
		{
			StatusMessage = "Не вдалося відкрити AI-пояснення.";
		}
	}

	[RelayCommand]
	void RequestDelete() => IsConfirmVisible = true;

	[RelayCommand]
	void CancelDelete() => IsConfirmVisible = false;

	[RelayCommand]
	async Task ConfirmDeleteAsync(CancellationToken cancellationToken)
	{
		IsConfirmVisible = false;
		try
		{
			await history.DeleteAsync(id, cancellationToken);
			await navigation.GoToAsync("..", null);
		}
		catch (OperationCanceledException)
		{
			// Page left mid-delete.
		}
		catch (Exception)
		{
			StatusMessage = "Не вдалося видалити запис.";
		}
	}
}
