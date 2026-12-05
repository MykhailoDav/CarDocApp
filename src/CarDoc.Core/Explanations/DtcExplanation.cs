using CarDoc.Core.Models;

namespace CarDoc.Core.Explanations;

/// <summary>How serious a fault is, in the AI's assessment. Not a probability of anything.</summary>
public enum ExplanationSeverity
{
	Low,
	Medium,
	High,
	Critical,
}

/// <summary>Whether the answer can be acted on (lab 6).</summary>
public enum ExplanationStatus
{
	/// <summary>The meaning of the code is known: from the catalog or from the model.</summary>
	Ok,

	/// <summary>
	/// The backend processed the request but nobody knows what this code means (typically a
	/// manufacturer code with no make). A successful answer, NOT a usable result: shown as such and
	/// never stored in the history.
	/// </summary>
	InsufficientData,
}

/// <summary>What the answer was based on, as the backend reports it (lab 6).</summary>
/// <param name="CatalogMatch">The code was found in the CarDoc trouble code reference and given to the model.</param>
/// <param name="CatalogTitle">The reference description, when there was one.</param>
/// <param name="ReadingsUsed">How many live engine values were sent along.</param>
public sealed record ExplanationGrounding(bool CatalogMatch, string? CatalogTitle, int ReadingsUsed);

/// <summary>One live engine value at the moment of the request, e.g. coolant temperature 62 °C.</summary>
public sealed record LiveReadingSnapshot(string Name, double Value, string Unit);

/// <summary>Whether the driver may carry on.</summary>
public enum DriveAdvice
{
	/// <summary>Safe to drive; plan a check.</summary>
	Ok,

	/// <summary>Drive gently to a workshop.</summary>
	Caution,

	/// <summary>Do not continue.</summary>
	Stop,
}

/// <summary>
/// A plain-language explanation of one trouble code. The domain model the screens work with -
/// deliberately NOT the backend's JSON shape, which stays inside the Remote repository.
/// </summary>
/// <param name="RequestId">Backend request id, for matching a screenshot to a log line.</param>
/// <param name="Code">Normalised code, e.g. "P0401".</param>
/// <param name="System">Powertrain, chassis, body or network.</param>
/// <param name="IsManufacturerSpecific">Second digit 1 or 3: only the make knows the exact meaning.</param>
/// <param name="Title">Short name of the fault.</param>
/// <param name="Severity">The AI's assessment.</param>
/// <param name="DriveAdvice">Whether the driver may carry on.</param>
/// <param name="VehicleLabel">The car the answer was given for, when one was sent.</param>
/// <param name="Summary">Two to four sentences for a non-mechanic.</param>
/// <param name="PossibleCauses">Up to five.</param>
/// <param name="RecommendedActions">Up to five.</param>
/// <param name="Model">Which model answered; <see cref="FakeDtcExplanationRepository.ModelName"/> for demo answers.</param>
/// <param name="LatencyMs">Backend processing time.</param>
/// <param name="Disclaimer">Shown under every answer.</param>
/// <param name="Status">Usable answer or "nobody knows this code" (lab 6). Older answers are Ok.</param>
/// <param name="Grounding">What the answer was based on (lab 6); null for answers stored before it.</param>
public sealed record DtcExplanation(
	string RequestId,
	string Code,
	DtcSystem System,
	bool IsManufacturerSpecific,
	string Title,
	ExplanationSeverity Severity,
	DriveAdvice DriveAdvice,
	string? VehicleLabel,
	string Summary,
	IReadOnlyList<string> PossibleCauses,
	IReadOnlyList<string> RecommendedActions,
	string Model,
	int LatencyMs,
	string Disclaimer,
	ExplanationStatus Status = ExplanationStatus.Ok,
	ExplanationGrounding? Grounding = null)
{
	/// <summary>True for canned answers from the fake repository. Those never go into the history.</summary>
	public bool IsDemo => string.Equals(Model, FakeDtcExplanationRepository.ModelName, StringComparison.Ordinal);
}

/// <summary>What the app knows about the car; every field may be missing.</summary>
public sealed record ExplanationVehicle(string? Make, string? Model, int? Year)
{
	public bool IsEmpty => string.IsNullOrWhiteSpace(Make) && string.IsNullOrWhiteSpace(Model) && Year is null;
}

/// <summary>One explain request: the code, the car when it is wanted, live values when connected.</summary>
public sealed record ExplanationQuery(
	string Code,
	ExplanationVehicle? Vehicle,
	IReadOnlyList<LiveReadingSnapshot>? Readings = null);
