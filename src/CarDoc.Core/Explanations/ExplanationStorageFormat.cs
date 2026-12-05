using System.Text.Json;
using CarDoc.Core.Explanations.Remote;

namespace CarDoc.Core.Explanations;

/// <summary>
/// How an explanation is written into local storage.
/// </summary>
/// <remarks>
/// The stored text is the backend's own documented JSON shape (docs/kb/api-contract.md). That
/// keeps rows written by the lab 4 version, which stored the raw response, readable after the
/// refactoring, and it means the store itself never sees a DTO type: it gets a string.
/// </remarks>
public static class ExplanationStorageFormat
{
	public static string Serialize(DtcExplanation explanation) =>
		JsonSerializer.Serialize(ExplanationMapper.ToDto(explanation), ExplanationJsonContext.Default.ExplanationDto);

	/// <summary>Null for text that is not a complete, valid explanation.</summary>
	public static DtcExplanation? Deserialize(string? json)
	{
		if (string.IsNullOrWhiteSpace(json))
		{
			return null;
		}

		try
		{
			return ExplanationMapper.ToDomain(JsonSerializer.Deserialize(json, ExplanationJsonContext.Default.ExplanationDto));
		}
		catch (JsonException)
		{
			return null;
		}
	}
}
