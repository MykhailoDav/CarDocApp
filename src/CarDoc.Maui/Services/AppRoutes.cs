namespace CarDoc.Services;

/// <summary>
/// Routes of the pages that are pushed rather than shown as tabs. Registered once in
/// <see cref="AppShell"/>; view models only ever refer to them through these names.
/// </summary>
public static class AppRoutes
{
	/// <summary>
	/// The AI explanation screen. A relative push, unlike the connection screen: it is a transient
	/// page, so every push gets its own instance and two tabs can never share one.
	/// </summary>
	public const string Explain = "explain";

	/// <summary>The saved AI explanations, newest first.</summary>
	public const string ExplainHistory = "explain-history";

	/// <summary>One saved explanation; takes ?id=.</summary>
	public const string ExplainHistoryDetail = "explain-history-detail";
}
