using System.Globalization;
using System.Text;
using Cyber.Compiler.Syntax;
using System.Runtime.CompilerServices;

namespace Cyber.Compiler.Compilation;

/// <summary>
/// Formats Cyber diagnostics for humans and editor terminals using one-based
/// line/column coordinates. The first line intentionally follows the familiar
/// MSBuild form: path(line,column): severity: message.
/// </summary>
public static class CyberDiagnosticFormatter {
	private static readonly ConditionalWeakTable<string, SourceText> SourceCache = new();
	public static string Format(
		CyberCompilationDiagnostic diagnostic,
		bool includeSourceExcerpt = true,
		Func<string, string?>? sourceProvider = null) {
		var text = sourceProvider?.Invoke(diagnostic.FilePath);
		if (text is null && File.Exists(diagnostic.FilePath)) {
			try {
				text = File.ReadAllText(diagnostic.FilePath);
			} catch (IOException) {
				// Diagnostics must remain printable even when a source disappears
				// between compilation and formatting.
			} catch (UnauthorizedAccessException) {
			}
		}

		var severity = diagnostic.Severity.ToString().ToLowerInvariant();
		var severityWithCode = string.IsNullOrWhiteSpace(diagnostic.Code)
			? severity
			: $"{severity} {diagnostic.Code}";
		if (text is null || (diagnostic.Span.Start == 0 && diagnostic.Span.Length == 0))
			return $"{diagnostic.FilePath}: {severityWithCode}: {diagnostic.Message}";

		var location = GetLocation(text, diagnostic.Span);
		var firstLine = $"{diagnostic.FilePath}({location.Line},{location.Column}): {severityWithCode}: {diagnostic.Message}";
		if (!includeSourceExcerpt)
			return firstLine;

		var lineText = GetLineText(text, location.LineStart, location.LineEnd);
		var expandedLine = ExpandTabs(lineText);
		var prefix = lineText[..Math.Clamp(location.ZeroBasedColumn, 0, lineText.Length)];
		var visualColumn = ExpandTabs(prefix).Length;

		var highlightCharacters = location.HighlightLengthOnLine;
		var highlightSource = lineText.Substring(
			Math.Clamp(location.ZeroBasedColumn, 0, lineText.Length),
			Math.Clamp(highlightCharacters, 0, Math.Max(0, lineText.Length - location.ZeroBasedColumn)));
		var visualHighlightLength = Math.Max(1, ExpandTabs(highlightSource).Length);

		var lineNumberText = location.Line.ToString(CultureInfo.InvariantCulture);
		var gutter = new string(' ', lineNumberText.Length);
		var builder = new StringBuilder(firstLine.Length + expandedLine.Length + 64);
		builder.AppendLine(firstLine);
		builder.Append("  ").Append(lineNumberText).Append(" | ").AppendLine(expandedLine);
		builder.Append("  ").Append(gutter).Append(" | ")
			.Append(' ', visualColumn)
			.Append('^');
		if (visualHighlightLength > 1)
			builder.Append('~', visualHighlightLength - 1);
		return builder.ToString();
	}

	public static CyberDiagnosticLocation GetLocation(string text, TextSpan span) {
		var boundedStart = Math.Clamp(span.Start, 0, text.Length);
		var boundedEnd = Math.Clamp(span.End, boundedStart, text.Length);
		var source = SourceCache.GetValue(text, static value => new SourceText(value));
		var lineIndex = source.GetLineIndex(boundedStart);
		var (lineStart, lineEnd) = source.GetLineBounds(lineIndex);
		var line = lineIndex + 1;

		var zeroBasedColumn = Math.Clamp(boundedStart - lineStart, 0, Math.Max(0, lineEnd - lineStart));
		var endOnLine = Math.Min(boundedEnd, lineEnd);
		var highlightLength = Math.Max(1, endOnLine - boundedStart);

		return new CyberDiagnosticLocation(
			Line: line,
			Column: zeroBasedColumn + 1,
			ZeroBasedColumn: zeroBasedColumn,
			LineStart: lineStart,
			LineEnd: lineEnd,
			HighlightLengthOnLine: highlightLength);
	}

	private static string GetLineText(string text, int start, int end) =>
		start >= end ? string.Empty : text[start..end];

	private static string ExpandTabs(string text, int tabWidth = 4) {
		if (!text.Contains('\t')) return text;
		var builder = new StringBuilder(text.Length);
		var column = 0;
		foreach (var ch in text) {
			if (ch != '\t') {
				builder.Append(ch);
				column++;
				continue;
			}

			var spaces = tabWidth - (column % tabWidth);
			builder.Append(' ', spaces);
			column += spaces;
		}
		return builder.ToString();
	}
}

public readonly record struct CyberDiagnosticLocation(
	int Line,
	int Column,
	int ZeroBasedColumn,
	int LineStart,
	int LineEnd,
	int HighlightLengthOnLine);
