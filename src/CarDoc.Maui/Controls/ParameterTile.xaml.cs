using CarDoc.Core.Pids;

namespace CarDoc.Controls;

/// <summary>
/// One small readout on the dashboard: a caption, a big monospaced number, a unit and a border
/// whose colour follows the value's zone.
/// </summary>
/// <remarks>
/// The tile compares nothing and decodes nothing. <see cref="Zone"/> arrives already decided by
/// <c>PidDefinition.Evaluate</c> in the view model, so the alarm levels stay in the catalog where
/// the rest of the app reads them and a redline is never written twice.
/// <see cref="IsAvailable"/> is the other half of the contract: a parameter this car does not have
/// is rendered with an explicit <see cref="Reason"/> instead of an empty number, because a blank
/// tile and a broken app look identical to the driver.
/// </remarks>
public partial class ParameterTile : ContentView
{
	public static readonly BindableProperty CaptionProperty = BindableProperty.Create(
		nameof(Caption),
		typeof(string),
		typeof(ParameterTile),
		string.Empty);

	/// <summary>The number, already formatted by the view model. A dash means "not read yet".</summary>
	public static readonly BindableProperty ValueProperty = BindableProperty.Create(
		nameof(Value),
		typeof(string),
		typeof(ParameterTile),
		string.Empty);

	public static readonly BindableProperty UnitProperty = BindableProperty.Create(
		nameof(Unit),
		typeof(string),
		typeof(ParameterTile),
		string.Empty);

	public static readonly BindableProperty ZoneProperty = BindableProperty.Create(
		nameof(Zone),
		typeof(ValueZone),
		typeof(ParameterTile),
		ValueZone.Normal);

	public static readonly BindableProperty IsAvailableProperty = BindableProperty.Create(
		nameof(IsAvailable),
		typeof(bool),
		typeof(ParameterTile),
		true,
		propertyChanged: OnAvailabilityChanged);

	public static readonly BindableProperty ReasonProperty = BindableProperty.Create(
		nameof(Reason),
		typeof(string),
		typeof(ParameterTile),
		null,
		propertyChanged: OnAvailabilityChanged);

	public static readonly BindableProperty NoteProperty = BindableProperty.Create(
		nameof(Note),
		typeof(string),
		typeof(ParameterTile),
		null,
		propertyChanged: OnNoteChanged);

	public ParameterTile()
	{
		InitializeComponent();

		// The markup binds to the control's own bindable properties rather than to the item the
		// page handed the tile, so the tile works unchanged inside any DataTemplate.
		tileRoot.BindingContext = this;
	}

	public string Caption
	{
		get => (string)GetValue(CaptionProperty);
		set => SetValue(CaptionProperty, value);
	}

	public string Value
	{
		get => (string)GetValue(ValueProperty);
		set => SetValue(ValueProperty, value);
	}

	public string Unit
	{
		get => (string)GetValue(UnitProperty);
		set => SetValue(UnitProperty, value);
	}

	/// <summary>Decided by <c>PidDefinition.Evaluate</c> upstream; the tile only paints it.</summary>
	public ValueZone Zone
	{
		get => (ValueZone)GetValue(ZoneProperty);
		set => SetValue(ZoneProperty, value);
	}

	/// <summary>False for a parameter this car does not have. <see cref="Reason"/> then says why.</summary>
	public bool IsAvailable
	{
		get => (bool)GetValue(IsAvailableProperty);
		set => SetValue(IsAvailableProperty, value);
	}

	/// <summary>Why there is no number, e.g. "недоступно на цьому авто".</summary>
	public string? Reason
	{
		get => (string?)GetValue(ReasonProperty);
		set => SetValue(ReasonProperty, value);
	}

	/// <summary>Small print under the number, e.g. that the value was calculated rather than read.</summary>
	public string? Note
	{
		get => (string?)GetValue(NoteProperty);
		set => SetValue(NoteProperty, value);
	}

	/// <summary>True when the tile has a reason to show in place of the number.</summary>
	public bool HasReason => !IsAvailable && !string.IsNullOrWhiteSpace(Reason);

	public bool HasNote => !string.IsNullOrWhiteSpace(Note);

	static void OnAvailabilityChanged(BindableObject bindable, object oldValue, object newValue) =>
		((ParameterTile)bindable).OnPropertyChanged(nameof(HasReason));

	static void OnNoteChanged(BindableObject bindable, object oldValue, object newValue) =>
		((ParameterTile)bindable).OnPropertyChanged(nameof(HasNote));
}