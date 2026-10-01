namespace CarDoc.Core.Dtc;

/// <summary>
/// One trouble code as a non-emissions ECU reports it through UDS service 0x19.
/// </summary>
/// <remarks>
/// Standard OBD-II (modes 03/07/0A) only ever returns EMISSIONS-related codes, and only from the
/// powertrain ECUs that take part in emissions monitoring. That is why a car can light up ABS,
/// airbag, power steering or glow-plug warnings on the dashboard while mode 03 answers "no faults":
/// those modules are not legally obliged to answer mode 03, and most do not. Reading them means
/// addressing each module directly and asking service 0x19 ReadDTCInformation instead.
/// <para>
/// UDS carries THREE bytes per code rather than two. The first two use the same bit layout as
/// OBD-II, and the third is the failure type from ISO 14229 Annex D - the part a workshop manual
/// writes as the suffix in "P0401-17". A status byte follows, whose bit 0 means "test failed now"
/// and bit 3 means "confirmed", which is how a currently active fault is told from a stored one.
/// </para>
/// </remarks>
/// <param name="Code">The five-character part, e.g. "C1130".</param>
/// <param name="FailureType">ISO 14229 failure type byte; 0 when the ECU does not use one.</param>
/// <param name="Status">Status-of-DTC byte as defined by ISO 14229.</param>
/// <param name="EcuHeader">The module that reported it, e.g. "7E1". Never guessed.</param>
public sealed record UdsDtc(string Code, byte FailureType, byte Status, string EcuHeader)
{
	/// <summary>Workshop form: the code plus its failure type, e.g. "C1130-17".</summary>
	public string FullCode => FailureType == 0 ? Code : $"{Code}-{FailureType:X2}";

	/// <summary>Bit 0 of the status byte: the test is failing right now.</summary>
	public bool TestFailedNow => (Status & 0x01) != 0;

	/// <summary>Bit 3: the ECU has confirmed the fault, which is what usually lights a lamp.</summary>
	public bool Confirmed => (Status & 0x08) != 0;

	/// <summary>Bit 5: the fault was present at some point since the last clear.</summary>
	public bool PendingSinceClear => (Status & 0x20) != 0;
}
