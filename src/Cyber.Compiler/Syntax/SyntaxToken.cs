namespace Cyber.Compiler.Syntax;

/// <summary>
/// A lexical token and its location in the original source text. Lexer-created tokens keep
/// only the source snapshot + span; Text is materialized lazily when a consumer actually asks
/// for it. Synthetic/parser tokens may still carry explicit text.
/// </summary>
public sealed record SyntaxToken {
	private readonly string? _explicitText;
	private readonly SourceText? _source;

	public SyntaxToken(
		SyntaxKind kind,
		TextSpan span,
		string text,
		object? value = null,
		bool IsMissing = false) {
		Kind = kind;
		Span = span;
		_explicitText = text ?? string.Empty;
		Value = value;
		this.IsMissing = IsMissing;
	}

	internal SyntaxToken(
		SyntaxKind kind,
		TextSpan span,
		SourceText source,
		object? value = null,
		bool IsMissing = false) {
		Kind = kind;
		Span = span;
		_source = source;
		Value = value;
		this.IsMissing = IsMissing;
	}

	public SyntaxKind Kind { get; init; }
	public TextSpan Span { get; init; }
	public string Text => _explicitText ?? _source!.Text.Substring(Span.Start, Span.Length);
	public object? Value { get; init; }
	public bool IsMissing { get; init; }
	public int Position => Span.Start;
}
