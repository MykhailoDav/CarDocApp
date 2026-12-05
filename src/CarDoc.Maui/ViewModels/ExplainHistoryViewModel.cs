using System.Collections.ObjectModel;
using CarDoc.Core.Explanations;
using CarDoc.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CarDoc.ViewModels;

/// <summary>One saved explanation as the history list shows it.</summary>
public sealed record ExplainHistoryRow(
	int Id,
	string Code,
	string Title,
	ExplanationSeverity Severity,
	string SeverityText,
	string CreatedText,
	string VehicleLabel)
{
	public bool HasVehicle => VehicleLabel.Length > 0;
}

/// <summary>
/// The list of saved AI explanations, newest first, with delete and clear.
/// </summary>
/// <remarks>
/// Both destructive actions go through an in-page confirmation, the same pattern as clearing
/// trouble codes on the fault screen: the view model never needs a Page to show a dialog.
/// </remarks>
public partial class ExplainHistoryViewModel : ObservableObject
{
	readonly IExplanationHistory history;
	readonly INavigationService navigation;

	public ExplainHistoryViewModel(IExplanationHistory history, INavigationService navigation)
	{
		ArgumentNullException.ThrowIfNull(history);
		ArgumentNullException.ThrowIfNull(navigation);

		this.history = history;
		this.navigation = navigation;

		StatusMessage = string.Empty;
		ConfirmTitle = string.Empty;
		ConfirmText = string.Empty;
	}

	public ObservableCollection<ExplainHistoryRow> Items { get; } = [];

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsEmpty))]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsEmpty))]
	[NotifyPropertyChangedFor(nameof(HasItems))]
	[NotifyCanExecuteChangedFor(nameof(RequestClearCommand))]
	public partial int Count { get; set; }

	/// <summary>True only after a load that found nothing - never while still loading.</summary>
	public bool IsEmpty => !IsLoading && Count == 0;

	public bool HasItems => Count > 0;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasStatus))]
	public partial string StatusMessage { get; set; }

	public bool HasStatus => StatusMessage.Length > 0;

	[ObservableProperty]
	public partial bool IsConfirmVisible { get; set; }

	[ObservableProperty]
	public partial string ConfirmTitle { get; set; }

	[ObservableProperty]
	public partial string ConfirmText { get; set; }

	/// <summary>The row awaiting confirmation; null while "clear all" is being confirmed.</summary>
	ExplainHistoryRow? pendingDelete;

	[RelayCommand]
	async Task LoadAsync(CancellationToken cancellationToken)
	{
		IsLoading = true;
		try
		{
			var items = await history.GetAllAsync(cancellationToken);
			Items.Clear();
			foreach (var item in items)
			{
				var answer = item.Explanation;
				Items.Add(new ExplainHistoryRow(
					item.Id,
					answer.Code,
					answer.Title,
					answer.Severity,
					ExplanationText.SeverityText(answer.Severity),
					ExplanationText.Timestamp(item.CreatedAt),
					answer.VehicleLabel ?? string.Empty));
			}

			Count = Items.Count;
			StatusMessage = string.Empty;
		}
		catch (OperationCanceledException)
		{
			// Page left before the read finished.
		}
		catch (Exception)
		{
			StatusMessage = "Не вдалося прочитати історію з пам'яті телефону.";
		}
		finally
		{
			IsLoading = false;
		}
	}

	/// <summary>Opens one saved explanation. Called by the page when a row is tapped.</summary>
	[RelayCommand]
	async Task OpenAsync(ExplainHistoryRow? row)
	{
		if (row is null)
		{
			return;
		}

		try
		{
			await navigation.GoToAsync(AppRoutes.ExplainHistoryDetail, new Dictionary<string, object> { ["id"] = row.Id });
		}
		catch (Exception)
		{
			StatusMessage = "Не вдалося відкрити запис.";
		}
	}

	[RelayCommand]
	void RequestDelete(ExplainHistoryRow? row)
	{
		if (row is null)
		{
			return;
		}

		pendingDelete = row;
		ConfirmTitle = $"Видалити {row.Code}?";
		ConfirmText = "Запис зникне з телефону. Відновити його не можна, але код завжди можна пояснити ще раз.";
		IsConfirmVisible = true;
	}

	[RelayCommand(CanExecute = nameof(HasItems))]
	void RequestClear()
	{
		pendingDelete = null;
		ConfirmTitle = "Очистити всю історію?";
		ConfirmText = $"Буде видалено записів: {Count}. Відновити їх не можна.";
		IsConfirmVisible = true;
	}

	[RelayCommand]
	void CancelConfirm()
	{
		pendingDelete = null;
		IsConfirmVisible = false;
	}

	[RelayCommand]
	async Task ConfirmAsync(CancellationToken cancellationToken)
	{
		IsConfirmVisible = false;
		try
		{
			if (pendingDelete is { } row)
			{
				await history.DeleteAsync(row.Id, cancellationToken);
				Items.Remove(row);
				Count = Items.Count;
				StatusMessage = $"Запис {row.Code} видалено.";
			}
			else
			{
				await history.ClearAsync(cancellationToken);
				Items.Clear();
				Count = 0;
				StatusMessage = "Історію очищено.";
			}
		}
		catch (OperationCanceledException)
		{
			// Page left mid-delete; the next load shows whatever is actually stored.
		}
		catch (Exception)
		{
			StatusMessage = "Не вдалося видалити. Спробуйте ще раз.";
		}
		finally
		{
			pendingDelete = null;
		}
	}
}
