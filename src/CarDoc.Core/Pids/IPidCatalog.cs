using System.Diagnostics.CodeAnalysis;

namespace CarDoc.Core.Pids;

/// <summary>
/// The static table of standard OBD-II parameters this app knows how to decode.
/// </summary>
/// <remarks>
/// The catalog says what CAN be decoded, never what a particular car supports - that answer comes
/// from the 01 00 / 01 20 / 01 40 support bitmaps at runtime and is then fed into
/// <see cref="Resolve"/>. The Espace, for example, supports neither 2F (fuel level) nor 42 (module
/// voltage) nor 5C (oil temperature) even though all three are in the catalog.
/// </remarks>
public interface IPidCatalog
{
	IReadOnlyList<PidDefinition> All { get; }

	bool TryGet(byte mode, byte pid, [MaybeNullWhen(false)] out PidDefinition definition);

	IReadOnlyList<PidDefinition> ForCategory(PidCategory category);

	/// <summary>
	/// Maps the mode 01 PID numbers reported by the car to the definitions we can decode, in catalog
	/// order. PIDs we have no formula for are skipped.
	/// </summary>
	IReadOnlyList<PidDefinition> Resolve(IEnumerable<byte> supportedPids);
}
