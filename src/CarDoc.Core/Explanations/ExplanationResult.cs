using System.Diagnostics.CodeAnalysis;

namespace CarDoc.Core.Explanations;

/// <summary>
/// Every way an explanation can fail, as the screen needs to tell them apart. Technical causes
/// (socket errors, HTTP codes, JSON exceptions) are mapped onto these and go no further.
/// </summary>
public enum ExplanationErrorKind
{
	/// <summary>The code is malformed. Retrying the same input is pointless; the user must fix it.</summary>
	InvalidInput,

	/// <summary>The backend could not be reached at all: wrong address, no Wi-Fi, server down.</summary>
	NoConnection,

	/// <summary>The backend, or the AI behind it, did not answer in time.</summary>
	Timeout,

	/// <summary>The backend is up but the AI is not: no key, quota, upstream outage.</summary>
	AiUnavailable,

	/// <summary>An answer arrived but cannot be shown: malformed JSON, unknown enum, missing text.</summary>
	InvalidResponse,

	/// <summary>Any other backend failure (500 and friends).</summary>
	Server,
}

/// <summary>A failure with a sentence that is safe to show to the driver as is.</summary>
public sealed record ExplanationFailure(ExplanationErrorKind Kind, string Message)
{
	/// <summary>Everything except bad input can succeed on a second attempt with the same code.</summary>
	public bool CanRetry => Kind != ExplanationErrorKind.InvalidInput;
}

/// <summary>Either an explanation or a failure, never both and never neither.</summary>
public sealed class ExplanationResult
{
	ExplanationResult(DtcExplanation? value, ExplanationFailure? failure)
	{
		Value = value;
		Failure = failure;
	}

	public DtcExplanation? Value { get; }

	public ExplanationFailure? Failure { get; }

	[MemberNotNullWhen(true, nameof(Value))]
	[MemberNotNullWhen(false, nameof(Failure))]
	public bool IsSuccess => Value is not null;

	public static ExplanationResult Success(DtcExplanation value)
	{
		ArgumentNullException.ThrowIfNull(value);
		return new ExplanationResult(value, null);
	}

	public static ExplanationResult Fail(ExplanationErrorKind kind, string message)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(message);
		return new ExplanationResult(null, new ExplanationFailure(kind, message));
	}
}
