using CarDoc.Core.Explanations;

namespace CarDoc.Services;

/// <summary>
/// Where the CarDoc AI backend lives, remembered between launches.
/// </summary>
/// <remarks>
/// The backend runs on the developer's laptop, so its address is a property of the network the
/// phone is on today, not of the build. The emulator reaches the host as 10.0.2.2; a physical phone
/// on the same Wi-Fi needs the laptop's LAN address, typed in on the explain screen.
/// </remarks>
public sealed class BackendSettings : IBackendEndpoint
{
	/// <summary>The host machine as seen from the Android emulator, on uvicorn's default port.</summary>
	public const string DefaultBaseUrl = "http://10.0.2.2:8000";

	const string preferenceKey = "backend_base_url";
	const string fakePreferenceKey = "explain_use_fake";

	/// <summary>The stored address, or <see cref="DefaultBaseUrl"/> on first launch.</summary>
	public string BaseUrl => Preferences.Default.Get(preferenceKey, DefaultBaseUrl);

	/// <inheritdoc />
	public Uri BaseUri => new(BaseUrl);

	/// <summary>
	/// Debug switch: canned demo answers instead of the backend. Off by default, and demo answers
	/// never reach the history.
	/// </summary>
	public bool UseFakeExplanations
	{
		get => Preferences.Default.Get(fakePreferenceKey, false);
		set => Preferences.Default.Set(fakePreferenceKey, value);
	}

	/// <summary>Stores <paramref name="value"/> when it is an absolute http(s) address.</summary>
	/// <returns>False, and nothing stored, for anything else.</returns>
	public bool TrySetBaseUrl(string? value)
	{
		if (!TryNormalize(value, out var normalized))
		{
			return false;
		}

		Preferences.Default.Set(preferenceKey, normalized);
		return true;
	}

	/// <summary>Trims, adds http:// when the scheme is missing and drops a trailing slash.</summary>
	public static bool TryNormalize(string? value, out string normalized)
	{
		normalized = string.Empty;
		if (string.IsNullOrWhiteSpace(value))
		{
			return false;
		}

		var text = value.Trim();
		if (!text.Contains("://", StringComparison.Ordinal))
		{
			text = "http://" + text;
		}

		if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
			|| (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
		{
			return false;
		}

		normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
		return true;
	}
}
