namespace CarDoc.ViewModels;

/// <summary>
/// The explain screen is in exactly one of these at any time. The XAML shows one block per state,
/// so "loading and an old error at once" cannot happen by construction.
/// </summary>
public enum ExplainUiState
{
	/// <summary>Nothing asked yet.</summary>
	Idle,

	/// <summary>A request is in flight; the explain button is disabled.</summary>
	Loading,

	/// <summary>An explanation is shown.</summary>
	Success,

	/// <summary>
	/// The request succeeded but the answer is "nobody knows what this code means" (lab 6). Not an
	/// error - nothing failed - and not a result either: shown on its own card with what to do next.
	/// </summary>
	NoResult,

	/// <summary>A categorised failure is shown, with retry when retrying can help.</summary>
	Error,
}
