using CarDoc.Core.Models;

namespace CarDoc.Core.Explanations.Remote;

/// <summary>
/// The only translation between the backend's JSON and <see cref="DtcExplanation"/>.
/// </summary>
/// <remarks>
/// Unknown enum strings are not guessed at: an answer with severity "extreme" is an answer the
/// app cannot show honestly, so <see cref="ToDomain"/> returns null and the repository reports
/// it as <see cref="ExplanationErrorKind.InvalidResponse"/>.
/// </remarks>
static class ExplanationMapper
{
	public static DtcExplanation? ToDomain(ExplanationDto? dto)
	{
		if (dto is null
			|| string.IsNullOrWhiteSpace(dto.Code)
			|| string.IsNullOrWhiteSpace(dto.Title)
			|| string.IsNullOrWhiteSpace(dto.Summary)
			|| ParseSeverity(dto.Severity) is not { } severity
			|| ParseDriveAdvice(dto.DriveAdvice) is not { } driveAdvice
			|| ParseSystem(dto.System) is not { } system)
		{
			return null;
		}

		return new DtcExplanation(
			dto.RequestId ?? string.Empty,
			dto.Code,
			system,
			dto.ManufacturerSpecific,
			dto.Title,
			severity,
			driveAdvice,
			string.IsNullOrWhiteSpace(dto.VehicleLabel) ? null : dto.VehicleLabel,
			dto.Summary,
			dto.PossibleCauses ?? [],
			dto.RecommendedActions ?? [],
			dto.Model ?? string.Empty,
			dto.LatencyMs,
			dto.Disclaimer ?? string.Empty);
	}

	public static ExplanationDto ToDto(DtcExplanation explanation)
	{
		ArgumentNullException.ThrowIfNull(explanation);

		return new ExplanationDto
		{
			RequestId = explanation.RequestId,
			Code = explanation.Code,
			System = FormatSystem(explanation.System),
			ManufacturerSpecific = explanation.IsManufacturerSpecific,
			Title = explanation.Title,
			Severity = explanation.Severity.ToString().ToLowerInvariant(),
			DriveAdvice = explanation.DriveAdvice.ToString().ToLowerInvariant(),
			VehicleLabel = explanation.VehicleLabel,
			Summary = explanation.Summary,
			PossibleCauses = [.. explanation.PossibleCauses],
			RecommendedActions = [.. explanation.RecommendedActions],
			Model = explanation.Model,
			LatencyMs = explanation.LatencyMs,
			Disclaimer = explanation.Disclaimer,
		};
	}

	public static VehicleContextDto? ToDto(ExplanationVehicle? vehicle) =>
		vehicle is null || vehicle.IsEmpty ? null : new VehicleContextDto(vehicle.Make, vehicle.Model, vehicle.Year);

	static ExplanationSeverity? ParseSeverity(string? value) => value switch
	{
		"low" => ExplanationSeverity.Low,
		"medium" => ExplanationSeverity.Medium,
		"high" => ExplanationSeverity.High,
		"critical" => ExplanationSeverity.Critical,
		_ => null,
	};

	static DriveAdvice? ParseDriveAdvice(string? value) => value switch
	{
		"ok" => DriveAdvice.Ok,
		"caution" => DriveAdvice.Caution,
		"stop" => DriveAdvice.Stop,
		_ => null,
	};

	static DtcSystem? ParseSystem(string? value) => value switch
	{
		"powertrain" => DtcSystem.Powertrain,
		"chassis" => DtcSystem.Chassis,
		"body" => DtcSystem.Body,
		"network" => DtcSystem.Network,
		_ => null,
	};

	static string FormatSystem(DtcSystem system) => system switch
	{
		DtcSystem.Chassis => "chassis",
		DtcSystem.Body => "body",
		DtcSystem.Network => "network",
		_ => "powertrain",
	};
}
