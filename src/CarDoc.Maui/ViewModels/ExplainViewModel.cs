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

	public ExplainViewModel(DtcExplainApiClient api, BackendSettings backendSettings)
	{
		ArgumentNullException.ThrowIfNull(api);
		ArgumentNullException.ThrowIfNull(backendSettings);

		this.api = api;
		this.backendSettings = backendSettings;

		Code = string.Empty;
		ErrorMessage = string.Empty;
		BackendUrl = backendSettings.BaseUrl;
		BackendUrlMessage = string.Empty;
	}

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
	public partial DtcExplanationDto? Result { get; set; }

	public bool HasResult => Result is not null;

	/// <summary>Nothing has been asked yet: the hint card is shown.</summary>
	public bool IsIdle => !IsLoading && !HasResult && !HasError;

	public string SeverityText => Result?.Severity switch
	{
		"low" => "Низька критичність",
		"medium" => "Середня критичність",
		"high" => "Висока критичність",
		"critical" => "Критично",
		_ => string.Empty,
	};

	public string DriveAdviceText => Result?.DriveAdvice switch
	{
		"ok" => "Можна їхати, але заплануйте перевірку.",
		"caution" => "Їдьте обережно і без навантажень до СТО.",
		"stop" => "Не продовжуйте рух, викличте допомогу.",
		_ => string.Empty,
	};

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
		Result = null;
		IsLoading = true;
		try
		{
			Result = await api.ExplainAsync(code, cancellationToken);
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
