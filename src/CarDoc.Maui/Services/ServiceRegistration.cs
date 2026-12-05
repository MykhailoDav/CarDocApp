using CarDoc.Core.Dtc;
using CarDoc.Core.Explanations;
using CarDoc.Core.Explanations.Remote;
using CarDoc.Core.Models;
using CarDoc.Core.Obd;
using CarDoc.Core.Oem;
using CarDoc.Core.Pids;
using CarDoc.Core.Services;
using CarDoc.Core.Vehicles;
using CarDoc.Core.Vin;

// The demo pipe. Everything else in the app lives in CarDoc.Services, this file's own namespace.
using CarDoc.Transports;

using Microsoft.Extensions.DependencyInjection;

namespace CarDoc.Services;

/// <summary>
/// Builds the application's object graph: domain services from CarDoc.Core plus the Android
/// implementations of the handful of interfaces Core leaves open.
/// </summary>
/// <remarks>
/// Pages and view models are NOT registered here. They have a different lifetime (one per
/// navigation, not one per process) and a different owner, so they get their own extension method.
/// Almost everything below is a singleton, which is a decision about the HARDWARE and not about
/// convenience: there is exactly one ELM327 on the other end of the socket, it is half-duplex, and
/// a second instance of the poller or of the transport would put two requests on the wire at once
/// and desynchronise the adapter's answers.
/// </remarks>
public static class ServiceRegistration
{
	/// <summary>Name of the pooled HttpClient used for NHTSA vPIC VIN lookups.</summary>
	const string nhtsaClientName = "nhtsa-vpic";

	/// <summary>Name of the pooled HttpClient used for the CarDoc AI backend.</summary>
	const string backendClientName = "cardoc-backend";

	/// <summary>Registers every non-UI service the app needs.</summary>
	public static IServiceCollection AddCarDocServices(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		// ---- Core domain: pure logic, no platform dependency -------------------------------
		// Stateless lookup tables, so one instance serves the whole process.
		services.AddSingleton<IPidCatalog, PidCatalog>();
		services.AddSingleton<IDtcCatalog, DtcCatalog>();
		services.AddSingleton<IVinDecoder, VinDecoder>();
		services.AddSingleton<IOemParameterProvider, OemParameterProvider>();

		// VehicleIdentityService stamps FirstSeen/LastSeen through an injected clock. Registering
		// it explicitly keeps that dependency visible instead of leaning on a default argument.
		services.AddSingleton(TimeProvider.System);

		// The live ELM327 session. NOT a plain singleton over a fixed transport: the transport is
		// chosen on the connection screen, so ObdSession builds a new Elm327Connection per connect.
		// What is registered here is a facade that always forwards to the session's CURRENT
		// connection - see SessionObdConnection below for why that indirection has to exist.
		services.AddSingleton<IObdConnection, SessionObdConnection>();

		// These three take an IObdConnection and are resolved once, so they MUST get the facade
		// rather than a connection instance captured at startup.
		services.AddSingleton<IUdsClient, UdsClient>();
		services.AddSingleton<ILiveDataPoller, LiveDataPoller>();
		services.AddSingleton<IVehicleIdentityService, VehicleIdentityService>();

		// ---- Vehicle info: offline always works, online refines it when there is a network ----
		// A NAMED client plus an explicit singleton, deliberately NOT AddHttpClient<TClient>().
		// NhtsaVehicleInfoProvider has two public constructors - (HttpClient) and
		// (HttpClient, TimeSpan) - and the typed-client activator cannot choose between them
		// because TimeSpan is not a registered service. It fails with "A suitable constructor for
		// type 'NhtsaVehicleInfoProvider' could not be located", and because the Auto tab resolves
		// this provider while Shell is inflating the tab's content, the failure surfaces as the
		// whole process dying rather than as one empty screen.
		// The obvious fix - [ActivatorUtilitiesConstructor] on the one-argument constructor - is
		// unavailable on purpose: that attribute would drag Microsoft.Extensions.DependencyInjection
		// into CarDoc.Core, which currently has ZERO package references and must stay that way so
		// the console scanner and a future Android Auto head can keep consuming it.
		services.AddHttpClient(nhtsaClientName);
		services.AddSingleton(static provider => new NhtsaVehicleInfoProvider(
			provider.GetRequiredService<IHttpClientFactory>().CreateClient(nhtsaClientName)));

		// CompositeVehicleInfoProvider takes two IVehicleInfoProvider arguments, so it can never be
		// registered by type alone - the container would try to satisfy them with the composite
		// itself and blow the stack. Both sides are therefore named explicitly here.
		services.AddSingleton<IVehicleInfoProvider>(static provider => new CompositeVehicleInfoProvider(
			offline: new OfflineVinInfoProvider(provider.GetRequiredService<IVinDecoder>()),
			online: provider.GetRequiredService<NhtsaVehicleInfoProvider>(),
			cache: provider.GetService<IVehicleDetailsCache>()));

		// ---- Platform: the only implementations that know about Android --------------------
		services.AddSingleton<IPermissionService, AndroidPermissionService>();

		// One SQLite connection shared by both stores; the stores are thin mappers over it.
		services.AddSingleton<CarDocDatabase>();

		// SqliteVehicleProfileStore implements BOTH IVehicleProfileStore and IVehicleDetailsCache -
		// two views of the same car, keyed by the same VIN. Microsoft DI does not forward one
		// implementation type to a second service type, so registering it once as
		// IVehicleProfileStore would leave GetService<IVehicleDetailsCache>() above returning null
		// and the composite provider would ask NHTSA about the same VIN on every single launch.
		services.AddSingleton<SqliteVehicleProfileStore>();
		services.AddSingleton<IVehicleProfileStore>(static provider =>
			provider.GetRequiredService<SqliteVehicleProfileStore>());
		services.AddSingleton<IVehicleDetailsCache>(static provider =>
			provider.GetRequiredService<SqliteVehicleProfileStore>());

		services.AddSingleton<ISessionStore, SqliteSessionStore>();

		// Registered as concrete types on purpose: nothing resolves IObdTransport directly, the
		// factory picks between these two. See ObdTransportFactory for why they are singletons.
		services.AddSingleton<ClassicBluetoothTransport>();

		// The simulated car behind the demo pipe, so the container can hand it to DemoTransport.
		// One instance: two simulators would drift into different engine states and the dashboard
		// would then disagree with itself between screens.
		services.AddSingleton<DemoVehicleSimulator>();
		services.AddSingleton<DemoTransport>();
		services.AddSingleton<IObdTransportFactory, ObdTransportFactory>();

		services.AddSingleton<IObdSession, ObdSession>();

		// ---- CarDoc AI backend: trouble code explanations -----------------------------------
		// The address lives in Preferences because it is a property of today's network (emulator
		// or a phone on the laptop's Wi-Fi), not of the build. BackendSettings is also the Core
		// IBackendEndpoint, so the repository reads the CURRENT address on every request.
		services.AddSingleton<BackendSettings>();
		services.AddSingleton<IBackendEndpoint>(static provider => provider.GetRequiredService<BackendSettings>());

		// Registered through a factory for the same reason as NhtsaVehicleInfoProvider above: two
		// public constructors, and the second takes a TimeSpan the container cannot supply.
		services.AddHttpClient(backendClientName);
		services.AddSingleton(static provider => new RemoteDtcExplanationRepository(
			provider.GetRequiredService<IHttpClientFactory>().CreateClient(backendClientName),
			provider.GetRequiredService<IBackendEndpoint>()));
		services.AddSingleton<FakeDtcExplanationRepository>();

		// What the use case sees: the real repository, or the fake one while the debug switch on
		// the explain screen is on. The flag is read per request, so flipping it needs no restart.
		services.AddSingleton<IDtcExplanationRepository>(static provider =>
		{
			var settings = provider.GetRequiredService<BackendSettings>();
			return new SwitchableDtcExplanationRepository(
				real: provider.GetRequiredService<RemoteDtcExplanationRepository>(),
				fake: provider.GetRequiredService<FakeDtcExplanationRepository>(),
				useFake: () => settings.UseFakeExplanations);
		});

		// Saved explanations share the app's one SQLite connection (see CarDocDatabase).
		services.AddSingleton<IExplanationHistory, SqliteExplanationHistory>();
		services.AddSingleton<ExplainDtcUseCase>();

		services.AddSingleton<INavigationService, ShellNavigationService>();

		return services;
	}
}

/// <summary>
/// An <see cref="IObdConnection"/> that always forwards to whatever connection
/// <see cref="IObdSession"/> currently owns.
/// </summary>
/// <remarks>
/// It exists because two facts collide. Core services such as <see cref="LiveDataPoller"/>,
/// <see cref="UdsClient"/> and <see cref="VehicleIdentityService"/> take an
/// <see cref="IObdConnection"/> in their constructor and live for the whole process; but a
/// connection cannot exist before the user has picked a transport, and the session builds a fresh
/// <see cref="Elm327Connection"/> on every connect. Registering the connection with a plain factory
/// lambda would therefore either throw at startup (nothing to hand out yet) or freeze the very
/// first connection into three singletons and leave them talking to a dead socket after the next
/// reconnect - the classic "works once, then every PID reads NO DATA" bug.
/// Resolution is deliberately late: the session is looked up per call, never in the constructor, so
/// this type cannot introduce a cycle no matter what ObdSession itself depends on.
/// </remarks>
sealed class SessionObdConnection : IObdConnection
{
	readonly IServiceProvider services;
	readonly Lock gate = new();

	/// <summary>The connection our event bridge is currently hooked to; null when none.</summary>
	IObdConnection? attached;

	EventHandler<InitializationStep>? initializationProgress;

	public SessionObdConnection(IServiceProvider services)
	{
		ArgumentNullException.ThrowIfNull(services);
		this.services = services;
	}

	/// <inheritdoc />
	public event EventHandler<InitializationStep>? InitializationProgress
	{
		add
		{
			lock (gate)
			{
				initializationProgress += value;
			}
		}

		remove
		{
			lock (gate)
			{
				initializationProgress -= value;
			}
		}
	}

	/// <summary>False rather than throwing: "no connection" is exactly "not connected".</summary>
	public bool IsConnected => Current?.IsConnected ?? false;

	/// <summary>Auto until a handshake has established the real protocol of the car.</summary>
	public ObdProtocol Protocol => Current?.Protocol ?? ObdProtocol.Auto;

	public string? AdapterIdentifier => Current?.AdapterIdentifier;

	/// <summary>The session's connection, with the event bridge moved across if it changed.</summary>
	IObdConnection? Current
	{
		get
		{
			IObdConnection? connection = services.GetRequiredService<IObdSession>().Connection;

			lock (gate)
			{
				if (!ReferenceEquals(connection, attached))
				{
					if (attached is not null)
					{
						attached.InitializationProgress -= OnInitializationProgress;
					}

					if (connection is not null)
					{
						connection.InitializationProgress += OnInitializationProgress;
					}

					attached = connection;
				}
			}

			return connection;
		}
	}

	/// <summary>The connection for calls that cannot mean anything without one.</summary>
	IObdConnection Required =>
		Current ?? throw new InvalidOperationException(
			"There is no OBD connection. Connect through IObdSession before talking to the car.");

	// Every method below forwards verbatim, including the CancellationToken: the facade adds no
	// behaviour of its own, it only answers the question "which connection is live right now".
	public Task<InitializationResult> InitializeAsync(VehicleProfile? profile, CancellationToken cancellationToken) =>
		Required.InitializeAsync(profile, cancellationToken);

	/// <inheritdoc />
	/// <remarks>
	/// Resolved ONCE, before the body runs: an addressed sequence must stay on the connection that
	/// took the gate, or the closing bare ATCRA could land on a different socket than the ATSH did.
	/// </remarks>
	public Task<T> RunExclusiveAsync<T>(
		Func<IObdExchange, CancellationToken, Task<T>> body,
		CancellationToken cancellationToken) =>
		Required.RunExclusiveAsync(body, cancellationToken);

	/// <inheritdoc />
	/// <remarks>
	/// Inherited from <see cref="IObdExchange"/>. A single command outside an exclusive region still
	/// takes the half-duplex gate inside the real connection, so this forward is safe on its own.
	/// </remarks>
	public Task<ObdResponse> SendRawAsync(string command, CancellationToken cancellationToken) =>
		Required.SendRawAsync(command, cancellationToken);

	public Task<PidReading> ReadPidAsync(PidDefinition pid, CancellationToken cancellationToken) =>
		Required.ReadPidAsync(pid, cancellationToken);

	public Task<IReadOnlyList<byte>> ReadSupportedPidsAsync(byte mode, CancellationToken cancellationToken) =>
		Required.ReadSupportedPidsAsync(mode, cancellationToken);

	public Task<IReadOnlyList<DtcRecord>> ReadDtcsAsync(DtcKind kind, CancellationToken cancellationToken) =>
		Required.ReadDtcsAsync(kind, cancellationToken);

	public Task<bool> ClearDtcsAsync(CancellationToken cancellationToken) =>
		Required.ClearDtcsAsync(cancellationToken);

	public Task<string?> ReadVinAsync(CancellationToken cancellationToken) =>
		Required.ReadVinAsync(cancellationToken);

	public Task<string?> ReadCalibrationIdAsync(CancellationToken cancellationToken) =>
		Required.ReadCalibrationIdAsync(cancellationToken);

	public Task<double?> ReadBatteryVoltageAsync(CancellationToken cancellationToken) =>
		Required.ReadBatteryVoltageAsync(cancellationToken);

	void OnInitializationProgress(object? sender, InitializationStep step) =>
		initializationProgress?.Invoke(this, step);
}
