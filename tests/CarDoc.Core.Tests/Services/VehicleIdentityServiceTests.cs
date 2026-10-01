using CarDoc.Core.Models;
using CarDoc.Core.Obd;
using CarDoc.Core.Pids;
using CarDoc.Core.Services;
using CarDoc.Core.Vehicles;
using CarDoc.Core.Vin;

namespace CarDoc.Core.Tests.Services;

/// <summary>
/// Tests for the service that answers "which car is this?" and remembers the answer.
/// </summary>
/// <remarks>
/// Two behaviours matter more than all the others and are therefore tested from several angles.
/// The protocol digit must reach the vehicle profile, because that digit is what lets the NEXT
/// handshake force ATSPn and skip the multi-second "SEARCHING..." auto-detection; the bench Renault
/// Grand Espace IV is protocol 8 (CAN 11 bit, 250 kbps), a value no app can guess.
/// And a car that refuses to report its VIN - a perfectly normal car - must still produce a
/// Vehicle, because the trouble codes and the live data work regardless of mode 09.
/// </remarks>
public sealed class VehicleIdentityServiceTests
{
	const string espaceVin = "VF1JZ090542158790";

	static readonly DateTimeOffset now = new(2026, 3, 14, 9, 30, 0, TimeSpan.Zero);

	[Fact]
	public async Task IdentifyAsync_PersistsTheProtocolTheHandshakeDiscovered()
	{
		var connection = new StubObdConnection
		{
			Vin = espaceVin,
			Protocol = ObdProtocol.Iso15765Can11Bit250,
		};

		var store = new StubProfileStore();
		var service = CreateService(connection, store);

		var vehicle = await service.IdentifyAsync(CancellationToken.None);

		vehicle.Should().NotBeNull();
		store.Saved.Should().NotBeNull();

		// The whole point of the profile: next time we send ATSP8 and never wait for SEARCHING...
		store.Saved!.Protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
		store.Saved.Vin.Should().Be(espaceVin);
		store.Saved.FirstSeen.Should().Be(now);
		store.Saved.LastSeen.Should().Be(now);
		vehicle!.Profile.Should().BeSameAs(store.Saved);
	}

	[Fact]
	public async Task IdentifyAsync_MergesTheVinDecodeAndTheLookupIntoOneVehicle()
	{
		var connection = new StubObdConnection { Vin = espaceVin };
		var details = new VehicleDetails(
			espaceVin,
			"RENAULT",
			"Grand Espace",
			2010,
			"4",
			"2.0",
			"Diesel",
			"Minivan",
			null,
			null,
			VehicleDetailsSources.Nhtsa);

		var service = CreateService(connection, new StubProfileStore(), details: details);

		var vehicle = await service.IdentifyAsync(CancellationToken.None);

		vehicle.Should().NotBeNull();
		vehicle!.Vin.Should().Be(espaceVin);
		vehicle.VinInfo.Should().NotBeNull();
		vehicle.VinInfo!.Manufacturer.Should().Be("Renault");
		vehicle.Details.Should().Be(details);
		vehicle.Make.Should().Be("RENAULT");
		vehicle.Model.Should().Be("Grand Espace");
		vehicle.ModelYear.Should().Be(2010);
		vehicle.DisplayName.Should().Be("RENAULT Grand Espace");
	}

	[Fact]
	public async Task IdentifyAsync_CopiesWhatWeLearnedIntoTheProfile()
	{
		var connection = new StubObdConnection { Vin = espaceVin };
		var details = new VehicleDetails(
			espaceVin,
			"RENAULT",
			"Grand Espace",
			2010,
			null,
			null,
			null,
			null,
			null,
			null,
			VehicleDetailsSources.Nhtsa);

		var store = new StubProfileStore();
		var service = CreateService(connection, store, details: details);

		await service.IdentifyAsync(CancellationToken.None);

		store.Saved.Should().NotBeNull();
		store.Saved!.Make.Should().Be("RENAULT");
		store.Saved.Model.Should().Be("Grand Espace");
		store.Saved.ModelYear.Should().Be(2010);
	}

	[Fact]
	public async Task IdentifyAsync_CarThatRefusesItsVin_StillYieldsAVehicle()
	{
		// Mode 09 PID 02 is optional and plenty of cars (and plenty of engine ECUs) simply ignore it.
		var connection = new StubObdConnection { Vin = null };
		var store = new StubProfileStore();
		var service = CreateService(connection, store);

		var vehicle = await service.IdentifyAsync(CancellationToken.None);

		vehicle.Should().NotBeNull();
		vehicle!.Vin.Should().BeNull();
		vehicle.VinInfo.Should().BeNull();
		vehicle.Details.Should().BeNull();

		// Nothing is stored: a profile is keyed by VIN, and guessing one would label this car with
		// whatever car was connected last.
		vehicle.Profile.Should().BeNull();
		store.SaveCount.Should().Be(0);
	}

	[Fact]
	public async Task IdentifyAsync_VinReadThrows_IsTreatedLikeACarWithoutAVin()
	{
		var connection = new StubObdConnection { VinFailure = new IOException("the socket dropped") };
		var service = CreateService(connection, new StubProfileStore());

		var vehicle = await service.IdentifyAsync(CancellationToken.None);

		vehicle.Should().NotBeNull();
		vehicle!.Vin.Should().BeNull();
	}

	[Fact]
	public async Task IdentifyAsync_WithoutAConnection_ReturnsNull()
	{
		var connection = new StubObdConnection { IsConnected = false, Vin = espaceVin };
		var service = CreateService(connection, new StubProfileStore());

		var vehicle = await service.IdentifyAsync(CancellationToken.None);

		// The only null this service ever returns.
		vehicle.Should().BeNull();
		connection.VinReadCount.Should().Be(0);
	}

	[Fact]
	public async Task IdentifyAsync_ExistingProfile_IsUpdatedRatherThanReplaced()
	{
		var firstSeen = now.AddYears(-1);
		var stored = new VehicleProfile
		{
			Vin = espaceVin,
			Protocol = ObdProtocol.Auto,
			Make = "Renault",
			FirstSeen = firstSeen,
			LastSeen = firstSeen,
			OemParameterIds = { "renault.7e1.2221c4" },
			RespondingEcus = { "7E8", "7E9" },
		};

		var store = new StubProfileStore().With(stored);
		var connection = new StubObdConnection
		{
			Vin = espaceVin,
			Protocol = ObdProtocol.Iso15765Can11Bit250,
		};

		var service = CreateService(connection, store);

		var vehicle = await service.IdentifyAsync(CancellationToken.None);

		vehicle.Should().NotBeNull();
		vehicle!.Profile.Should().BeSameAs(stored);
		stored.Protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
		stored.FirstSeen.Should().Be(firstSeen);
		stored.LastSeen.Should().Be(now);

		// Everything the OEM screen and the ECU probe learned must survive an identification.
		stored.OemParameterIds.Should().Equal(["renault.7e1.2221c4"]);
		stored.RespondingEcus.Should().Equal(["7E8", "7E9"]);
	}

	[Fact]
	public async Task IdentifyAsync_AutoProtocol_DoesNotEraseTheStoredDigit()
	{
		// ObdProtocol.Auto means "the handshake determined nothing" - typically because it was
		// forced from this very profile. Writing it back would throw the digit away.
		var stored = new VehicleProfile
		{
			Vin = espaceVin,
			Protocol = ObdProtocol.Iso15765Can11Bit250,
			FirstSeen = now.AddMonths(-2),
		};

		var store = new StubProfileStore().With(stored);
		var connection = new StubObdConnection { Vin = espaceVin, Protocol = ObdProtocol.Auto };
		var service = CreateService(connection, store);

		await service.IdentifyAsync(CancellationToken.None);

		stored.Protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
	}

	[Fact]
	public async Task IdentifyAsync_UnknownDetails_KeepsTheStoredMakeInsteadOfNullingIt()
	{
		var stored = new VehicleProfile
		{
			Vin = espaceVin,
			Make = "Renault",
			Model = "Grand Espace",
			ModelYear = 2010,
			FirstSeen = now.AddMonths(-3),
		};

		var store = new StubProfileStore().With(stored);
		var connection = new StubObdConnection { Vin = espaceVin };

		// No online details at all, and a decoder that cannot name the manufacturer either.
		var service = CreateService(
			connection,
			store,
			vinInfo: new VinInfo(espaceVin, true, null, "VF1", null, null, null, null, null, false));

		await service.IdentifyAsync(CancellationToken.None);

		stored.Make.Should().Be("Renault");
		stored.Model.Should().Be("Grand Espace");
		stored.ModelYear.Should().Be(2010);
	}

	[Fact]
	public async Task IdentifyAsync_ProfileStoreFails_IdentificationSurvives()
	{
		var store = new StubProfileStore { SaveFailure = new IOException("storage is full") };
		var connection = new StubObdConnection { Vin = espaceVin };
		var service = CreateService(connection, store);

		var vehicle = await service.IdentifyAsync(CancellationToken.None);

		// The only thing a failed write costs is the shortcut on the next connection.
		vehicle.Should().NotBeNull();
		vehicle!.Vin.Should().Be(espaceVin);
		vehicle.Profile.Should().NotBeNull();
		vehicle.Profile!.Protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
	}

	[Fact]
	public async Task IdentifyAsync_DetailsProviderThrows_StillIdentifiesTheCar()
	{
		var connection = new StubObdConnection { Vin = espaceVin };
		var service = CreateService(
			connection,
			new StubProfileStore(),
			providerFailure: new HttpRequestException("no route to host"));

		var vehicle = await service.IdentifyAsync(CancellationToken.None);

		vehicle.Should().NotBeNull();
		vehicle!.Vin.Should().Be(espaceVin);
		vehicle.Details.Should().BeNull();
		vehicle.Make.Should().Be("Renault");
	}

	[Fact]
	public async Task IdentifyAsync_NormalisesWhatTheEcuReported()
	{
		// Mode 09 answers in ASCII and some ECUs pad or lowercase it; a VIN is uppercase by definition.
		var connection = new StubObdConnection { Vin = "  vf1jz090542158790 " };
		var store = new StubProfileStore();
		var service = CreateService(connection, store);

		var vehicle = await service.IdentifyAsync(CancellationToken.None);

		vehicle.Should().NotBeNull();
		vehicle!.Vin.Should().Be(espaceVin);
		store.Saved!.Vin.Should().Be(espaceVin);
	}

	[Fact]
	public async Task IdentifyAsync_EmptyVinString_CountsAsNoVin()
	{
		var connection = new StubObdConnection { Vin = "   " };
		var store = new StubProfileStore();
		var service = CreateService(connection, store);

		var vehicle = await service.IdentifyAsync(CancellationToken.None);

		vehicle.Should().NotBeNull();
		vehicle!.Vin.Should().BeNull();
		store.SaveCount.Should().Be(0);
	}

	static VehicleIdentityService CreateService(
		StubObdConnection connection,
		StubProfileStore store,
		VehicleDetails? details = null,
		VinInfo? vinInfo = null,
		Exception? providerFailure = null) =>
		new(
			connection,
			new StubVinDecoder(vinInfo ?? RenaultVinInfo()),
			new StubInfoProvider(details, providerFailure),
			store,
			new FixedTimeProvider(now));

	/// <summary>
	/// What the offline decoder makes of the bench car's VIN. The check digit is reported as
	/// invalid on purpose: Renault does not use position 9 and nothing may be gated on it.
	/// </summary>
	static VinInfo RenaultVinInfo() =>
		new(espaceVin, true, null, "VF1", "Renault", "France", 2010, '5', "158790", false);

	/// <summary>A clock that never moves, so first/last-seen stamps are exact instead of "about now".</summary>
	sealed class FixedTimeProvider : TimeProvider
	{
		readonly DateTimeOffset moment;

		public FixedTimeProvider(DateTimeOffset moment)
		{
			this.moment = moment;
		}

		public override DateTimeOffset GetUtcNow() => moment;
	}

	sealed class StubVinDecoder : IVinDecoder
	{
		readonly VinInfo info;

		public StubVinDecoder(VinInfo info)
		{
			ArgumentNullException.ThrowIfNull(info);
			this.info = info;
		}

		public VinInfo Decode(string vin) => info;

		public bool IsValid(string vin) => info.IsValid;
	}

	sealed class StubInfoProvider : IVehicleInfoProvider
	{
		readonly VehicleDetails? details;
		readonly Exception? failure;

		public StubInfoProvider(VehicleDetails? details, Exception? failure)
		{
			this.details = details;
			this.failure = failure;
		}

		public Task<VehicleDetails?> GetDetailsAsync(string vin, CancellationToken cancellationToken) =>
			failure is not null
				? Task.FromException<VehicleDetails?>(failure)
				: Task.FromResult<VehicleDetails?>(details);
	}

	/// <summary>An in-memory profile store that also records what was written and can refuse to write.</summary>
	sealed class StubProfileStore : IVehicleProfileStore
	{
		readonly Dictionary<string, VehicleProfile> profiles = new(StringComparer.OrdinalIgnoreCase);

		public VehicleProfile? Saved { get; private set; }

		public int SaveCount { get; private set; }

		public Exception? SaveFailure { get; set; }

		public StubProfileStore With(VehicleProfile profile)
		{
			profiles[profile.Vin] = profile;
			return this;
		}

		public Task<VehicleProfile?> GetAsync(string vin, CancellationToken cancellationToken) =>
			Task.FromResult<VehicleProfile?>(profiles.GetValueOrDefault(vin));

		public Task SaveAsync(VehicleProfile profile, CancellationToken cancellationToken)
		{
			SaveCount++;
			if (SaveFailure is not null)
			{
				return Task.FromException(SaveFailure);
			}

			Saved = profile;
			profiles[profile.Vin] = profile;
			return Task.CompletedTask;
		}

		public Task<VehicleProfile?> GetLastUsedAsync(CancellationToken cancellationToken) =>
			Task.FromResult<VehicleProfile?>(null);

		public Task<IReadOnlyList<VehicleProfile>> GetAllAsync(CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<VehicleProfile>>([.. profiles.Values]);
	}

	/// <summary>
	/// An <see cref="IObdConnection"/> that answers mode 09 from a property and nothing else.
	/// </summary>
	/// <remarks>
	/// Identification only ever reads the VIN and the protocol; every other member throws, so a
	/// future change that starts talking to the bus from here fails loudly instead of silently.
	/// </remarks>
	sealed class StubObdConnection : IObdConnection
	{
		public bool IsConnected { get; set; } = true;

		public ObdProtocol Protocol { get; set; } = ObdProtocol.Iso15765Can11Bit250;

		public string? AdapterIdentifier => "ELM327 v1.5";

		public string? Vin { get; set; }

		public Exception? VinFailure { get; set; }

		public int VinReadCount { get; private set; }

		// Identification never runs the handshake; empty accessors keep the fake honest about it.
		public event EventHandler<InitializationStep>? InitializationProgress
		{
			add { }
			remove { }
		}

		public Task<string?> ReadVinAsync(CancellationToken cancellationToken)
		{
			VinReadCount++;
			return VinFailure is not null
				? Task.FromException<string?>(VinFailure)
				: Task.FromResult<string?>(Vin);
		}

		public Task<InitializationResult> InitializeAsync(VehicleProfile? profile, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<ObdResponse> SendRawAsync(string command, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<T> RunExclusiveAsync<T>(
			Func<IObdExchange, CancellationToken, Task<T>> body,
			CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<PidReading> ReadPidAsync(PidDefinition pid, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<IReadOnlyList<byte>> ReadSupportedPidsAsync(byte mode, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<IReadOnlyList<DtcRecord>> ReadDtcsAsync(DtcKind kind, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<bool> ClearDtcsAsync(CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<string?> ReadCalibrationIdAsync(CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<double?> ReadBatteryVoltageAsync(CancellationToken cancellationToken) =>
			throw new NotSupportedException();
	}
}
