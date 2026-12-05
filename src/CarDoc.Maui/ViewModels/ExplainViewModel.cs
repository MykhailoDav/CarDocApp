using System.Globalization;
using CarDoc.Core.Explanations;
using CarDoc.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CarDoc.ViewModels;

/// <summary>
/// The AI explanation screen: one trouble code in, a plain-language explanation out.
/// </summary>
/// <remarks>
/// After the lab 5 refactoring this class only turns user actions into a call to
/// <see cref="ExplainDtcUseCase"/> and the outcome into one <see cref="ExplainUiState"/>. It no
/// longer knows about HTTP, JSON, the backend's error codes or the history store: validation and
/// saving live in the use case, transport and error categories in the repository.
/// </remarks>
public partial class ExplainViewModel : ObservableObject, IQueryAttributable
{
	readonly ExplainDtcUseCase explainUseCase;
	readonly BackendSettings backendSettings;
	readonly IObdSession session;
	readonly INavigationService navigation;

	public ExplainViewModel(
		ExplainDtcUseCase explainUseCase,
		BackendSettings backendSettings,
		IObdSession session,
		INavigationService navigation)
	{
		ArgumentNullException.ThrowIfNull(explainUseCase);
		ArgumentNullException.ThrowIfNull(backendSettings);
		ArgumentNullException.ThrowIfNull(session);
		ArgumentNullException.ThrowIfNull(navigation);

		this.explainUseCase = explainUseCase;
		this.backendSettings = backendSettings;
		this.session = session;
		this.navigation = navigation;

		Code = string.Empty;
		ErrorMessage = string.Empty;
		SavedMessage = string.Empty;
		VehicleText = string.Empty;
		BackendUrl = backendSettings.BaseUrl;
		BackendUrlMessage = string.Empty;
		UseVehicle = true;
		ReadingsText = string.Empty;
		UseReadings = true;
		UseDemoAnswers = backendSettings.UseFakeExplanations;
		RefreshVehicle();
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsIdle))]
	[NotifyPropertyChangedFor(nameof(IsLoading))]
	[NotifyPropertyChangedFor(nameof(HasResult))]
	[NotifyPropertyChangedFor(nameof(HasError))]
	[NotifyPropertyChangedFor(nameof(HasNoResult))]
	[NotifyCanExecuteChangedFor(nameof(ExplainCommand))]
	[NotifyCanExecuteChangedFor(nameof(RetryCommand))]
	public partial ExplainUiState State { get; set; }

	public bool IsIdle => State == ExplainUiState.Idle;

	public bool IsLoading => State == ExplainUiState.Loading;

	public bool HasResult => State == ExplainUiState.Success;

	public bool HasError => State == ExplainUiState.Error;

	public bool HasNoResult => State == ExplainUiState.NoResult;

	/// <summary>The code as typed or handed over from the fault list. Survives every failure.</summary>
	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(ExplainCommand))]
	public partial string Code { get; set; }

	[ObservableProperty]
	public partial string ErrorMessage { get; set; }

	/// <summary>False for bad input: retrying the same code cannot help, the user has to fix it.</summary>
	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(RetryCommand))]
	public partial bool CanRetry { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(SeverityText))]
	[NotifyPropertyChangedFor(nameof(DriveAdviceText))]
	[NotifyPropertyChangedFor(nameof(MetaText))]
	[NotifyPropertyChangedFor(nameof(ResultVehicleText))]
	[NotifyPropertyChangedFor(nameof(HasResultVehicle))]
	[NotifyPropertyChangedFor(nameof(IsDemoResult))]
	[NotifyPropertyChangedFor(nameof(GroundingText))]
	public partial DtcExplanation? Result { get; set; }

	/// <summary>"Звірено з довідником CarDoc · враховано 2 показники", or empty for old answers.</summary>
	public string GroundingText => ExplanationText.GroundingText(Result?.Grounding);

	public string SeverityText => ExplanationText.SeverityText(Result?.Severity);

	public string DriveAdviceText => ExplanationText.DriveAdviceText(Result?.DriveAdvice);

	public string ResultVehicleText => ExplanationText.VehicleText(Result?.VehicleLabel);

	public bool HasResultVehicle => ResultVehicleText.Length > 0;

	public bool IsDemoResult => Result?.IsDemo ?? false;

	public string MetaText => Result is null
		? string.Empty
		: $"{Result.Model} · {Result.LatencyMs} мс · запит {Result.RequestId}";

	/// <summary>Whether the last answer made it into the local history, and if not, why.</summary>
	[ObservableProperty]
	public partial string SavedMessage { get; set; }

	/// <summary>"Renault Grand Espace 2010" when the session knows the car, empty otherwise.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasVehicle))]
	public partial string VehicleText { get; set; }

	public bool HasVehicle => VehicleText.Length > 0;

	/// <summary>Whether the car is sent along with the code. On by default when it is known.</summary>
	[ObservableProperty]
	public partial bool UseVehicle { get; set; }

	/// <summary>"Буде надіслано показників: 5" while connected and polling, empty otherwise.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasReadings))]
	public partial string ReadingsText { get; set; }

	public bool HasReadings => ReadingsText.Length > 0;

	/// <summary>Whether live values go along with the code (lab 6). On by default when there are any.</summary>
	[ObservableProperty]
	public partial bool UseReadings { get; set; }

	[ObservableProperty]
	public partial string BackendUrl { get; set; }

	[ObservableProperty]
	public partial string BackendUrlMessage { get; set; }

	/// <summary>Debug switch: canned answers from the fake repository instead of the backend.</summary>
	[ObservableProperty]
	public partial bool UseDemoAnswers { get; set; }

	partial void OnUseDemoAnswersChanged(bool value) => backendSettings.UseFakeExplanations = value;

	/// <summary>
	/// Shell hands over ?code=P0401 when the screen is opened from the fault list or from a saved
	/// entry. The tap on the code IS the user's request, so the explanation starts right away
	/// instead of waiting for a second tap on "Пояснити" (lab 7 fix).
	/// </summary>
	public void ApplyQueryAttributes(IDictionary<string, object> query)
	{
		ArgumentNullException.ThrowIfNull(query);

		if (query.TryGetValue("code", out var value) && value is string code && code.Length > 0)
		{
			Code = code;
			Result = null;
			ErrorMessage = string.Empty;
			State = ExplainUiState.Idle;
			RefreshVehicle();

			if (ExplainCommand.CanExecute(null))
			{
				ExplainCommand.Execute(null);
			}
		}
	}

	/// <summary>Called from the page's OnAppearing: the car may have been identified meanwhile.</summary>
	public void OnAppearing() => RefreshVehicle();

	/// <summary>Called from the page's OnDisappearing: a request must not outlive its screen.</summary>
	public void OnDisappearing()
	{
		ExplainCommand.Cancel();
		RetryCommand.Cancel();
	}

	[RelayCommand(CanExecute = nameof(CanExplain))]
	Task ExplainAsync(CancellationToken cancellationToken) => RunAsync(cancellationToken);

	bool CanExplain() => State != ExplainUiState.Loading && !string.IsNullOrWhiteSpace(Code);

	/// <summary>A separate action from the first attempt: only offered after a retryable failure.</summary>
	[RelayCommand(CanExecute = nameof(CanRetryNow))]
	Task RetryAsync(CancellationToken cancellationToken) => RunAsync(cancellationToken);

	bool CanRetryNow() => State == ExplainUiState.Error && CanRetry;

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
			CanRetry = false;
			State = ExplainUiState.Error;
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

	async Task RunAsync(CancellationToken cancellationToken)
	{
		var previous = Result;
		ErrorMessage = string.Empty;
		SavedMessage = string.Empty;
		State = ExplainUiState.Loading;

		try
		{
			var outcome = await explainUseCase.ExecuteAsync(Code, BuildVehicle(), BuildReadings(), cancellationToken);
			var result = outcome.Result;

			if (result.IsSuccess && result.Value.Status == ExplanationStatus.InsufficientData)
			{
				// Processed fine, but nobody knows this code: its own card, not an error and not saved.
				Result = result.Value;
				SavedMessage = string.Empty;
				State = ExplainUiState.NoResult;
			}
			else if (result.IsSuccess)
			{
				Result = result.Value;
				SavedMessage = outcome.SavedToHistory
					? "Збережено в історію."
					: result.Value.IsDemo
						? "Демо-відповідь в історію не зберігається."
						: "Не вдалося зберегти в історію.";
				State = ExplainUiState.Success;
			}
			else
			{
				Result = null;
				ErrorMessage = result.Failure.Message;
				CanRetry = result.Failure.CanRetry;
				State = ExplainUiState.Error;
			}
		}
		catch (OperationCanceledException)
		{
			// The page was left mid-request. Put the screen back to what it showed before.
			Result = previous;
			State = previous is null ? ExplainUiState.Idle : ExplainUiState.Success;
		}
		catch (Exception)
		{
			Result = null;
			ErrorMessage = "Сталася неочікувана помилка. Спробуйте ще раз.";
			CanRetry = true;
			State = ExplainUiState.Error;
		}
	}

	void RefreshVehicle()
	{
		var profile = session.Profile;
		var parts = new[] { profile?.Make, profile?.Model, profile?.ModelYear?.ToString(CultureInfo.InvariantCulture) };
		VehicleText = string.Join(' ', parts.Where(static part => !string.IsNullOrWhiteSpace(part)));

		var count = CollectReadings().Count;
		ReadingsText = count > 0 ? $"Буде надіслано поточних показників: {count}" : string.Empty;
	}

	/// <summary>The latest successful value of every polled parameter, while the car is connected.</summary>
	List<LiveReadingSnapshot> CollectReadings()
	{
		if (session.State != ObdSessionState.Connected)
		{
			return [];
		}

		return session.LatestReadings.Values
			.Where(static reading => reading.IsSuccess)
			.Select(static reading => new LiveReadingSnapshot(reading.Definition.Name, reading.Value!.Value, reading.Definition.Unit))
			.Take(ExplainDtcUseCase.MaxReadings)
			.ToList();
	}

	/// <summary>Live values for the request, or null when there are none or the user switched them off.</summary>
	List<LiveReadingSnapshot>? BuildReadings()
	{
		if (!UseReadings)
		{
			return null;
		}

		var readings = CollectReadings();
		return readings.Count > 0 ? readings : null;
	}

	/// <summary>The car for the request, or null when it is unknown or the user switched it off.</summary>
	ExplanationVehicle? BuildVehicle()
	{
		var profile = session.Profile;
		return UseVehicle && HasVehicle && profile is not null
			? new ExplanationVehicle(profile.Make, profile.Model, profile.ModelYear)
			: null;
	}
}
