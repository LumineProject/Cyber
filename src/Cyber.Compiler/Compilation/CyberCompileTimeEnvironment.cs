using Cyber.Compiler.Project;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

/// <summary>
/// Small deterministic evaluator used only for target/feature conditional compilation.
/// It intentionally accepts a narrow, side-effect-free expression subset.
/// </summary>
internal sealed class CyberCompileTimeEnvironment {
	private readonly CyberProject _project;
	private readonly CyberTargetInfo _target;

	public CyberCompileTimeEnvironment(CyberProject project) {
		_project = project;
		_target = CyberTargetDataModel.Resolve(project.Target);
	}

	public bool EvaluateCondition(ExpressionSyntax expression, string filePath,
		IList<CyberCompilationDiagnostic> diagnostics) {
		try {
			var value = Evaluate(expression);
			if (value is bool result) return result;
			throw new InvalidDataException("compile-time condition must evaluate to bool");
		} catch (InvalidDataException ex) {
			diagnostics.Add(new CyberCompilationDiagnostic(
				filePath,
				expression.Span,
				$"Invalid compile-time condition: {ex.Message}. Supported inputs are target.os/arch/cpu/pointerSize/endian/debug/runtime, target.features.<isa-feature> and features.<project-feature>."));
			return false;
		}
	}

	private object Evaluate(ExpressionSyntax expression) => expression switch {
		ParenthesizedExpressionSyntax p => Evaluate(p.Expression),
		OverflowModeExpressionSyntax mode => Evaluate(mode.Expression),
		LiteralExpressionSyntax { Value: bool b } => b,
		LiteralExpressionSyntax { Value: ulong u } => u,
		LiteralExpressionSyntax { Value: long i } => i,
		LiteralExpressionSyntax { Value: string text } => text,
		ContextualNameExpressionSyntax contextual => contextual.Name.ToLowerInvariant(),
		NameExpressionSyntax { Name: "true" } => true,
		NameExpressionSyntax { Name: "false" } => false,
		UnaryExpressionSyntax { OperatorKind: SyntaxKind.BangToken } unary => !RequireBool(Evaluate(unary.Operand)),
		BinaryExpressionSyntax binary => EvaluateBinary(binary),
		MemberAccessExpressionSyntax member => EvaluateMember(member),
		_ => throw new InvalidDataException($"expression '{expression.GetType().Name}' is not compile-time target/feature syntax")
	};

	private bool EvaluateBinary(BinaryExpressionSyntax binary) {
		if (binary.OperatorKind == SyntaxKind.AmpersandAmpersandToken)
			return RequireBool(Evaluate(binary.Left)) && RequireBool(Evaluate(binary.Right));
		if (binary.OperatorKind == SyntaxKind.PipePipeToken)
			return RequireBool(Evaluate(binary.Left)) || RequireBool(Evaluate(binary.Right));

		var left = Evaluate(binary.Left);
		var right = Evaluate(binary.Right);
		return binary.OperatorKind switch {
			SyntaxKind.EqualsEqualsToken => ScalarEquals(left, right),
			SyntaxKind.BangEqualsToken => !ScalarEquals(left, right),
			SyntaxKind.LessToken => OrderedCompare(left, right) < 0,
			SyntaxKind.LessEqualsToken => OrderedCompare(left, right) <= 0,
			SyntaxKind.GreaterToken => OrderedCompare(left, right) > 0,
			SyntaxKind.GreaterEqualsToken => OrderedCompare(left, right) >= 0,
			_ => throw new InvalidDataException($"operator '{binary.OperatorKind}' is not allowed in compile-time target conditions")
		};
	}

	private object EvaluateMember(MemberAccessExpressionSyntax member) {
		if (member.NullConditional)
			throw new InvalidDataException("null-conditional access is not valid in compile-time target conditions");

		if (member.Target is NameExpressionSyntax { Name: "features" })
			return _project.FeatureEnabled(member.Member);

		if (member.Target is MemberAccessExpressionSyntax {
				NullConditional: false,
				Target: NameExpressionSyntax { Name: "target" },
				Member: "features"
			})
			return TargetFeatureEnabled(member.Member);

		if (member.Target is not NameExpressionSyntax { Name: "target" })
			throw new InvalidDataException("only target.<property>, target.features.<isa-feature> and features.<project-feature> member access is available");

		return member.Member switch {
			"os" => TargetOs(),
			"arch" => TargetArch(),
			"cpu" => TargetCpu(),
			"pointerSize" => TargetPointerSize(),
			"endian" => TargetEndian(),
			"debug" => _project.Optimization == CyberOptimizationLevel.Debug,
			"runtime" => _project.Target.Runtime == CyberRuntimeTarget.Native ? "native" : "lumine",
			_ => throw new InvalidDataException($"unknown target property '{member.Member}'")
		};
	}

	private string TargetOs() => _target.OperatingSystem;

	private string TargetArch() => _target.Architecture;

	private string TargetCpu() => _target.Cpu;

	private bool TargetFeatureEnabled(string requested) => _target.FeatureEnabled(requested);

	private string TargetEndian() => _target.Endian;

	private ulong TargetPointerSize() => (ulong)CyberTargetDataModel.PointerBytes(_project.Target);

	private static bool RequireBool(object value) =>
		value is bool b ? b : throw new InvalidDataException($"expected bool, got {value.GetType().Name}");

	private static int OrderedCompare(object left, object right) {
		if (TryUInt64(left, out var lu) && TryUInt64(right, out var ru))
			return lu.CompareTo(ru);
		if (left is string ls && right is string rs && TryCpuRank(ls, out var lr) && TryCpuRank(rs, out var rr))
			return lr.CompareTo(rr);
		throw new InvalidDataException("ordered compile-time comparison is supported for integers and recognized CPU generations (i386/i486/i586/i686/x86_64/x86_64_v2/v3/v4)");
	}

	private static bool TryCpuRank(string value, out int rank) {
		var normalized = value.Trim().TrimStart('.').Replace('-', '_').ToLowerInvariant();
		rank = normalized switch {
			"i386" => 3,
			"i486" => 4,
			"i586" => 5,
			"i686" => 6,
			"x86_64" or "x64" or "amd64" => 64,
			"x86_64_v2" => 65,
			"x86_64_v3" => 66,
			"x86_64_v4" => 67,
			_ => -1
		};
		return rank >= 0;
	}

	private static bool ScalarEquals(object left, object right) {
		if (left is string ls && right is string rs)
			return string.Equals(ls, rs, StringComparison.OrdinalIgnoreCase);
		if (TryUInt64(left, out var lu) && TryUInt64(right, out var ru))
			return lu == ru;
		if (left is bool lb && right is bool rb)
			return lb == rb;
		return Equals(left, right);
	}

	private static bool TryUInt64(object value, out ulong result) {
		switch (value) {
			case byte b: result = b;
			return true;
			case ushort s: result = s;
			return true;
			case uint i: result = i;
			return true;
			case ulong l: result = l;
			return true;
			case sbyte b when b >= 0: result = (ulong)b;
			return true;
			case short s when s >= 0: result = (ulong)s;
			return true;
			case int i when i >= 0: result = (ulong)i;
			return true;
			case long l when l >= 0: result = (ulong)l;
			return true;
			default: result = 0;
			return false;
		}
	}
}
