using System.Diagnostics.CodeAnalysis;

namespace CarDoc.Core.Obd;

/// <summary>
/// ISO 14229 (UDS) / ISO 15031 negative response codes, i.e. the third byte of a "7F xx yy" answer.
/// </summary>
/// <remarks>
/// A negative response is GOOD news in one important sense: it proves an ECU is alive at that
/// address and understood the frame. Only the request was refused.
/// </remarks>
public enum NegativeResponseCode : byte
{
	GeneralReject = 0x10,
	ServiceNotSupported = 0x11,
	SubFunctionNotSupported = 0x12,
	IncorrectMessageLengthOrInvalidFormat = 0x13,
	ResponseTooLong = 0x14,
	BusyRepeatRequest = 0x21,
	ConditionsNotCorrect = 0x22,
	RequestSequenceError = 0x24,
	RequestOutOfRange = 0x31,
	SecurityAccessDenied = 0x33,
	InvalidKey = 0x35,
	ExceededNumberOfAttempts = 0x36,
	RequiredTimeDelayNotExpired = 0x37,
	UploadDownloadNotAccepted = 0x70,
	TransferDataSuspended = 0x71,
	GeneralProgrammingFailure = 0x72,
	RequestCorrectlyReceivedResponsePending = 0x78,
	SubFunctionNotSupportedInActiveSession = 0x7E,
	ServiceNotSupportedInActiveSession = 0x7F,
}

/// <summary>
/// A parsed "7F &lt;service&gt; &lt;code&gt;" frame.
/// </summary>
/// <param name="Service">The service (mode) that was rejected, e.g. 0x22 for ReadDataByIdentifier.</param>
/// <param name="Code">The raw refusal code; see <see cref="NegativeResponseCode"/>.</param>
/// <param name="Description">Human readable text for the log and for the OEM scanner report.</param>
public sealed record NegativeResponse(byte Service, byte Code, string Description)
{
	/// <summary>The refusal code as a named value; unnamed codes simply fall outside the enum.</summary>
	public NegativeResponseCode KnownCode => (NegativeResponseCode)Code;

	/// <summary>
	/// 0x78 means "keep waiting, the answer is still coming" - callers must retry the read instead
	/// of treating the exchange as failed.
	/// </summary>
	public bool IsResponsePending => Code == (byte)NegativeResponseCode.RequestCorrectlyReceivedResponsePending;

	/// <summary>Parses "7F xx yy". Throws when the bytes are not a negative response.</summary>
	/// <exception cref="ArgumentException">The payload does not start with 0x7F or is too short.</exception>
	public static NegativeResponse Parse(byte[] bytes) =>
		TryParse(bytes, out var negative)
			? negative
			: throw new ArgumentException("A negative response must be 7F <service> <code>.", nameof(bytes));

	/// <summary>Non-throwing counterpart of <see cref="Parse"/>, for hot parsing paths.</summary>
	public static bool TryParse(byte[]? bytes, [NotNullWhen(true)] out NegativeResponse? negative)
	{
		if (bytes is { Length: >= 3 } && bytes[0] == 0x7F)
		{
			negative = new NegativeResponse(bytes[1], bytes[2], Describe(bytes[2]));
			return true;
		}

		negative = null;
		return false;
	}

	/// <summary>Static lookup table for the codes an OBD-II / UDS client can actually meet.</summary>
	public static string Describe(byte code) => code switch
	{
		0x10 => "General reject",
		0x11 => "Service not supported",
		0x12 => "Sub-function not supported",
		0x13 => "Incorrect message length or invalid format",
		0x14 => "Response too long",
		0x21 => "Busy, repeat request",
		0x22 => "Conditions not correct",
		0x24 => "Request sequence error",
		0x31 => "Request out of range (the ECU exists but does not know this identifier)",
		0x33 => "Security access denied",
		0x35 => "Invalid key",
		0x36 => "Exceeded number of attempts",
		0x37 => "Required time delay not expired",
		0x70 => "Upload/download not accepted",
		0x71 => "Transfer data suspended",
		0x72 => "General programming failure",
		0x78 => "Request correctly received, response pending",
		0x7E => "Sub-function not supported in active session",
		0x7F => "Service not supported in active session",
		_ => $"Unknown negative response code 0x{code:X2}",
	};
}
