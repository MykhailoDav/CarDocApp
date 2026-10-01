namespace CarDoc.Core.Vin;

/// <summary>Offline VIN parsing. Pure, synchronous and network free by design.</summary>
public interface IVinDecoder
{
	/// <summary>Never throws: an unusable VIN comes back as <see cref="VinInfo.IsValid"/> = false.</summary>
	VinInfo Decode(string vin);

	/// <summary>Structural check only: 17 characters, allowed alphabet, no I/O/Q.</summary>
	bool IsValid(string vin);
}
