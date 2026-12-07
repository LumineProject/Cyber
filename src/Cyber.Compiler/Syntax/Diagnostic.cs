namespace Cyber.Compiler.Syntax;

/// <summary>
/// A lexer/parser diagnostic associated with a source span.
/// </summary>
public sealed record Diagnostic(TextSpan Span, string Message) {
	public override string ToString() => $"{Span}: {Message}";
}
