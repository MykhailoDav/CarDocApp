namespace CarDoc.Core.Vin;

/// <summary>
/// The <see cref="IVehicleInfoProvider"/> that never touches the network: everything it reports is
/// derived from the VIN itself through <see cref="IVinDecoder"/>.
/// </summary>
/// <remarks>
/// This provider is the source of truth for the manufacturer. The online NHTSA service decodes North
/// American VINs in detail and European ones only patchily, so a Renault "VF1..." regularly comes
/// back from it without a make at all, while the built-in WMI table resolves it offline in
/// microseconds and without a data plan.
/// Model, displacement, body class and the rest genuinely cannot be derived from a VIN without a
/// manufacturer table, so they stay null here instead of being guessed: a wrong answer on a
/// diagnostic screen is worse than an empty one.
/// </remarks>
public sealed class OfflineVinInfoProvider : IVehicleInfoProvider
{
	readonly IVinDecoder decoder;

	/// <param name="decoder">The offline VIN parser. The INTERFACE on purpose, never a concrete decoder.</param>
	public OfflineVinInfoProvider(IVinDecoder decoder)
	{
		ArgumentNullException.ThrowIfNull(decoder);
		this.decoder = decoder;
	}

	/// <inheritdoc />
	/// <remarks>
	/// There is nothing to await here - the decode is pure arithmetic over 17 characters - so the
	/// answer comes back as an already completed task instead of through an async state machine.
	/// </remarks>
	public Task<VehicleDetails?> GetDetailsAsync(string vin, CancellationToken cancellationToken)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			return Task.FromCanceled<VehicleDetails?>(cancellationToken);
		}

		if (string.IsNullOrWhiteSpace(vin))
		{
			return Task.FromResult<VehicleDetails?>(null);
		}

		var info = decoder.Decode(vin);
		if (!info.IsValid)
		{
			// A VIN we cannot even parse tells us nothing. Note this is about STRUCTURE only: the
			// ISO 3779 check digit is deliberately not consulted, because Renault and most other
			// European makers do not use it and a genuine VF1 VIN routinely fails it.
			return Task.FromResult<VehicleDetails?>(null);
		}

		var details = new VehicleDetails(
			Vin: info.Vin,
			Make: info.Manufacturer,
			Model: null,
			ModelYear: info.ModelYear,
			EngineCylinders: null,
			DisplacementL: null,
			FuelTypePrimary: null,
			BodyClass: null,
			TransmissionStyle: null,
			DriveType: null,
			Source: VehicleDetailsSources.Offline);

		return Task.FromResult<VehicleDetails?>(details);
	}
}
