namespace CarDoc.Services;

/// <summary>
/// Shell navigation behind an interface, so view models can open a screen without holding a
/// reference to Shell or to a Page.
/// </summary>
public interface INavigationService
{
	/// <summary>Navigates to <paramref name="route"/>, handing <paramref name="parameters"/> to the target.</summary>
	Task GoToAsync(string route, IDictionary<string, object>? parameters);
}

/// <summary>The production implementation: a thin forward to <see cref="Shell.Current"/>.</summary>
sealed class ShellNavigationService : INavigationService
{
	public Task GoToAsync(string route, IDictionary<string, object>? parameters)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(route);

		var shell = Shell.Current
			?? throw new InvalidOperationException("Navigation was requested before the Shell existed.");

		return parameters is null ? shell.GoToAsync(route) : shell.GoToAsync(route, parameters);
	}
}
