namespace Cyber.Compiler.Lowering;

/// <summary>
/// Optional source-level metadata carried beside Low IR while compiling. It is
/// never required for execution and is serialized only when CYLIB debug info is
/// explicitly requested.
/// </summary>
public enum CyberLowDebugValueKind : byte {
	Parameter = 1,
	Local = 2,
	Catch = 3,
	Pattern = 4
}

public sealed record CyberLowDebugValue(
	int ValueId,
	string Name,
	string Type,
	CyberLowDebugValueKind Kind,
	int SourceStart,
	int SourceLength);

public sealed record CyberLowSequencePoint(int Pc, int SourceStart, int SourceLength);

public sealed record CyberLowFunctionDebugInfo(
	string DisplayName,
	string SourcePath,
	int SourceStart,
	int SourceLength,
	IReadOnlyList<CyberLowDebugValue> Values,
	IReadOnlyList<CyberLowSequencePoint> SequencePoints,
	// Signature at Cyber's semantic type level, including parameter passing modes.
	// Distinguishes overloads that all lower to the same ABI (e.g. Span<T> vs ReadOnlySpan<T>).
	string? OverloadKey = null);
