using System.Globalization;

namespace CarDoc.Core.Oem;

/// <summary>
/// Thrown when an OEM formula string cannot be turned into a decoder.
/// </summary>
/// <remarks>
/// This is deliberately a LOAD time failure. OEM definitions are data written by a human into
/// oem-parameters.json, and a typo there must be discovered when the catalog is loaded - not three
/// screens later while a gauge is being refreshed, where the only symptom would be a dead tile.
/// </remarks>
public sealed class OemFormulaException : Exception
{
	public OemFormulaException()
	{
	}

	public OemFormulaException(string message)
		: base(message)
	{
	}

	public OemFormulaException(string message, Exception innerException)
		: base(message, innerException)
	{
	}
}

/// <summary>
/// Turns the tiny expression language used by <see cref="OemPidDefinition.Formula"/> into a
/// <see cref="Func{T, TResult}"/> over the payload bytes.
/// </summary>
/// <remarks>
/// The language is deliberately minimal: the variables A, B, C and D (the first four bytes of the
/// value window), decimal literals, the four operators + - * / and parentheses. Nothing else.
/// <para>
/// Why not something more powerful: the formulas come from a JSON file that a human edits after the
/// PID scanner found something interesting, so the evaluator is an ATTACK SURFACE. There is no
/// eval, no reflection, no DataTable.Compute and no scripting engine here on purpose - a hand
/// written recursive descent parser can only ever produce arithmetic.
/// </para>
/// <para>
/// The compiled decoder is a composition of closures rather than a compiled
/// <see cref="System.Linq.Expressions.Expression"/> tree, because the app runs on Android where
/// runtime IL generation is not available under AOT.
/// </para>
/// </remarks>
public static class OemFormulaCompiler
{
	/// <summary>The variable letters, in payload order: A is the first byte of the value window.</summary>
	const string variables = "ABCD";

	/// <summary>Guards against a formula such as "((((((..." exhausting the stack at load time.</summary>
	const int maxDepth = 32;

	/// <summary>No honest OBD formula is anywhere near this long; a longer one is a mistake or worse.</summary>
	const int maxLength = 512;

	/// <summary>
	/// Compiles a formula over the bytes A, B, C, D.
	/// </summary>
	/// <param name="formula">For example "A-40" or "((256*A)+B)/4".</param>
	/// <returns>A decoder that takes the value window and returns the number it encodes.</returns>
	/// <exception cref="OemFormulaException">The formula is empty, malformed or uses anything outside the language.</exception>
	public static Func<byte[], double> Compile(string formula)
	{
		if (formula is null)
		{
			throw new ArgumentNullException(nameof(formula));
		}

		if (string.IsNullOrWhiteSpace(formula))
		{
			throw new OemFormulaException("An OEM formula must not be empty.");
		}

		if (formula.Length > maxLength)
		{
			throw new OemFormulaException($"An OEM formula must not be longer than {maxLength} characters.");
		}

		var parser = new Parser(formula);
		var node = parser.ParseExpression(0);
		parser.ExpectEnd();
		return node.Evaluate;
	}

	/// <summary>
	/// Compiles the complete decoder of one OEM parameter: the value window is cut out of the
	/// payload at <see cref="OemPidDefinition.ByteOffset"/>, the formula is applied to it and the
	/// result is scaled, exactly as documented on the definition (value = formula * Scale + Offset).
	/// </summary>
	/// <remarks>
	/// The payload handed to the returned decoder is the one an ECU answered with AFTER the service
	/// and identifier echo have been stripped, which is what <c>UdsResult.Data</c> already contains.
	/// </remarks>
	/// <exception cref="OemFormulaException">The definition is not usable; thrown when the catalog is loaded.</exception>
	public static Func<byte[], double> CompileDecoder(OemPidDefinition definition)
	{
		if (definition is null)
		{
			throw new ArgumentNullException(nameof(definition));
		}

		if (definition.Formula is null)
		{
			throw new OemFormulaException($"OEM parameter '{definition.Id}' has no formula.");
		}

		if (definition.ByteOffset < 0)
		{
			throw new OemFormulaException($"OEM parameter '{definition.Id}' has a negative byte offset.");
		}

		if (definition.ByteCount is < 1 or > 8)
		{
			throw new OemFormulaException($"OEM parameter '{definition.Id}' must read between 1 and 8 bytes, not {definition.ByteCount}.");
		}

		var formula = Compile(definition.Formula);
		var offset = definition.ByteOffset;
		var count = definition.ByteCount;
		var scale = definition.Scale;
		var zero = definition.Offset;
		var id = definition.Id;

		return payload =>
		{
			if (payload is null)
			{
				throw new ArgumentNullException(nameof(payload));
			}

			if (payload.Length < offset + count)
			{
				throw new ArgumentException(
					$"OEM parameter '{id}' needs {count} byte(s) at offset {offset}, but the payload is {payload.Length} byte(s) long.",
					nameof(payload));
			}

			var window = payload[offset..(offset + count)];
			return (formula(window) * scale) + zero;
		};
	}

	static Node Constant(double value) => new(_ => value, value);

	static Node Negate(Node node)
	{
		if (node.Constant is { } constant)
		{
			return Constant(-constant);
		}

		var inner = node.Evaluate;
		return new Node(bytes => -inner(bytes), null);
	}

	static Node Combine(Node left, Node right, char op)
	{
		// Dividing by a literal zero is a typo in the JSON, so it is rejected while the catalog is
		// loaded. Dividing by a BYTE that happens to be zero is a perfectly normal runtime
		// condition and yields an IEEE infinity, which the UI can spot with double.IsFinite.
		if (op == '/' && right.Constant is { } divisor && divisor == 0d)
		{
			throw new OemFormulaException("An OEM formula must not divide by a constant zero.");
		}

		if (left.Constant is { } leftConstant && right.Constant is { } rightConstant)
		{
			return Constant(Apply(op, leftConstant, rightConstant));
		}

		// Copy the delegates into locals: capturing the Node structs themselves would be correct
		// too, but this keeps each closure down to the two delegates it actually needs.
		var lhs = left.Evaluate;
		var rhs = right.Evaluate;
		return op switch
		{
			'+' => new Node(bytes => lhs(bytes) + rhs(bytes), null),
			'-' => new Node(bytes => lhs(bytes) - rhs(bytes), null),
			'*' => new Node(bytes => lhs(bytes) * rhs(bytes), null),
			'/' => new Node(bytes => lhs(bytes) / rhs(bytes), null),
			_ => throw new OemFormulaException($"Unknown operator '{op}' in an OEM formula."),
		};
	}

	static double Apply(char op, double left, double right) => op switch
	{
		'+' => left + right,
		'-' => left - right,
		'*' => left * right,
		'/' => left / right,
		_ => throw new OemFormulaException($"Unknown operator '{op}' in an OEM formula."),
	};

	static double ReadByte(byte[] payload, int index, char name)
	{
		if (payload is null)
		{
			throw new ArgumentNullException(nameof(payload));
		}

		if (index >= payload.Length)
		{
			throw new ArgumentException(
				$"The formula uses '{name}' (byte {index + 1}) but only {payload.Length} byte(s) were supplied.",
				nameof(payload));
		}

		return payload[index];
	}

	/// <summary>
	/// One node of the parsed formula: how to evaluate it, plus its value when it is constant.
	/// </summary>
	/// <remarks>
	/// Carrying the constant along is what makes "A/0" fail at load time instead of quietly
	/// returning infinity on the dashboard, and it folds "(256*A+B)/4" down to two operations.
	/// </remarks>
	readonly record struct Node(Func<byte[], double> Evaluate, double? Constant);

	/// <summary>Recursive descent over expr := term (('+'|'-') term)*, term := factor (('*'|'/') factor)*.</summary>
	sealed class Parser
	{
		readonly string text;
		int position;

		internal Parser(string text)
		{
			this.text = text;
		}

		internal Node ParseExpression(int depth)
		{
			var left = ParseTerm(depth);
			while (true)
			{
				SkipWhitespace();
				var op = Peek();
				if (op is not ('+' or '-'))
				{
					return left;
				}

				position++;
				left = Combine(left, ParseTerm(depth), op);
			}
		}

		/// <summary>Everything must be consumed: "A; DROP" parses as "A" and then has to be rejected.</summary>
		internal void ExpectEnd()
		{
			SkipWhitespace();
			if (position < text.Length)
			{
				throw new OemFormulaException(
					$"Unexpected character '{text[position]}' at position {position} of the OEM formula '{text}'.");
			}
		}

		Node ParseTerm(int depth)
		{
			var left = ParseFactor(depth);
			while (true)
			{
				SkipWhitespace();
				var op = Peek();
				if (op is not ('*' or '/'))
				{
					return left;
				}

				position++;
				left = Combine(left, ParseFactor(depth), op);
			}
		}

		Node ParseFactor(int depth)
		{
			if (depth > maxDepth)
			{
				throw new OemFormulaException($"An OEM formula must not nest deeper than {maxDepth} levels.");
			}

			SkipWhitespace();
			var current = Peek();
			switch (current)
			{
				case '\0':
					throw new OemFormulaException($"The OEM formula '{text}' ends unexpectedly.");

				case '+':
					position++;
					return ParseFactor(depth + 1);

				case '-':
					position++;
					return Negate(ParseFactor(depth + 1));

				case '(':
					position++;
					var inner = ParseExpression(depth + 1);
					SkipWhitespace();
					if (Peek() != ')')
					{
						throw new OemFormulaException($"A '(' is never closed in the OEM formula '{text}'.");
					}

					position++;
					return inner;

				default:
					if (char.IsAsciiDigit(current) || current == '.')
					{
						return ParseNumber();
					}

					if (char.IsAsciiLetter(current))
					{
						return ParseVariable();
					}

					throw new OemFormulaException(
						$"Unexpected character '{current}' at position {position} of the OEM formula '{text}'.");
			}
		}

		Node ParseNumber()
		{
			var start = position;
			var seenSeparator = false;
			while (position < text.Length)
			{
				var current = text[position];
				if (char.IsAsciiDigit(current))
				{
					position++;
					continue;
				}

				if (current == '.' && !seenSeparator)
				{
					seenSeparator = true;
					position++;
					continue;
				}

				break;
			}

			var literal = text[start..position];

			// Invariant culture always: the JSON is written with a dot, whatever the phone locale is.
			if (!double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
			{
				throw new OemFormulaException($"'{literal}' is not a number in the OEM formula '{text}'.");
			}

			return Constant(value);
		}

		Node ParseVariable()
		{
			var start = position;
			while (position < text.Length && char.IsAsciiLetter(text[position]))
			{
				position++;
			}

			// A run of letters is read as ONE token so that "System" or "AB" is rejected outright
			// instead of being read as A followed by something the parser then trips over.
			var name = text[start..position];
			var index = name.Length == 1 ? variables.IndexOf(char.ToUpperInvariant(name[0])) : -1;
			if (index < 0)
			{
				throw new OemFormulaException(
					$"'{name}' is not a valid variable in the OEM formula '{text}'; only A, B, C and D are allowed.");
			}

			var letter = variables[index];
			return new Node(bytes => ReadByte(bytes, index, letter), null);
		}

		void SkipWhitespace()
		{
			while (position < text.Length && char.IsWhiteSpace(text[position]))
			{
				position++;
			}
		}

		char Peek() => position < text.Length ? text[position] : '\0';
	}
}
