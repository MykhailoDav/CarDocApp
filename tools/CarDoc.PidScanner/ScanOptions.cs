using System.Globalization;
using CarDoc.Core.Oem;

namespace CarDoc.PidScanner;

/// <summary>
/// What the command line turned out to be: usable options, a reason they are not, or a plain
/// request for help.
/// </summary>
/// <remarks>
/// A result object rather than a TryParse with out parameters, because there are THREE outcomes and
/// not two, and they map to two different exit codes: a valid scan and an explicit --help both end
/// with 0, a bad argument ends with 1.
/// </remarks>
public sealed record ScanOptionsParseResult(ScanOptions? Options, string? Error, bool HelpRequested)
{
	public static ScanOptionsParseResult FromOptions(ScanOptions options) => new(options, null, false);

	public static ScanOptionsParseResult Invalid(string error) => new(null, error, false);

	public static ScanOptionsParseResult ShowHelp() => new(null, null, true);
}

/// <summary>
/// Everything the scanner was asked to do, parsed from argv.
/// </summary>
/// <remarks>
/// No third-party CLI package on purpose: this tool is also the guard rail proving that CarDoc.Core
/// builds and runs outside MAUI, so the fewer moving parts it drags in, the more that proof is worth.
/// </remarks>
public sealed record ScanOptions
{
	/// <summary>
	/// Legacy manufacturer specific "read local identifier". Its identifier is ONE byte, so the whole
	/// space is 00..FF - 256 requests, roughly fifteen seconds per module.
	/// </summary>
	public const byte LegacyService = 0x21;

	/// <summary>
	/// UDS ReadDataByIdentifier. Its identifier is TWO bytes, so the whole space is 0000..FFFF -
	/// 65536 requests, over an hour per module at 60 ms each. That is why the default window is small.
	/// </summary>
	public const byte UdsService = 0x22;

	/// <summary>What an ELM327 defaults to over SPP. A genuine FNIRSI adapter never needs another.</summary>
	public const int DefaultBaudRate = 38400;

	/// <summary>
	/// The bench adapter answers in roughly 56 ms. Sixty milliseconds between requests leaves it a
	/// breath; hammering it produces garbage answers that look like data and are not.
	/// </summary>
	public const int DefaultDelayMilliseconds = 60;

	/// <summary>Service 21 takes a single identifier byte, so its window is the whole byte space.</summary>
	const int legacyRangeFirst = 0x00;

	const int legacyRangeLast = 0xFF;

	/// <summary>
	/// Service 22 takes two bytes. Sweeping all 65536 of them on eight modules is nine hours, so the
	/// default is the low page and anything else is asked for explicitly with --range.
	/// </summary>
	const int udsRangeFirst = 0x0000;

	const int udsRangeLast = 0x00FF;

	const int maxIdentifier = 0xFFFF;

	const int maxLegacyIdentifier = 0xFF;

	/// <summary>The serial device the adapter is reachable at, e.g. /dev/tty.OBDII-SPPslave.</summary>
	public required string PortName { get; init; }

	/// <summary>Where the CSV goes. Null only with --probe-only, where there is nothing to log.</summary>
	public string? OutputPath { get; init; }

	public int BaudRate { get; init; } = DefaultBaudRate;

	/// <summary>The addresses to probe, and then to sweep. ATSH targets, not answering addresses.</summary>
	public IReadOnlyList<string> Headers { get; init; } = DefaultHeaders;

	/// <summary>
	/// True when --headers was given. A module that ignores the 22 F1 90 probe is normally skipped,
	/// but a human who named addresses explicitly meant them, so they are swept anyway.
	/// </summary>
	public bool HeadersSpecified { get; init; }

	/// <summary>0x21, 0x22 or both, in ascending order.</summary>
	public IReadOnlyList<byte> Services { get; init; } = DefaultServices;

	/// <summary>First identifier of the window, or null for the per-service default.</summary>
	public int? RangeFirst { get; init; }

	/// <summary>Last identifier of the window, inclusive, or null for the per-service default.</summary>
	public int? RangeLast { get; init; }

	public TimeSpan RequestDelay { get; init; } = TimeSpan.FromMilliseconds(DefaultDelayMilliseconds);

	/// <summary>Stop after the ECU probe: just find out which addresses are populated.</summary>
	public bool ProbeOnly { get; init; }

	/// <summary>
	/// The 11 bit addresses an OBD-II compliant car answers on. Taken from Core rather than retyped,
	/// so the tool and the app always probe the same set.
	/// </summary>
	public static IReadOnlyList<string> DefaultHeaders => UdsClient.DefaultEcuHeaders;

	/// <summary>Both manufacturer services; most cars answer one of them and refuse the other.</summary>
	public static IReadOnlyList<byte> DefaultServices { get; } = [LegacyService, UdsService];

	public static string UsageText =>
		"""
		CarDoc.PidScanner - hunts for undocumented OEM parameters on a live car.

		Usage:
		  CarDoc.PidScanner --port <device> --out <file.csv> [options]
		  CarDoc.PidScanner --port <device> --probe-only

		Required:
		  --port <device>     Serial device the paired adapter appears at.
		                      macOS: /dev/tty.OBDII-SPPslave   Linux: /dev/rfcomm0   Windows: COM5
		  --out <file.csv>    Where the scan log goes. Required unless --probe-only.

		Options:
		  --service 21|22     Which manufacturer service to sweep. Default: both.
		                      21 = read local identifier (one identifier byte).
		                      22 = UDS ReadDataByIdentifier (two identifier bytes).
		  --headers 7E0,7E1   Addresses to probe and sweep. Default: 7E0-7E7.
		  --range 0000-00FF   Identifier window. Four hex digits for service 22, two for service 21.
		                      A single value sweeps exactly one identifier. Defaults: 00-FF for
		                      service 21, 0000-00FF for service 22.
		  --delay 60          Milliseconds between requests. Default: 60. The adapter answers in
		                      about 56 ms and hammering it produces garbage.
		  --baud 38400        Serial speed. Default: 38400.
		  --probe-only        Stop after finding which modules answer; do not sweep.
		  --help              This text.

		Exit codes:
		  0 success (a cancelled scan still flushes what it found)
		  1 bad arguments
		  2 the serial port could not be opened
		  3 the ELM327 handshake failed
		  4 the scan itself failed

		Progress goes to stderr, the CSV to the file: stdout stays clean and pipeable.
		""";

	/// <summary>
	/// Parses argv. Accepts both "--port X" and "--port=X" because muscle memory differs per person.
	/// </summary>
	public static ScanOptionsParseResult Parse(string[] args)
	{
		ArgumentNullException.ThrowIfNull(args);

		string? port = null;
		string? output = null;
		var baudRate = DefaultBaudRate;
		var delayMilliseconds = DefaultDelayMilliseconds;
		var probeOnly = false;
		var headers = DefaultHeaders;
		var headersSpecified = false;
		var services = DefaultServices;
		int? rangeFirst = null;
		int? rangeLast = null;

		for (var index = 0; index < args.Length; index++)
		{
			var argument = args[index] ?? string.Empty;
			if (argument is "--help" or "-h" or "-?")
			{
				return ScanOptionsParseResult.ShowHelp();
			}

			if (argument == "--probe-only")
			{
				probeOnly = true;
				continue;
			}

			if (!argument.StartsWith("--", StringComparison.Ordinal))
			{
				return ScanOptionsParseResult.Invalid($"Unexpected argument '{argument}'.");
			}

			var separator = argument.IndexOf('=', StringComparison.Ordinal);
			var name = separator < 0 ? argument : argument[..separator];
			string? value;
			if (separator >= 0)
			{
				value = argument[(separator + 1)..];
			}
			else if (index + 1 < args.Length)
			{
				value = args[++index];
			}
			else
			{
				value = null;
			}

			if (string.IsNullOrWhiteSpace(value))
			{
				return ScanOptionsParseResult.Invalid($"'{name}' needs a value.");
			}

			switch (name)
			{
				case "--port":
					port = value.Trim();
					break;

				case "--out":
					output = value.Trim();
					break;

				case "--baud":
					if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out baudRate)
						|| baudRate <= 0)
					{
						return ScanOptionsParseResult.Invalid($"'{value}' is not a baud rate.");
					}

					break;

				case "--delay":
					if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out delayMilliseconds)
						|| delayMilliseconds < 0)
					{
						return ScanOptionsParseResult.Invalid($"'{value}' is not a delay in milliseconds.");
					}

					break;

				case "--headers":
				{
					var parsed = new List<string>();
					foreach (var token in SplitList(value))
					{
						var header = token.ToUpperInvariant();
						if (!IsCanHeader(header))
						{
							return ScanOptionsParseResult.Invalid(
								$"'{token}' is not a CAN header: expected three hex digits (7E0) or eight (18DA10F1), "
							+ "several of them separated by commas.");
						}

						if (!parsed.Contains(header))
						{
							parsed.Add(header);
						}
					}

					if (parsed.Count == 0)
					{
						return ScanOptionsParseResult.Invalid("--headers needs at least one CAN header.");
					}

					headers = parsed;
					headersSpecified = true;
					break;
				}

				case "--service":
				{
					var parsed = new List<byte>();
					foreach (var token in SplitList(value))
					{
						switch (token.ToUpperInvariant())
						{
							case "21":
								Add(parsed, LegacyService);
								break;

							case "22":
								Add(parsed, UdsService);
								break;

							case "BOTH":
							case "ALL":
								Add(parsed, LegacyService);
								Add(parsed, UdsService);
								break;

							default:
								return ScanOptionsParseResult.Invalid(
									$"'{token}' is not a manufacturer service: expected 21, 22 or both.");
						}
					}

					if (parsed.Count == 0)
					{
						return ScanOptionsParseResult.Invalid("--service needs 21, 22 or both.");
					}

					parsed.Sort();
					services = parsed;
					break;
				}

				case "--range":
				{
					var bounds = SplitRange(value);
					if (bounds.Length is 0 or > 2)
					{
						return ScanOptionsParseResult.Invalid(
							$"'{value}' is not an identifier range: expected 0000-00FF, 00-FF or a single value.");
					}

					if (!TryParseIdentifier(bounds[0], out var first))
					{
						return ScanOptionsParseResult.Invalid($"'{bounds[0]}' is not a hex identifier.");
					}

					var last = first;
					if (bounds.Length == 2 && !TryParseIdentifier(bounds[1], out last))
					{
						return ScanOptionsParseResult.Invalid($"'{bounds[1]}' is not a hex identifier.");
					}

					if (last < first)
					{
						return ScanOptionsParseResult.Invalid("--range is written low-high, e.g. 0000-00FF.");
					}

					rangeFirst = first;
					rangeLast = last;
					break;
				}

				default:
					return ScanOptionsParseResult.Invalid($"Unknown option '{name}'.");
			}
		}

		if (string.IsNullOrWhiteSpace(port))
		{
			return ScanOptionsParseResult.Invalid("--port is required, e.g. --port /dev/tty.OBDII-SPPslave.");
		}

		if (!probeOnly && string.IsNullOrWhiteSpace(output))
		{
			return ScanOptionsParseResult.Invalid("--out is required unless --probe-only is given.");
		}

		// A service 21 identifier is one byte, so a window that starts above 0xFF cannot be swept
		// with it at all. Saying so now is kinder than sweeping nothing and reporting success.
		if (services.Contains(LegacyService) && rangeFirst > maxLegacyIdentifier)
		{
			return ScanOptionsParseResult.Invalid(
				$"--range starts at {rangeFirst:X4}, but a service 21 identifier is one byte (00-FF). "
				+ "Narrow the range or ask for --service 22.");
		}

		return ScanOptionsParseResult.FromOptions(new ScanOptions
		{
			PortName = port,
			OutputPath = string.IsNullOrWhiteSpace(output) ? null : output,
			BaudRate = baudRate,
			Headers = headers,
			HeadersSpecified = headersSpecified,
			Services = services,
			RangeFirst = rangeFirst,
			RangeLast = rangeLast,
			RequestDelay = TimeSpan.FromMilliseconds(delayMilliseconds),
			ProbeOnly = probeOnly,
		});
	}

	/// <summary>
	/// The identifier window for one service, inclusive on both ends.
	/// </summary>
	/// <remarks>
	/// The same --range applies to both services, because a human sweeping "the low page" means the
	/// same thing either way. It is CLAMPED for service 21, whose identifier is a single byte: asking
	/// for 0000-01FF sweeps 00-FF there and the full window on service 22.
	/// </remarks>
	public (int First, int Last) RangeFor(byte service)
	{
		var isLegacy = service == LegacyService;
		var first = RangeFirst ?? (isLegacy ? legacyRangeFirst : udsRangeFirst);
		var last = RangeLast ?? (isLegacy ? legacyRangeLast : udsRangeLast);

		if (isLegacy)
		{
			first = Math.Min(first, maxLegacyIdentifier);
			last = Math.Min(last, maxLegacyIdentifier);
		}

		return (first, last);
	}

	/// <summary>How many requests one service costs on one module; used for the time estimate.</summary>
	public int RequestCountFor(byte service)
	{
		var (first, last) = RangeFor(service);
		return last - first + 1;
	}

	/// <summary>
	/// Every identifier of the window as adapter-ready hex: "0C" for service 21, "F190" for 22.
	/// </summary>
	/// <remarks>
	/// Lazy on purpose: a full service 22 sweep is 65536 strings and there is no reason to hold them
	/// all while the adapter plods through them at sixteen a second.
	/// </remarks>
	public IEnumerable<string> IdentifiersFor(byte service)
	{
		var (first, last) = RangeFor(service);
		for (var value = first; value <= last; value++)
		{
			yield return FormatIdentifier(service, value);
		}
	}

	/// <summary>Formats an identifier with the width its service uses: two nibbles for 21, four for 22.</summary>
	public static string FormatIdentifier(byte service, int identifier) =>
		identifier.ToString(service == LegacyService ? "X2" : "X4", CultureInfo.InvariantCulture);

	/// <summary>An 11 bit header prints as three hex digits ("7E0"), a 29 bit one as eight.</summary>
	static bool IsCanHeader(string header)
	{
		if (header.Length is not (3 or 8))
		{
			return false;
		}

		foreach (var character in header)
		{
			if (!Uri.IsHexDigit(character))
			{
				return false;
			}
		}

		return true;
	}

	static bool TryParseIdentifier(string text, out int identifier) =>
		int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out identifier)
		&& identifier >= 0
		&& identifier <= maxIdentifier;

	/// <summary>A comma (or space) separated list. Deliberately NOT split on '-': see SplitRange.</summary>
	static string[] SplitList(string value) =>
		value.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

	/// <summary>The two ends of a range. Only here does a '-' separate rather than belong.</summary>
	static string[] SplitRange(string value) =>
		value.Split(['-', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

	static void Add(List<byte> services, byte service)
	{
		if (!services.Contains(service))
		{
			services.Add(service);
		}
	}
}
