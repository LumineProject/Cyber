namespace Cyber.Compiler.Syntax;

internal abstract record InterpolatedStringTokenPart(TextSpan Span);
internal sealed record InterpolatedStringTextTokenPart(string Text, TextSpan Span) : InterpolatedStringTokenPart(Span);
internal sealed record InterpolatedStringExpressionTokenPart(string Text,
	TextSpan Span) : InterpolatedStringTokenPart(Span);
internal sealed record InterpolatedStringTokenValue(IReadOnlyList<InterpolatedStringTokenPart> Parts);
