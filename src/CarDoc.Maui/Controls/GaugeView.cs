namespace CarDoc.Controls;

/// <summary>
/// A round 270 degree gauge: a <see cref="GraphicsView"/> driven by <see cref="GaugeDrawable"/>.
/// </summary>
/// <remarks>
/// No third party chart library: the dial is drawn with Microsoft.Maui.Graphics, which is what lets
/// the whole thing follow the app's own palette and stay one file.
/// <para>
/// The needle INTERPOLATES towards each new reading over <see cref="needleTransitionMs"/> rather
/// than jumping, and the transition is driven by the value setter - it starts when a reading
/// arrives and stops ~150 ms later. Nothing here runs a repeating ticker: at roughly 56 ms per
/// ELM327 request a full dashboard cycle lands a few times a second, and a gauge that redrew at 60
/// Hz all the time would be claiming a refresh rate the adapter cannot deliver while burning
/// battery on a phone that is already sitting on a windscreen mount.
/// </para>
/// </remarks>
public sealed class GaugeView : GraphicsView
{
	/// <summary>How long the needle takes to travel to a newly arrived reading.</summary>
	const uint needleTransitionMs = 150u;

	/// <summary>A move smaller than this is not worth an animation; it is applied on the spot.</summary>
	const double negligibleMove = 0.0001d;

	const string needleAnimation = "CarDoc.GaugeNeedle";

	public static readonly BindableProperty ValueProperty = BindableProperty.Create(
		nameof(Value),
		typeof(double),
		typeof(GaugeView),
		0d,
		propertyChanged: OnValueChanged);

	public static readonly BindableProperty HasValueProperty = BindableProperty.Create(
		nameof(HasValue),
		typeof(bool),
		typeof(GaugeView),
		false,
		propertyChanged: OnDialChanged);

	public static readonly BindableProperty MinProperty = BindableProperty.Create(
		nameof(Min),
		typeof(double),
		typeof(GaugeView),
		0d,
		propertyChanged: OnDialChanged);

	public static readonly BindableProperty MaxProperty = BindableProperty.Create(
		nameof(Max),
		typeof(double),
		typeof(GaugeView),
		100d,
		propertyChanged: OnDialChanged);

	public static readonly BindableProperty WarningThresholdProperty = BindableProperty.Create(
		nameof(WarningThreshold),
		typeof(double?),
		typeof(GaugeView),
		null,
		propertyChanged: OnDialChanged);

	public static readonly BindableProperty CriticalThresholdProperty = BindableProperty.Create(
		nameof(CriticalThreshold),
		typeof(double?),
		typeof(GaugeView),
		null,
		propertyChanged: OnDialChanged);

	public static readonly BindableProperty UnitProperty = BindableProperty.Create(
		nameof(Unit),
		typeof(string),
		typeof(GaugeView),
		null,
		propertyChanged: OnDialChanged);

	public static readonly BindableProperty CaptionProperty = BindableProperty.Create(
		nameof(Caption),
		typeof(string),
		typeof(GaugeView),
		null,
		propertyChanged: OnDialChanged);

	readonly GaugeDrawable dial = new();

	/// <summary>False until the first value lands, so the needle does not sweep up on appearing.</summary>
	bool hasSettled;

	public GaugeView()
	{
		Drawable = dial;
		BackgroundColor = Colors.Transparent;
	}

	/// <summary>The measured value. Assigning it starts the needle's transition.</summary>
	public double Value
	{
		get => (double)GetValue(ValueProperty);
		set => SetValue(ValueProperty, value);
	}

	/// <summary>False until the parameter has answered once; the dial then prints a dash.</summary>
	public bool HasValue
	{
		get => (bool)GetValue(HasValueProperty);
		set => SetValue(HasValueProperty, value);
	}

	public double Min
	{
		get => (double)GetValue(MinProperty);
		set => SetValue(MinProperty, value);
	}

	public double Max
	{
		get => (double)GetValue(MaxProperty);
		set => SetValue(MaxProperty, value);
	}

	/// <summary>Comes from the parameter's own <c>PidDefinition</c>; null when it has none.</summary>
	public double? WarningThreshold
	{
		get => (double?)GetValue(WarningThresholdProperty);
		set => SetValue(WarningThresholdProperty, value);
	}

	/// <summary>Comes from the parameter's own <c>PidDefinition</c>; null when it has none.</summary>
	public double? CriticalThreshold
	{
		get => (double?)GetValue(CriticalThresholdProperty);
		set => SetValue(CriticalThresholdProperty, value);
	}

	public string? Unit
	{
		get => (string?)GetValue(UnitProperty);
		set => SetValue(UnitProperty, value);
	}

	public string? Caption
	{
		get => (string?)GetValue(CaptionProperty);
		set => SetValue(CaptionProperty, value);
	}

	static void OnValueChanged(BindableObject bindable, object oldValue, object newValue) =>
		((GaugeView)bindable).MoveNeedleTo((double)newValue);

	/// <summary>Everything except the value: a repaint, with no needle travel.</summary>
	static void OnDialChanged(BindableObject bindable, object oldValue, object newValue)
	{
		var view = (GaugeView)bindable;
		view.PushDialSettings();
		view.Invalidate();
	}

	void PushDialSettings()
	{
		dial.HasValue = HasValue;
		dial.Min = Min;
		dial.Max = Max;
		dial.WarningThreshold = WarningThreshold;
		dial.CriticalThreshold = CriticalThreshold;
		dial.Unit = Unit;
		dial.Caption = Caption;
	}

	void MoveNeedleTo(double target)
	{
		// Readings arrive on the polling loop's thread; a view model is expected to marshal before
		// it assigns, but animating off the main thread corrupts the animation manager outright, so
		// this guard is cheap insurance rather than a substitute for that marshalling.
		if (!MainThread.IsMainThread)
		{
			MainThread.BeginInvokeOnMainThread(() => MoveNeedleTo(target));
			return;
		}

		PushDialSettings();

		// The first value, a view with no handler yet and a value that is not a number all skip the
		// transition: there is either nothing to travel from, or no ticker to travel on.
		if (!hasSettled || Handler is null || double.IsNaN(target) || double.IsInfinity(target))
		{
			SettleAt(target);
			return;
		}

		var from = dial.DisplayValue;
		if (Math.Abs(target - from) < negligibleMove)
		{
			SettleAt(target);
			return;
		}

		this.AbortAnimation(needleAnimation);
		var travel = new Animation(
			value =>
			{
				dial.DisplayValue = value;
				Invalidate();
			},
			from,
			target);

		this.Animate(
			needleAnimation,
			travel,
			length: needleTransitionMs,
			easing: Easing.CubicOut,
			finished: (_, cancelled) =>
			{
				if (!cancelled)
				{
					SettleAt(target);
				}
			});
	}

	void SettleAt(double value)
	{
		this.AbortAnimation(needleAnimation);
		dial.DisplayValue = value;
		hasSettled = true;
		Invalidate();
	}
}