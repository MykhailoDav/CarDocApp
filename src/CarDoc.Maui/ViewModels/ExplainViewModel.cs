using System.Globalization;
using CarDoc.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CarDoc.ViewModels;

/// <summary>
/// The AI explanation screen: one trouble code in, a plain-language explanation out.
/// </summary>
/// <remarks>
/// Four visible states, and exactly one of them at a time: idle (nothing asked yet), loading,
/// success and error. A retry is the same command as the first attempt, so a failed request never
/// needs the app to be restarted, and the code the user typed survives the failure.
/// </remarks>
public partial class ExplainViewModel : ObservableObject, IQueryAttributable
{
	readonly DtcExplainApiClient api;
	readonly BackendSettings backendSettings;
	readonly IObdSession session;
	readonly ExplanationHistoryStore history;
	readonly INavigationService navigation;

	public ExplainViewModel(
		DtcExplainApiClient api,
		BackendSettings backendSettings,
		IObdSession session,
		ExplanationHistoryStore history,
		INavigationService navigation)
	{
		ArgumentNullException.ThrowIfNull(api);
		ArgumentNullException.ThrowIfNull(backendSettings);
		ArgumentNullException.ThrowIfNull(session);
		ArgumentNullException.ThrowIfNull(history);
		ArgumentNullException.ThrowIfNull(navigation);

		this.api = api;
		this.backendSettings = backendSettings;
		this.session = session;
		this.history = history;
		this.navigation = navigation;
		SavedMessage = string.Empty;

		Code = string.Empty;
		ErrorMessage = string.Empty;
		BackendUrl = backendSettings.BaseUrl;
		BackendUrlMessage = string.Empty;
		VehicleText = string.Empty;
		UseVehicle = true;
		RefreshVehicle();
	}

	/// <summary>"Renault Grand Espace 2010" when the session knows the car, empty otherwise.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasVehicle))]
	public partial string VehicleText { get; set; }

	public bool HasVehicle => VehicleText.Length > 0;

	/// <summary>Whether the car is sent along with the code. On by default when it is known.</summary>
	[ObservableProperty]
	public partial bool UseVehicle { get; set; }

	/// <summary>The car the explanation was given for, as the backend echoed it back.</summary>
	public string ResultVehicleText => Result?.VehicleLabel is { Length: > 0 } label ? $"Для: {label}" : string.Empty;

	public bool HasResultVehicle => ResultVehicleText.Length > 0;

	/// <summary>The code being explained, as typed or as handed over from the fault list.</summary>
	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(ExplainCommand))]
	public partial string Code { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsIdle))]
	[NotifyCanExecuteChangedFor(nameof(ExplainCommand))]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasError))]
	[NotifyPropertyChangedFor(nameof(IsIdle))]
	public partial string ErrorMessage { get; set; }

	public bool HasError => ErrorMessage.Length > 0;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasResult))]
	[NotifyPropertyChangedFor(nameof(IsIdle))]
	[NotifyPropertyChangedFor(nameof(SeverityText))]
	[NotifyPropertyChangedFor(nameof(DriveAdviceText))]
	[NotifyPropertyChangedFor(nameof(MetaText))]
	[NotifyPropertyChangedFor(nameof(ResultVehicleText))]
	[NotifyPropertyChangedFor(nameof(HasResultVehicle))]
	public partial DtcExplanationDto? Result { get; set; }

	public bool HasResult => Result is not null;

	/// <summary>Nothing has been asked yet: the hint card is shown.</summary>
	public bool IsIdle => !IsLoading && !HasResult && !HasError;

	public string SeverityText => ExplanationText.Severity(Result?.Severity);

	public string DriveAdviceText => ExplanationText.DriveAdvice(Result?.DriveAdvice);

	/// <summary>Whether the last answer made it into the local history.</summary>
	[ObservableProperty]
	public partial string SavedMessage { get; set; }

	public string MetaText => Result is null
		? string.Empty
		: $"{Result.Model} · {Result.LatencyMs} мс · запит {Result.RequestId}";

	[ObservableProperty]
	public partial string BackendUrl { get; set; }

	[ObservableProperty]
	public partial string BackendUrlMessage { get; set; }

	/// <summary>Shell hands over ?code=P0401 when the screen is opened from the fault list.</summary>
	public void ApplyQueryAttributes(IDictionary<string, object> query)
	{
		ArgumentNullException.ThrowIfNull(query);

		if (query.TryGetValue("code", out var value) && value is string code && code.Length > 0)
		{
			Code = code;
			Result = null;
			ErrorMessage = string.Empty;
		}
	}

	[RelayCommand(CanExecute = nameof(CanExplain))]
	async Task ExplainAsync(CancellationToken cancellationToken)
	{
		var code = Code.Trim();
		if (code.Length == 0)
		{
			ErrorMessage = "Введіть код помилки, наприклад P0401.";
			return;
		}

		ErrorMessage = string.Empty;
		SavedMessage = string.Empty;
		Result = null;
		IsLoading = true;
		try
		{
			var answer = await api.ExplainAsync(code, BuildVehicleContext(), cancellationToken);
			Result = answer;

			// Only a successful, validated answer is stored. Every failure above skips this line.
			try
			{
				await history.AddAsync(answer, cancellationToken);
				SavedMessage = "Збережено в історію.";
			}
			catch (Exception exception) when (exception is not OperationCanceledException)
			{
				// The answer is on screen either way; a full disk must not turn it into an error.
				SavedMessage = "Не вдалося зберегти в історію.";
			}
		}
		catch (OperationCanceledException)
		{
			// The page was left while the request was in flight. Nothing to show.
		}
		catch (BackendException exception)
		{
			ErrorMessage = exception.Message;
		}
		catch (Exception)
		{
			ErrorMessage = "Сталася неочікувана помилка. Спробуйте ще раз.";
		}
		finally
		{
			IsLoading = false;
		}
	}

	bool CanExplain() => !IsLoading && !string.IsNullOrWhiteSpace(Code);

	/// <summary>Called from the page's OnAppearing: the car may have been identified meanwhile.</summary>
	public void OnAppearing() => RefreshVehicle();

	void RefreshVehicle()
	{
		var profile = session.Profile;
		var parts = new[] { profile?.Make, profile?.Model, profile?.ModelYear?.ToString(CultureInfo.InvariantCulture) };
		VehicleText = string.Join(' ', parts.Where(static part => !string.IsNullOrWhiteSpace(part)));
	}

	/// <summary>The car for the request, or null when it is unknown or the user switched it off.</summary>
	VehicleContextDto? BuildVehicleContext()
	{
		var profile = session.Profile;
		if (!UseVehicle || !HasVehicle || profile is null)
		{
			return null;
		}

		return new VehicleContextDto(profile.Make, profile.Model, profile.ModelYear);
	}

	/// <summary>Opens the list of saved explanations.</summary>
	[RelayCommand]
	async Task OpenHistoryAsync()
	{
		try
		{
			await navigation.GoToAsync(AppRoutes.ExplainHistory, null);
		}
		catch (Exception)
		{
			ErrorMessage = "Не вдалося відкрити історію.";
		}
	}

	[RelayCommand]
	void SaveBackendUrl()
	{
		if (backendSettings.TrySetBaseUrl(BackendUrl))
		{
			BackendUrl = backendSettings.BaseUrl;
			BackendUrlMessage = "Адресу збережено.";
		}
		else
		{
			BackendUrlMessage = "Некоректна адреса. Приклад: http://192.168.0.10:8000";
		}
	}

	/// <summary>Called from the page's OnDisappearing: a request must not outlive its screen.</summary>
	public void OnDisappearing() => ExplainCommand.Cancel();
}
