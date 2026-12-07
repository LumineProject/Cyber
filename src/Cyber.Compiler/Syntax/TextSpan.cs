namespace Cyber.Compiler.Syntax;

/// <summary>
/// Half-open range [Start, End) in the original source text.
/// </summary>
public readonly record struct TextSpan(int Start, int Length) {
	public int End => Start + Length;

	public bool IsEmpty => Length == 0;

	public static TextSpan FromBounds(int start, int end) {
		ArgumentOutOfRangeException.ThrowIfNegative(start);
		if (end < start)
			throw new ArgumentOutOfRangeException(nameof(end), "End must be greater than or equal to start.");

		return new TextSpan(start, end - start);
	}

	public bool Contains(int position) => position >= Start && position < End;

	public bool Contains(TextSpan span) => span.Start >= Start && span.End <= End;

	public bool OverlapsWith(TextSpan span) => Start < span.End && span.Start < End;

	public override string ToString() => $"[{Start}..{End})";
}
