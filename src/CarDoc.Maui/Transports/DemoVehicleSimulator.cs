using System.Diagnostics;

namespace CarDoc.Transports;

/// <summary>
/// One coherent snapshot of the simulated car: every field belongs to the SAME instant, so the
/// dashboard can never show 3000 rpm next to 0 km/h.
/// </summary>
/// <param name="EngineRunning">False during the "ignition on, engine not started" phase.</param>
/// <param name="Gear">1..6, or 0 when the engine is not running. Only used for the demo label.</param>
/// <param name="Rpm">Engine speed. Never below idle while running.</param>
/// <param name="SpeedKmh">Road speed, derived from the drive cycle.</param>
/// <param name="EngineLoadPercent">Calculated load, PID 04.</param>
/// <param name="ThrottlePercent">Throttle/pedal position, PID 11.</param>
/// <param name="CoolantC">Coolant temperature, PID 05.</param>
/// <param name="IntakeAirC">Intake air temperature, PID 0F.</param>
/// <param name="MafGramsPerSecond">Mass air flow, PID 10.</param>
/// <param name="IntakeManifoldKpa">Absolute manifold pressure, PID 0B.</param>
/// <param name="FuelRailGaugeKpa">Common rail pressure, PID 23. A diesel runs 250..1600 bar.</param>
/// <param name="BatteryVolts">What the ADAPTER would measure on its own supply pin (ATRV).</param>
/// <param name="WarmUpsSinceCodesCleared">PID 30.</param>
/// <param name="DistanceSinceCodesClearedKm">PID 31.</param>
public sealed record DemoVehicleSample(
	bool EngineRunning,
	int Gear,
	double Rpm,
	double SpeedKmh,
	double EngineLoadPercent,
	double ThrottlePercent,
	double CoolantC,
	double IntakeAirC,
	double MafGramsPerSecond,
	double IntakeManifoldKpa,
	double FuelRailGaugeKpa,
	double BatteryVolts,
	int WarmUpsSinceCodesCleared,
	int DistanceSinceCodesClearedKm);

/// <summary>
/// The physics behind the demo transport: it turns elapsed time into values that behave like a warm
/// blooded Renault 2.0 dCi instead of like a random number generator.
/// </summary>
/// <remarks>
/// Three rules shape everything in here.
/// <para>
/// First, the clock is MONOTONIC. <see cref="Stopwatch"/>, never DateTime.Now: a wall clock that
/// jumps (NTP, the user changing the time zone, an emulator resuming from a snapshot) would make the
/// coolant curve run backwards, and the dashboard's measured refresh rate is computed from the same
/// kind of monotonic timing on the real path.
/// </para>
/// <para>
/// Second, almost every value is a PURE FUNCTION of the elapsed time rather than an accumulator.
/// Nothing therefore depends on how often the UI happens to poll: reading the coolant at 1 Hz and at
/// 10 Hz gives the same curve, and a demo replayed tomorrow looks exactly like the one recorded in a
/// report today. The single exception is the trip odometer, which really is an integral - and even
/// that is integrated over a FIXED step from t = 0, so it stays a function of time alone.
/// </para>
/// <para>
/// Third, the noise is seeded. A tiny amount of jitter is what makes a tacho look alive, but an
/// unseeded <see cref="Random"/> would make every screenshot different; <see cref="Restart"/> reseeds
/// from <see cref="DefaultRandomSeed"/> so each demo session repeats the previous one exactly.
/// </para>
/// <para>
/// The numbers themselves come from the bench car - a 2010 Grand Espace IV 2.0 dCi. A diesel is
/// unthrottled, which is why its idle MAF (~15 g/s) is far higher than a petrol engine's and why its
/// manifold pressure sits at atmospheric instead of in vacuum. Getting that wrong is the usual way a
/// "realistic" simulator ends up looking obviously fake to anyone who has watched a real dCi.
/// </para>
/// </remarks>
public sealed class DemoVehicleSimulator
{
	/// <summary>Seed for the sensor jitter. A constant, so the demo is reproducible.</summary>
	public const int DefaultRandomSeed = 20100927;

	/// <summary>
	/// How long the "ignition on, engine not started" phase lasts.
	/// </summary>
	/// <remarks>
	/// It exists so that ATRV really does report a resting battery (~12.3 V) before the alternator
	/// takes over (~14.1 V). The ELM327 handshake fits comfortably inside this window, so the
	/// connection screen shows the honest resting voltage and the dashboard, which opens afterwards,
	/// shows the charging one.
	/// </remarks>
	const double engineStartSeconds = 2.5;

	/// <summary>The drive cycle repeats every three minutes: idle, accelerate, cruise, slow down.</summary>
	const double driveCycleSeconds = 180.0;

	const double ambientC = 22.0;

	/// <summary>Where the thermostat holds the coolant once the engine is warm.</summary>
	const double coolantTargetC = 90.0;

	/// <summary>
	/// Time constant of the warm-up curve: the coolant reaches ~93 % of the target in two minutes,
	/// which is what a real dCi does on a mild day.
	/// </summary>
	const double coolantTimeConstantSeconds = 40.0;

	/// <summary>Period of the thermostat oscillation once it is open.</summary>
	const double thermostatPeriodSeconds = 48.0;

	const double thermostatAmplitudeC = 1.6;

	/// <summary>Coolant temperature above which the ECU counts the trip as a warm-up (PID 30).</summary>
	const double warmUpThresholdC = 70.0;

	const double idleRpm = 800.0;

	/// <summary>Below this the clutch is in and the engine is simply idling.</summary>
	const double rollingSpeedKmh = 2.0;

	/// <summary>Battery with the engine off - a healthy, rested 12 V battery.</summary>
	const double restVolts = 12.3;

	/// <summary>Regulated alternator output with the engine running.</summary>
	const double chargingVolts = 14.1;

	const double displacementLiters = 1.995;

	/// <summary>Air density at 20 °C and 1013 hPa, g/L. Turns swept volume into mass air flow.</summary>
	const double airDensityGramsPerLiter = 1.184;

	/// <summary>Volumetric efficiency of a turbodiesel off boost.</summary>
	const double volumetricEfficiency = 0.92;

	const double atmosphericKpa = 101.0;

	/// <summary>Odometer reading the demo car starts with, km.</summary>
	const double baseDistanceKm = 1843.0;

	/// <summary>Warm-ups the demo car has already counted before this session.</summary>
	const int baseWarmUps = 12;

	/// <summary>
	/// Integration step of the trip odometer, seconds.
	/// </summary>
	/// <remarks>
	/// Fixed on purpose: it is what makes the distance a function of elapsed time only, instead of a
	/// function of how many times somebody asked for it.
	/// </remarks>
	const double distanceStepSeconds = 0.5;

	/// <summary>Half-window of the numeric speed derivative used to work out engine load.</summary>
	const double accelerationWindowSeconds = 0.25;

	/// <summary>
	/// The drive cycle as speed keyframes, in seconds since the engine started.
	/// </summary>
	/// <remarks>
	/// The cycle starts and ends at a standstill, which is what lets it repeat seamlessly and also
	/// what keeps the odometer integral continuous across the wrap.
	/// </remarks>
	static readonly double[] cycleTimes = [0.0, 18.0, 30.0, 45.0, 60.0, 85.0, 105.0, 125.0, 145.0, 162.0, 180.0];

	static readonly double[] cycleSpeedsKmh = [0.0, 0.0, 30.0, 62.0, 88.0, 95.0, 112.0, 96.0, 45.0, 0.0, 0.0];

	/// <summary>
	/// The gearbox as "up to this speed, this many rpm per km/h".
	/// </summary>
	/// <remarks>
	/// A table and not a formula, because the small rpm DROP at every upshift is exactly what makes a
	/// simulated tacho look like a real one. The ratios are read off the bench car: about 2100 rpm at
	/// 110 km/h in sixth, which is normal for a 2.0 dCi.
	/// </remarks>
	static readonly (double UpperSpeedKmh, double RpmPerKmh)[] gearbox =
	[
		(20.0, 110.0),
		(40.0, 62.0),
		(62.0, 42.0),
		(85.0, 31.0),
		(100.0, 24.0),
		(double.MaxValue, 19.0),
	];

	/// <summary>
	/// Distance covered by one complete drive cycle, km.
	/// </summary>
	/// <remarks>
	/// Computed once at type load so a long demo does not integrate from zero every time: the
	/// odometer is "whole cycles times this, plus the integral of the part cycle".
	/// </remarks>
	static readonly double distancePerCycleKm = IntegrateDistanceKm(driveCycleSeconds);

	/// <summary>
	/// Guards the jitter generator and the "since cleared" origins.
	/// </summary>
	/// <remarks>
	/// <see cref="Random"/> is not thread safe, and although the demo transport already serialises
	/// every request behind its half-duplex gate, this class is public and a demo screen may sample it
	/// straight from the UI thread.
	/// </remarks>
	readonly Lock gate = new();

	readonly Stopwatch clock = new();
	readonly int seed;

	/// <summary>Sensor noise. Reseeded by <see cref="Restart"/>, hence not readonly.</summary>
	Random jitter;

	/// <summary>Odometer reading at the moment mode 04 wiped the fault memory, km.</summary>
	double clearedOdometerKm;

	/// <summary>Warm-up count at the moment mode 04 wiped the fault memory.</summary>
	int clearedWarmUps;

	public DemoVehicleSimulator()
		: this(DefaultRandomSeed)
	{
	}

	/// <param name="randomSeed">
	/// Seed of the sensor jitter. Only worth changing to get a second, equally reproducible demo.
	/// </param>
	public DemoVehicleSimulator(int randomSeed)
	{
		seed = randomSeed;
		jitter = new Random(randomSeed);
	}

	/// <summary>Time since <see cref="Restart"/>. Zero before the first one.</summary>
	public TimeSpan Elapsed => clock.Elapsed;

	/// <summary>False during the brief "ignition on, engine not started" phase, and before the start.</summary>
	public bool EngineRunning => clock.IsRunning && clock.Elapsed.TotalSeconds >= engineStartSeconds;

	/// <summary>
	/// Starts (or rewinds) the session: cold engine, resting battery, fresh jitter sequence.
	/// </summary>
	/// <remarks>
	/// Called when the demo transport connects, so every demo begins with a cold car rather than with
	/// whatever the previous run left behind. Reseeding here is what makes two runs identical.
	/// </remarks>
	public void Restart()
	{
		lock (gate)
		{
			jitter = new Random(seed);
			clearedOdometerKm = 0.0;
			clearedWarmUps = 0;
			clock.Restart();
		}
	}

	/// <summary>
	/// Zeroes the "since codes cleared" counters, which is what mode 04 really does on a car.
	/// </summary>
	/// <remarks>
	/// Clearing the fault memory also resets PID 30 (warm-ups) and PID 31 (distance). Modelling it
	/// means the demo's Clear button visibly changes the readings instead of only emptying a list.
	/// </remarks>
	public void ResetSinceClearedCounters()
	{
		var runSeconds = RunSeconds(clock.Elapsed.TotalSeconds);
		lock (gate)
		{
			clearedOdometerKm = baseDistanceKm + DistanceKm(runSeconds);
			clearedWarmUps = WarmUpCount(runSeconds);
		}
	}

	/// <summary>
	/// One consistent snapshot of every simulated value.
	/// </summary>
	/// <remarks>
	/// Everything is derived from a SINGLE read of the clock, so the values cannot disagree with each
	/// other even if the caller is slow between fields.
	/// </remarks>
	public DemoVehicleSample Sample()
	{
		var elapsed = clock.Elapsed.TotalSeconds;
		var running = clock.IsRunning && elapsed >= engineStartSeconds;
		var runSeconds = RunSeconds(elapsed);
		var cycleSeconds = runSeconds % driveCycleSeconds;

		var speed = running ? SpeedAt(cycleSeconds) : 0.0;

		// Numeric derivative of the profile, km/h per second. Load has to know whether the driver is
		// on the throttle or coasting: the same 2000 rpm means 55 % load pulling away and 20 % on the
		// overrun, and a simulator that ignores that looks wrong the moment you watch it.
		var acceleration = running
			? (SpeedAt(cycleSeconds + accelerationWindowSeconds)
				- SpeedAt(Math.Max(0.0, cycleSeconds - accelerationWindowSeconds)))
				/ (2.0 * accelerationWindowSeconds)
			: 0.0;

		var gear = running ? GearFor(speed) : 0;
		var warmth = Warmth(runSeconds);

		lock (gate)
		{
			// The engine never drops below idle while it is running: the clutch goes in first.
			var rpm = running
				? Math.Max(idleRpm, speed * gearbox[gear - 1].RpmPerKmh) + Jitter(18.0)
				: 0.0;

			var load = running
				? Math.Clamp(14.0 + (0.0115 * rpm) + (5.5 * acceleration) + Jitter(0.8), 8.0, 98.0)
				: 0.0;

			var coolant = CoolantBaseC(runSeconds) + Jitter(0.3);
			var intakeAir = ambientC + (8.0 * Math.Exp(-speed / 25.0)) + (2.0 * warmth) + Jitter(0.4);

			// Swept volume per second (four stroke: one intake stroke every two revolutions) turned
			// into a mass by the air density, then scaled by boost. A diesel is unthrottled, so even
			// at idle it swallows the full swept volume - hence the ~15 g/s idle reading.
			var sweptLitersPerSecond = displacementLiters * rpm / 120.0;
			var boost = 1.0 + (0.016 * Math.Max(0.0, load - 25.0));
			var maf = running
				? sweptLitersPerSecond * airDensityGramsPerLiter * volumetricEfficiency * boost
				: 0.0;

			// Manifold pressure is atmospheric at idle and climbs with boost; it is an ABSOLUTE
			// pressure, so it never goes anywhere near zero.
			var manifold = running
				? Math.Clamp(atmosphericKpa + (1.35 * Math.Max(0.0, load - 22.0)), 95.0, 245.0)
				: atmosphericKpa;

			var throttle = running ? Math.Clamp(13.0 + (0.85 * (load - 20.0)), 8.0, 99.0) : 0.0;

			// Common rail pressure in bar; 1 bar = 100 kPa. 250 bar at idle up to 1600 bar under load
			// is the working range of the Bosch/Delphi system on this engine.
			var railBar = running ? Math.Clamp(250.0 + (11.0 * (load - 20.0)), 240.0, 1600.0) : 0.0;

			var volts = running
				? chargingVolts + (0.12 * Math.Sin(2.0 * Math.PI * elapsed / 37.0)) + Jitter(0.03)
				: restVolts + Jitter(0.03);

			var odometer = baseDistanceKm + DistanceKm(runSeconds);
			var sinceCleared = Math.Max(0.0, odometer - clearedOdometerKm);
			var warmUps = Math.Max(0, WarmUpCount(runSeconds) - clearedWarmUps);

			return new DemoVehicleSample(
				running,
				gear,
				rpm,
				speed,
				load,
				throttle,
				coolant,
				intakeAir,
				maf,
				manifold,
				railBar * 100.0,
				volts,
				warmUps,
				(int)Math.Round(sinceCleared, MidpointRounding.AwayFromZero));
		}
	}

	/// <summary>Seconds since the engine actually started, which is what the drive cycle runs on.</summary>
	static double RunSeconds(double elapsedSeconds) => Math.Max(0.0, elapsedSeconds - engineStartSeconds);

	/// <summary>
	/// The warm-up curve as a 0..1 fraction: an exponential approach, like any thermal mass.
	/// </summary>
	static double Warmth(double runSeconds) => 1.0 - Math.Exp(-runSeconds / coolantTimeConstantSeconds);

	/// <summary>
	/// The noise-free coolant temperature.
	/// </summary>
	/// <remarks>
	/// Split out because the warm-up COUNTER has to be derived from the same curve: a counter that
	/// flickered with the sensor jitter around the threshold would tick several times per trip.
	/// The oscillation is scaled by warmth squared because a thermostat that is still shut cannot
	/// oscillate - the temperature only starts cycling once it opens.
	/// </remarks>
	static double CoolantBaseC(double runSeconds)
	{
		var warmth = Warmth(runSeconds);
		var thermostat = thermostatAmplitudeC
			* Math.Sin(2.0 * Math.PI * runSeconds / thermostatPeriodSeconds)
			* warmth
			* warmth;

		return ambientC + ((coolantTargetC - ambientC) * warmth) + thermostat;
	}

	static int WarmUpCount(double runSeconds) =>
		baseWarmUps + (CoolantBaseC(runSeconds) >= warmUpThresholdC ? 1 : 0);

	/// <summary>
	/// Road speed at a given point of the drive cycle, km/h.
	/// </summary>
	/// <remarks>
	/// Keyframes joined with a smoothstep rather than straight lines: linear interpolation has a
	/// kink at every keyframe, and a speedometer that changes its acceleration instantaneously is
	/// the classic tell of a fake feed. Smoothstep starts and ends each leg at zero slope, so the car
	/// eases on and off the throttle.
	/// </remarks>
	static double SpeedAt(double cycleSeconds)
	{
		if (cycleSeconds <= cycleTimes[0])
		{
			return cycleSpeedsKmh[0];
		}

		for (var i = 1; i < cycleTimes.Length; i++)
		{
			if (cycleSeconds > cycleTimes[i])
			{
				continue;
			}

			var span = cycleTimes[i] - cycleTimes[i - 1];
			var position = span <= 0.0 ? 1.0 : (cycleSeconds - cycleTimes[i - 1]) / span;
			var smooth = position * position * (3.0 - (2.0 * position));
			return cycleSpeedsKmh[i - 1] + ((cycleSpeedsKmh[i] - cycleSpeedsKmh[i - 1]) * smooth);
		}

		return cycleSpeedsKmh[^1];
	}

	/// <summary>The gear the speed implies, 1-based.</summary>
	static int GearFor(double speedKmh)
	{
		if (speedKmh < rollingSpeedKmh)
		{
			// Standing still with the clutch in: nominally first, and the idle floor takes over anyway.
			return 1;
		}

		for (var i = 0; i < gearbox.Length; i++)
		{
			if (speedKmh <= gearbox[i].UpperSpeedKmh)
			{
				return i + 1;
			}
		}

		return gearbox.Length;
	}

	/// <summary>
	/// Distance covered since the engine started, km.
	/// </summary>
	/// <remarks>
	/// Whole cycles are counted with the precomputed per-cycle distance and only the part cycle is
	/// integrated, so the cost stays constant however long the demo has been running.
	/// </remarks>
	static double DistanceKm(double runSeconds)
	{
		var cycles = Math.Floor(runSeconds / driveCycleSeconds);
		var remainder = runSeconds - (cycles * driveCycleSeconds);
		return (cycles * distancePerCycleKm) + IntegrateDistanceKm(remainder);
	}

	/// <summary>Trapezoidal integral of the speed profile from 0 to <paramref name="seconds"/>.</summary>
	static double IntegrateDistanceKm(double seconds)
	{
		var kmhSeconds = 0.0;
		var previous = SpeedAt(0.0);

		// The tolerance absorbs the accumulated rounding of "t += step" so a whole cycle always gets
		// its last step; without it the per-cycle distance could come out one step short.
		for (var t = distanceStepSeconds; t <= seconds + 1e-9; t += distanceStepSeconds)
		{
			var current = SpeedAt(t);
			kmhSeconds += (previous + current) * 0.5 * distanceStepSeconds;
			previous = current;
		}

		// km/h integrated over seconds; 3600 seconds make an hour.
		return kmhSeconds / 3600.0;
	}

	/// <summary>Symmetric noise in [-magnitude, +magnitude]. Call only while holding the gate.</summary>
	double Jitter(double magnitude) => ((jitter.NextDouble() * 2.0) - 1.0) * magnitude;
}
