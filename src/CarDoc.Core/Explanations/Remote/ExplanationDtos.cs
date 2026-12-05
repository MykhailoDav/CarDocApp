using System.Text.Json.Serialization;

namespace CarDoc.Core.Explanations.Remote;

// The backend's JSON, and nothing else. Internal on purpose: no screen, view model or store may
// depend on these shapes. ExplanationMapper is the only way in or out.

/// <summary>Body of POST /api/v1/dtc/explain. Null vehicle and readings are left out of the JSON.</summary>
sealed record ExplainRequestDto(string Code, VehicleContextDto? Vehicle, List<ReadingDto>? Readings);

sealed record VehicleContextDto(string? Make, string? Model, int? Year);

sealed record ReadingDto(string Name, double Value, string Unit);

sealed record GroundingDto
{
	public bool CatalogMatch { get; init; }

	public string? CatalogTitle { get; init; }

	public int ReadingsUsed { get; init; }
}

/// <summary>Successful answer of POST /api/v1/dtc/explain.</summary>
sealed record ExplanationDto
{
	public string? RequestId { get; init; }

	public string? Code { get; init; }

	public string? System { get; init; }

	public bool ManufacturerSpecific { get; init; }

	/// <summary>"ok" or "insufficient_data"; absent in answers from before lab 6.</summary>
	public string? Status { get; init; }

	public string? Title { get; init; }

	public string? Severity { get; init; }

	public string? DriveAdvice { get; init; }

	public string? VehicleLabel { get; init; }

	public string? Summary { get; init; }

	public List<string>? PossibleCauses { get; init; }

	public List<string>? RecommendedActions { get; init; }

	public GroundingDto? Grounding { get; init; }

	public string? Model { get; init; }

	public int LatencyMs { get; init; }

	public string? Disclaimer { get; init; }
}

/// <summary>{"error": {"code", "message", "request_id"}}.</summary>
sealed record ErrorEnvelopeDto
{
	public ErrorDto? Error { get; init; }
}

sealed record ErrorDto
{
	public string? Code { get; init; }

	public string? Message { get; init; }

	public string? RequestId { get; init; }
}

/// <summary>Source-generated metadata, snake_case to match FastAPI, nulls not written.</summary>
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ExplainRequestDto))]
[JsonSerializable(typeof(ExplanationDto))]
[JsonSerializable(typeof(ErrorEnvelopeDto))]
sealed partial class ExplanationJsonContext : JsonSerializerContext
{
}
