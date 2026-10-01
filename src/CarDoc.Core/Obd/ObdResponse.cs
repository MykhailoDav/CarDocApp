namespace CarDoc.Core.Obd;

/// <summary>
/// What one ELM327 exchange actually turned out to be.
/// </summary>
/// <remarks>
/// These kinds are deliberately NOT interchangeable. "NO DATA" (nobody answered this PID),
/// "UNABLE TO CONNECT" (no bus at all) and a 7F negative response (an ECU answered and refused)
/// lead to completely different UI messages and completely different retry strategies.
/// </remarks>
public enum ObdResponseKind
{
	/// <summary>A positive answer with a payload.</summary>
	Data,

	/// <summary>The adapter replied "NO DATA": the bus is fine, nothing answered this request.</summary>
	NoData,

	/// <summary>"UNABLE TO CONNECT" / "CAN ERROR" style: nothing answered at all.</summary>
	NoResponse,

	/// <summary>The adapter itself complained ("?", "ERROR"): usually a malformed AT command.</summary>
	Error,

	/// <summary>
	/// The ECU exists and explicitly refused (7F ...). <see cref="ObdResponse.Negative"/> carries the
	/// reason; this is NOT <see cref="NoData"/> and NOT a transport failure.
	/// </summary>
	Unsupported,

	/// <summary>"BUS INIT: ERROR", "BUS BUSY", "DATA ERROR": a physical layer problem.</summary>
	BusError,

	/// <summary>"SEARCHING..." - the adapter is still auto-detecting the protocol, the answer follows.</summary>
	Searching,

	/// <summary>Nothing but the prompt came back (e.g. after ATE0 swallowed its own echo).</summary>
	Prompt,
}

/// <summary>
/// One physical frame of an answer. With ATH1 on, several ECUs may answer the same request and each
/// line carries its own CAN header, e.g. "7E8" (engine) and "7E9" (gearbox).
/// </summary>
/// <param name="Header">The CAN header of the answering ECU, or null when headers are off.</param>
/// <param name="Bytes">The bytes of this frame, mode/PID echo included.</param>
public sealed record ObdFrame(string? Header, byte[] Bytes);

/// <summary>
/// The parsed outcome of a single request/response exchange with the adapter.
/// </summary>
/// <remarks>
/// Equality is reference based for <see cref="Data"/> and <see cref="Frames"/> because records
/// compare arrays by reference; compare payloads explicitly in tests.
/// </remarks>
public sealed record ObdResponse
{
	/// <summary>What kind of answer this is. Check this before touching <see cref="Data"/>.</summary>
	public required ObdResponseKind Kind { get; init; }

	/// <summary>
	/// The payload AFTER the mode echo (0x41 for mode 01) and the PID echo have been stripped.
	/// For "41 05 6A" this is a single byte 0x6A. Empty when there is no payload.
	/// </summary>
	public byte[] Data { get; init; } = [];

	/// <summary>The request mode, e.g. 0x01. Kept so a queued reading can be matched to its request.</summary>
	public byte Mode { get; init; }

	/// <summary>The request PID, or null for modes that take none (03, 04, 0A).</summary>
	public byte? Pid { get; init; }

	/// <summary>The untouched adapter text, for the AT log on the connection screen.</summary>
	public string RawText { get; init; } = string.Empty;

	/// <summary>Set when the ECU refused the request with 7F. Non-null means "the ECU exists".</summary>
	public NegativeResponse? Negative { get; init; }

	/// <summary>The CAN header of the answering ECU ("7E8") when ATH1 is on, otherwise null.</summary>
	public string? EcuHeader { get; init; }

	/// <summary>Every frame of the answer. Single-ECU answers carry zero or one entry.</summary>
	public IReadOnlyList<ObdFrame> Frames { get; init; } = [];

	/// <summary>True only for a positive answer with a payload.</summary>
	public bool IsSuccess => Kind == ObdResponseKind.Data;

	/// <summary>True when the request was refused by a real ECU (7F ...).</summary>
	public bool IsNegative => Negative is not null;

	/// <summary>
	/// True when something on the bus answered at all - a positive answer or an explicit refusal.
	/// This is the flag the ECU scanner uses: an ECU that says "no" still exists.
	/// </summary>
	public bool EcuResponded => IsSuccess || IsNegative;

	public static ObdResponse FromData(
		byte mode,
		byte? pid,
		byte[] data,
		string rawText,
		string? ecuHeader = null,
		IReadOnlyList<ObdFrame>? frames = null) => new()
		{
			Kind = ObdResponseKind.Data,
			Mode = mode,
			Pid = pid,
			Data = data,
			RawText = rawText,
			EcuHeader = ecuHeader,
			Frames = frames ?? [],
		};

	/// <summary>An ECU answered 7F. Carried as <see cref="ObdResponseKind.Unsupported"/> plus a reason.</summary>
	public static ObdResponse FromNegative(
		NegativeResponse negative,
		byte mode,
		byte? pid,
		string rawText,
		string? ecuHeader = null) => new()
		{
			Kind = ObdResponseKind.Unsupported,
			Mode = mode,
			Pid = pid,
			RawText = rawText,
			Negative = negative,
			EcuHeader = ecuHeader,
		};

	public static ObdResponse NoData(byte mode, byte? pid, string rawText) => new()
	{
		Kind = ObdResponseKind.NoData,
		Mode = mode,
		Pid = pid,
		RawText = rawText,
	};

	public static ObdResponse NoResponse(string rawText) => Status(ObdResponseKind.NoResponse, rawText);

	public static ObdResponse Error(string rawText) => Status(ObdResponseKind.Error, rawText);

	public static ObdResponse BusError(string rawText) => Status(ObdResponseKind.BusError, rawText);

	public static ObdResponse Searching(string rawText) => Status(ObdResponseKind.Searching, rawText);

	public static ObdResponse Prompt(string rawText) => Status(ObdResponseKind.Prompt, rawText);

	/// <summary>Payload-free outcome of any kind, e.g. for AT commands.</summary>
	public static ObdResponse Status(ObdResponseKind kind, string rawText, byte mode = 0, byte? pid = null) => new()
	{
		Kind = kind,
		Mode = mode,
		Pid = pid,
		RawText = rawText,
	};
}
