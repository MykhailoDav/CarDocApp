using CarDoc.Core.Pids;

namespace CarDoc.Core.Models;

/// <summary>
/// The current state of one parameter on the dashboard: its definition plus the latest measurement.
/// </summary>
/// <remarks>
/// Deliberately an immutable record with NO INotifyPropertyChanged. Change notification is a UI
/// concern; a ViewModel wraps this type and replaces the whole instance when a new reading arrives,
/// which also keeps CarDoc.Core free of any MVVM or MAUI dependency.
/// </remarks>
public sealed record LiveParameter
{
	public required PidDefinition Definition { get; init; }

	/// <summary>The latest decoded value, or null while nothing has been read yet.</summary>
	public double? Value { get; init; }

	/// <summary>When <see cref="Value"/> was measured; used to grey out stale tiles.</summary>
	public DateTimeOffset UpdatedAt { get; init; }

	/// <summary>True while this parameter is part of the polling loop.</summary>
	public bool IsPolling { get; init; }

	/// <summary>Set when the last read failed; the previous <see cref="Value"/> is kept for context.</summary>
	public string? Error { get; init; }

	public string Name => Definition.Name;

	public string ShortName => Definition.ShortName;

	public string Unit => Definition.Unit;

	/// <summary>Thresholds come from the definition, never from the view.</summary>
	public ValueZone Zone => Value is { } value ? Definition.Evaluate(value) : ValueZone.Normal;

	public static LiveParameter FromReading(PidReading reading, bool isPolling, DateTimeOffset updatedAt) => new()
	{
		Definition = reading.Definition,
		Value = reading.Value,
		Error = reading.Error,
		IsPolling = isPolling,
		UpdatedAt = updatedAt,
	};
}
