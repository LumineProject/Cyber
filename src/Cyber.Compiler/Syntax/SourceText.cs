namespace Cyber.Compiler.Syntax;

/// <summary>Immutable source snapshot with a precomputed line-start index.</summary>
public sealed class SourceText {
	private readonly int[] _lineStarts;

	public SourceText(string text) {
		Text = text ?? string.Empty;
		var starts = new List<int> { 0 };
		for (var i = 0; i < Text.Length; i++)
			if (Text[i] == '\n' && i + 1 <= Text.Length) starts.Add(i + 1);
		_lineStarts = starts.ToArray();
	}

	public string Text { get; }
	public IReadOnlyList<int> LineStarts => _lineStarts;
	public int LineCount => _lineStarts.Length;

	public int GetLineIndex(int position) {
		position = Math.Clamp(position, 0, Text.Length);
		var index = Array.BinarySearch(_lineStarts, position);
		return index >= 0 ? index : ~index - 1;
	}

	public (int Start, int End) GetLineBounds(int lineIndex) {
		if ((uint)lineIndex >= (uint)_lineStarts.Length) throw new ArgumentOutOfRangeException(nameof(lineIndex));
		var start = _lineStarts[lineIndex];
		var end = lineIndex + 1 < _lineStarts.Length ? _lineStarts[lineIndex + 1] - 1 : Text.Length;
		if (end > start && Text[end - 1] == '\r') end--;
		return (start, end);
	}
}
