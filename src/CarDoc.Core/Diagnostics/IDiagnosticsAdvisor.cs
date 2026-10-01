using CarDoc.Core.Models;
using CarDoc.Core.Pids;

namespace CarDoc.Core.Diagnostics;

/// <summary>
/// Turns a snapshot of the car - its identity, its trouble codes and its live values - into a plain
/// language explanation for the driver.
/// </summary>
/// <remarks>
/// THERE IS NO IMPLEMENTATION OF THIS INTERFACE IN THIS PROJECT, and that is intentional. It is
/// declared now as the seam for a later LLM-backed stage, so that adding one is a DI registration
/// and nothing else: ViewModels can already depend on an optional IDiagnosticsAdvisor and hide the
/// feature while it resolves to null. Nothing in the app may assume it exists.
/// </remarks>
public interface IDiagnosticsAdvisor
{
	/// <param name="vehicle">Who the car is, as far as we could identify it.</param>
	/// <param name="codes">Stored, pending and permanent codes read from it.</param>
	/// <param name="snapshot">The live values at the moment the explanation was asked for.</param>
	Task<string> ExplainAsync(
		Vehicle vehicle,
		IReadOnlyList<DtcRecord> codes,
		IReadOnlyList<PidReading> snapshot,
		CancellationToken cancellationToken);
}
