using System.Globalization;
using GraphicsFont = Microsoft.Maui.Graphics.Font;
using HorizontalAlignment = Microsoft.Maui.Graphics.HorizontalAlignment;
using VerticalAlignment = Microsoft.Maui.Graphics.VerticalAlignment;

namespace CarDoc.Controls;

/// <summary>
/// Paints one round gauge: a 270 degree track, a value arc, tick marks, a needle and the number.
/// </summary>
/// <remarks>
/// Deliberately a plain <see cref="IDrawable"/> with plain properties and no bindings of its own:
/// <see cref="GaugeView"/> owns every bindable property, owns the needle animation and pushes the
/// interpolated value in here through <see cref="DisplayValue"/>. Keeping the painter dumb is what
/// makes it cheap to call - <c>Draw</c> runs on every animation frame for ~150 ms after each new
/// reading, and nothing in here allocates beyond the formatted number.
/// No third party chart library is involved; this is Microsoft.Maui.Graphics and trigonometry.
/// </remarks>
sealed class GaugeDrawable : IDrawable
{
	/// <summary>Where the sweep starts, in the canvas' maths convention: 0 is 3 o'clock, CCW positive.</summary>
	/// <remarks>225 degrees is the lower left; sweeping 270 degrees clockwise ends at -45, the lower
	/// right, which leaves the customary gap at the bottom of the dial.</remarks>
	const float sweepStartAngle = 225f;

	const float sweepDegrees = 270f;

	/// <summary>How much of the dial the arc itself takes, as a fraction of the gauge diameter.</summary>
	const float arcThicknessRatio = 0.085f;

	const float minimumArcThickness = 5f;

	/// <summary>Breathing room so the round cap of the arc is not clipped by the view bounds.</summary>
	const float edgePadding = 3f;

	/// <summary>Major ticks, including both ends of the sweep.</summary>
	const int tickCount = 9;

	/// <summary>
	/// How far below the warning threshold the arc starts fading from Accent towards Warning.
	/// </summary>
	/// <remarks>
	/// Purely a visual ramp, expressed as a fraction of the span between <see cref="Min"/> and the
	/// warning threshold - it is NOT an alarm level. Every real threshold comes from
	/// <c>PidDefinition</c> and is handed in through <see cref="WarningThreshold"/> and
	/// <see cref="CriticalThreshold"/>; this constant only decides where the colour starts moving so
	/// the arc does not snap from green to amber in one frame.
	/// </remarks>
	const double approachBand = 0.25d;

	/// <summary>Shown instead of a number before the first reading of a parameter arrives.</summary>
	const string noValuePlaceholder = "—";

	static readonly GraphicsFont numberFont = new("JetBrainsMonoBold");
	static readonly GraphicsFont labelFont = GraphicsFont.Default;

	/// <summary>The value actually painted; <see cref="GaugeView"/> interpolates it towards the target.</summary>
	public double DisplayValue { get; set; }

	/// <summary>False until a reading has been decoded, so the dial can say "no number yet" honestly.</summary>
	public bool HasValue { get; set; }

	public double Min { get; set; }

	public double Max { get; set; } = 100d;

	/// <summary>From the parameter's own definition; null when the parameter has no warning level.</summary>
	public double? WarningThreshold { get; set; }

	/// <summary>From the parameter's own definition; null when the parameter has no critical level.</summary>
	public double? CriticalThreshold { get; set; }

	public string? Unit { get; set; }

	public string? Caption { get; set; }

	// Filled in by GaugeView from Resources/Styles/Colors.xaml, which stays the single source of the
	// palette. The defaults here are only what an unparented drawable would use.
	public Color TrackColor { get; set; } = GaugePalette.Stroke;

	public Color AccentColor { get; set; } = GaugePalette.Accent;

	public Color WarningColor { get; set; } = GaugePalette.Warning;

	public Color CriticalColor { get; set; } = GaugePalette.Critical;

	public Color WarningTickColor { get; set; } = GaugePalette.WarningDim;

	public Color CriticalTickColor { get; set; } = GaugePalette.CriticalDim;

	public Color TextColor { get; set; } = GaugePalette.TextPrimary;

	public Color MutedColor { get; set; } = GaugePalette.TextMuted;

	public Color HubColor { get; set; } = GaugePalette.SurfaceAlt;

	public void Draw(ICanvas canvas, RectF dirtyRect)
	{
		ArgumentNullException.ThrowIfNull(canvas);

		var size = Math.Min(dirtyRect.Width, dirtyRect.Height);
		if (size <= 0f)
		{
			return;
		}

		var arcThickness = Math.Max(minimumArcThickness, size * arcThicknessRatio);
		var radius = (size / 2f) - (arcThickness / 2f) - edgePadding;
		if (radius <= 1f)
		{
			return;
		}

		var centerX = dirtyRect.Center.X;
		var centerY = dirtyRect.Center.Y;
		var box = new RectF(centerX - radius, centerY - radius, radius * 2f, radius * 2f);
		var fraction = Fraction(DisplayValue);

		DrawTrack(canvas, box, arcThickness);
		DrawValueArc(canvas, box, arcThickness, fraction);
		DrawTicks(canvas, centerX, centerY, radius, arcThickness);
		DrawNeedle(canvas, centerX, centerY, radius, arcThickness, fraction);
		DrawReadout(canvas, centerX, centerY, radius);
	}

	/// <summary>Linear interpolation between two palette colours, component by component.</summary>
	static Color Blend(Color from, Color to, double amount)
	{
		var t = (float)Math.Clamp(amount, 0d, 1d);
		return new Color(
			from.Red + ((to.Red - from.Red) * t),
			from.Green + ((to.Green - from.Green) * t),
			from.Blue + ((to.Blue - from.Blue) * t),
			from.Alpha + ((to.Alpha - from.Alpha) * t));
	}

	/// <summary>Angle, in the canvas' maths convention, for a position along the sweep.</summary>
	static float AngleAt(double fraction) => sweepStartAngle - (float)(sweepDegrees * fraction);

	static PointF PointOn(float centerX, float centerY, float radius, float angleDegrees)
	{
		var radians = angleDegrees * Math.PI / 180d;

		// Screen Y grows downwards, so the sine term is subtracted rather than added.
		return new PointF(
			centerX + (float)(radius * Math.Cos(radians)),
			centerY - (float)(radius * Math.Sin(radians)));
	}

	void DrawTrack(ICanvas canvas, RectF box, float arcThickness)
	{
		canvas.StrokeLineCap = LineCap.Round;
		canvas.StrokeSize = arcThickness;
		canvas.StrokeColor = TrackColor;
		canvas.DrawArc(box, sweepStartAngle, sweepStartAngle - sweepDegrees, clockwise: true, closed: false);
	}

	void DrawValueArc(ICanvas canvas, RectF box, float arcThickness, double fraction)
	{
		// A zero length arc with a round cap would still paint a dot, which reads as "a tiny value"
		// when the truth is "nothing yet".
		if (!HasValue || fraction <= 0.002d)
		{
			return;
		}

		canvas.StrokeLineCap = LineCap.Round;
		canvas.StrokeSize = arcThickness;
		canvas.StrokeColor = ValueArcColor();
		canvas.DrawArc(box, sweepStartAngle, AngleAt(fraction), clockwise: true, closed: false);
	}

	void DrawTicks(ICanvas canvas, float centerX, float centerY, float radius, float arcThickness)
	{
		var outer = radius - (arcThickness / 2f) - (radius * 0.06f);
		var inner = outer - (radius * 0.09f);
		if (inner <= 0f)
		{
			return;
		}

		canvas.StrokeLineCap = LineCap.Butt;
		canvas.StrokeSize = Math.Max(1f, radius * 0.018f);

		for (var index = 0; index < tickCount; index++)
		{
			var fraction = index / (double)(tickCount - 1);
			var angle = AngleAt(fraction);
			var valueAtTick = Min + ((Max - Min) * fraction);

			canvas.StrokeColor = TickColor(valueAtTick);
			canvas.DrawLine(
				PointOn(centerX, centerY, inner, angle),
				PointOn(centerX, centerY, outer, angle));
		}
	}

	void DrawNeedle(ICanvas canvas, float centerX, float centerY, float radius, float arcThickness, double fraction)
	{
		var angle = AngleAt(fraction);
		var tip = radius - (arcThickness / 2f) - (radius * 0.18f);
		var tail = radius * 0.13f;
		var hub = radius * 0.085f;

		canvas.StrokeLineCap = LineCap.Round;
		canvas.StrokeSize = Math.Max(2f, radius * 0.032f);
		canvas.StrokeColor = HasValue ? TextColor : MutedColor;
		canvas.DrawLine(
			PointOn(centerX, centerY, -tail, angle),
			PointOn(centerX, centerY, tip, angle));

		canvas.FillColor = HubColor;
		canvas.FillCircle(centerX, centerY, hub);
		canvas.StrokeSize = 1f;
		canvas.StrokeColor = TrackColor;
		canvas.DrawCircle(centerX, centerY, hub);
	}

	void DrawReadout(ICanvas canvas, float centerX, float centerY, float radius)
	{
		var width = radius * 1.7f;
		var left = centerX - (width / 2f);

		if (!string.IsNullOrEmpty(Caption))
		{
			var captionSize = Math.Max(9f, radius * 0.155f);
			canvas.Font = labelFont;
			canvas.FontSize = captionSize;
			canvas.FontColor = MutedColor;
			canvas.DrawString(
				Caption,
				left,
				centerY - (radius * 0.58f),
				width,
				captionSize * 1.4f,
				HorizontalAlignment.Center,
				VerticalAlignment.Center);
		}

		var numberSize = Math.Max(14f, radius * 0.44f);
		canvas.Font = numberFont;
		canvas.FontSize = numberSize;
		canvas.FontColor = HasValue ? TextColor : MutedColor;
		canvas.DrawString(
			FormattedValue(),
			left,
			centerY - (numberSize * 0.5f) + (radius * 0.04f),
			width,
			numberSize * 1.1f,
			HorizontalAlignment.Center,
			VerticalAlignment.Center);

		if (!string.IsNullOrEmpty(Unit))
		{
			var unitSize = Math.Max(9f, radius * 0.17f);
			canvas.Font = labelFont;
			canvas.FontSize = unitSize;
			canvas.FontColor = MutedColor;
			canvas.DrawString(
				Unit,
				left,
				centerY + (radius * 0.34f),
				width,
				unitSize * 1.4f,
				HorizontalAlignment.Center,
				VerticalAlignment.Center);
		}
	}

	/// <summary>Position of a value along the sweep, clamped to the dial's own ends.</summary>
	double Fraction(double value)
	{
		var span = Max - Min;
		return span > 0d ? Math.Clamp((value - Min) / span, 0d, 1d) : 0d;
	}

	/// <summary>
	/// Accent well below the alarms, shading towards Warning and then Critical as the redline nears.
	/// </summary>
	Color ValueArcColor()
	{
		var value = DisplayValue;

		if (CriticalThreshold is { } critical && value >= critical)
		{
			return CriticalColor;
		}

		if (WarningThreshold is not { } warning)
		{
			// Speed, for instance, has no thresholds at all: driving fast is not a fault.
			return AccentColor;
		}

		if (value >= warning)
		{
			return CriticalThreshold is { } ceiling && ceiling > warning
				? Blend(WarningColor, CriticalColor, (value - warning) / (ceiling - warning))
				: WarningColor;
		}

		var band = (warning - Min) * approachBand;
		if (band <= 0d)
		{
			return AccentColor;
		}

		var approach = (value - (warning - band)) / band;
		return approach > 0d ? Blend(AccentColor, WarningColor, approach) : AccentColor;
	}

	Color TickColor(double valueAtTick)
	{
		if (CriticalThreshold is { } critical && valueAtTick >= critical)
		{
			return CriticalTickColor;
		}

		return WarningThreshold is { } warning && valueAtTick >= warning ? WarningTickColor : TrackColor;
	}

	/// <summary>
	/// The big number, or an explicit dash while the parameter has never answered.
	/// </summary>
	/// <remarks>
	/// The decimal count comes from the dial's own span rather than from the current value, so the
	/// digit count never changes underneath a monospaced readout: a number whose length flickers is
	/// exactly what JetBrains Mono was chosen to prevent.
	/// </remarks>
	string FormattedValue()
	{
		if (!HasValue)
		{
			return noValuePlaceholder;
		}

		var format = (Max - Min) switch
		{
			>= 100d => "0",
			>= 10d => "0.0",
			_ => "0.00",
		};

		return DisplayValue.ToString(format, CultureInfo.InvariantCulture);
	}
}

/// <summary>
/// The handful of palette entries the gauge paints with, resolved from the app's resources.
/// </summary>
/// <remarks>
/// <c>Resources/Styles/Colors.xaml</c> is the single source of the palette; a canvas cannot use
/// <c>StaticResource</c>, so the keys are looked up once here instead. The literal fallbacks are the
/// same values as that file and exist only so a gauge is never invisible in a host where
/// <see cref="Application.Current"/> is not up yet - they are not a second palette to edit.
/// </remarks>
static class GaugePalette
{
	public static Color Stroke { get; } = Resolve("Stroke", "#2A333D");

	public static Color SurfaceAlt { get; } = Resolve("SurfaceAlt", "#1E252D");

	public static Color TextPrimary { get; } = Resolve("TextPrimary", "#E8EDF2");

	public static Color TextMuted { get; } = Resolve("TextMuted", "#8A97A5");

	public static Color Accent { get; } = Resolve("Accent", "#38E07B");

	public static Color Warning { get; } = Resolve("Warning", "#F5B942");

	public static Color Critical { get; } = Resolve("Critical", "#FF5D5D");

	public static Color WarningDim { get; } = Resolve("WarningDim", "#7A5C1F");

	public static Color CriticalDim { get; } = Resolve("CriticalDim", "#7A2D2D");

	static Color Resolve(string key, string fallback)
	{
		// TryGetValue walks the merged dictionaries, which is where Colors.xaml lands.
		if (Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color color)
		{
			return color;
		}

		return Color.FromArgb(fallback);
	}
}