using System.Globalization;

namespace CarDoc.ViewModels;

/// <summary>
/// The Ukrainian words for the backend's enum values, in one place so the live answer, the
/// history list and the details screen can never describe the same severity differently.
/// </summary>
public static class ExplanationText
{
	public static string Severity(string? severity) => severity switch
	{
		"low" => "Низька критичність",
		"medium" => "Середня критичність",
		"high" => "Висока критичність",
		"critical" => "Критично",
		_ => string.Empty,
	};

	public static string DriveAdvice(string? driveAdvice) => driveAdvice switch
	{
		"ok" => "Можна їхати, але заплануйте перевірку.",
		"caution" => "Їдьте обережно і без навантажень до СТО.",
		"stop" => "Не продовжуйте рух, викличте допомогу.",
		_ => string.Empty,
	};

	/// <summary>Local date and time, e.g. "05.12.2026 16:42".</summary>
	public static string Timestamp(DateTimeOffset value) =>
		value.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
}
