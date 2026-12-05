using System.Globalization;
using CarDoc.Core.Explanations;

namespace CarDoc.ViewModels;

/// <summary>
/// The Ukrainian words for the explanation enums, in one place so the live answer, the history
/// list and the details screen can never describe the same severity differently.
/// </summary>
public static class ExplanationText
{
	public static string SeverityText(ExplanationSeverity? severity) => severity switch
	{
		ExplanationSeverity.Low => "Низька критичність",
		ExplanationSeverity.Medium => "Середня критичність",
		ExplanationSeverity.High => "Висока критичність",
		ExplanationSeverity.Critical => "Критично",
		_ => string.Empty,
	};

	public static string DriveAdviceText(DriveAdvice? advice) => advice switch
	{
		DriveAdvice.Ok => "Можна їхати, але заплануйте перевірку.",
		DriveAdvice.Caution => "Їдьте обережно і без навантажень до СТО.",
		DriveAdvice.Stop => "Не продовжуйте рух, викличте допомогу.",
		_ => string.Empty,
	};

	/// <summary>"Для: Renault Grand Espace 2010", or empty.</summary>
	public static string VehicleText(string? vehicleLabel) =>
		string.IsNullOrWhiteSpace(vehicleLabel) ? string.Empty : $"Для: {vehicleLabel}";

	/// <summary>What the answer was based on, in one line; empty for answers from before lab 6.</summary>
	public static string GroundingText(ExplanationGrounding? grounding)
	{
		if (grounding is null)
		{
			return string.Empty;
		}

		var catalog = grounding.CatalogMatch
			? $"Звірено з довідником CarDoc: «{grounding.CatalogTitle}»"
			: "Коду немає в довіднику CarDoc, пояснення тільки від AI";

		return grounding.ReadingsUsed > 0
			? $"{catalog} · враховано показників: {grounding.ReadingsUsed}"
			: catalog;
	}

	/// <summary>Local date and time, e.g. "05.12.2026 16:42".</summary>
	public static string Timestamp(DateTimeOffset value) =>
		value.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
}
