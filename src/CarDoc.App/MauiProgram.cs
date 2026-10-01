using CarDoc.Services;
using Microsoft.Extensions.Logging;

namespace CarDoc;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(static fonts =>
			{
				// The aliases are what Resources/Styles/Styles.xaml binds FontFamily to, so these
				// two strings and those setters have to stay in step. A monospaced face is not a
				// decoration here: hex frames, PID values and DTC codes all have to line up in a
				// column, and a proportional font makes 7E8 and 7EB look like different lengths.
				fonts.AddFont("JetBrainsMono-Regular.ttf", "JetBrainsMono");
				fonts.AddFont("JetBrainsMono-Bold.ttf", "JetBrainsMonoBold");
			});

		builder.Services.AddCarDocServices();
		builder.Services.AddCarDocViews();

#if DEBUG
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}
}
