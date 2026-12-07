using Cyber.Compiler.Lowering;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	/// <summary>
	/// The same target-dependent layout query is used in constant evaluation and
	/// function lowering. In particular, sizeof is never measured using the
	/// compiler host's pointer size or the layout of a managed C# object.
	/// </summary>
	private static bool IsLayoutQuery(CallExpressionSyntax call) =>
		call.Target is NameExpressionSyntax { Name: "sizeof" or "alignof" or "offsetof" };

	private CompileTimeConstantValue? EvaluateLayoutQuery(
		string filePath, CallExpressionSyntax call,
		IReadOnlyDictionary<string, ResolvedType>? substitutions = null) {
		if (call.Target is not NameExpressionSyntax name || !IsLayoutQuery(call))
			return null;

		var hasGenericType = call.TypeArguments is { Count: > 0 };
		TypeSyntax? typeSyntax = null;
		ExpressionSyntax? memberExpression = null;
		if (hasGenericType) {
			if (call.TypeArguments!.Count != 1 || call.Arguments.Count != (name.Name == "offsetof" ? 1 : 0))
				return ConstantError(filePath, call.Span, $"{name.Name}<T> requires one type argument and {(name.Name == "offsetof" ? "one field name" : "no value arguments")}.");
			typeSyntax = call.TypeArguments[0];
			if (name.Name == "offsetof") memberExpression = call.Arguments[0];
		} else if (call.Arguments.Count == (name.Name == "offsetof" ? 2 : 1)
			&& call.Arguments[0] is NameExpressionSyntax typeName) {
			typeSyntax = new NamedTypeSyntax(typeName.Name, [], typeName.Span);
			if (name.Name == "offsetof") memberExpression = call.Arguments[1];
		} else {
			return ConstantError(filePath, call.Span,
				name.Name == "offsetof"
					? "offsetof(Type, \"field\") or offsetof<Type>(\"field\") requires a C ABI type and a literal field name."
					: $"{name.Name}(Type) or {name.Name}<Type>() requires a compile-time type argument.");
		}

		var semantic = ResolveSemanticType(filePath, typeSyntax!, allowVoid: false, substitutions);
		if (semantic is null) return null;
		if (name.Name == "offsetof") {
			if (semantic.CAbiType is not { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } aggregate)
				return ConstantError(filePath, typeSyntax!.Span,
					$"offsetof requires a [Layout(.C)] struct or union; '{semantic.Key}' is not one.");
			if (memberExpression is not LiteralExpressionSyntax { Value: string fieldName })
				return ConstantError(filePath, memberExpression!.Span,
					"offsetof requires a string-literal field name.");
			if (aggregate.LayoutBuilding && !aggregate.LayoutBuilt)
				return ConstantError(filePath, call.Span,
					$"Circular layout dependency: offsetof({aggregate.Key}) is evaluated while its fields are being laid out.");
			BuildCAbiTypeLayout(aggregate);
			var field = aggregate.FindField(fieldName);
			if (field is null)
				return ConstantError(filePath, memberExpression.Span,
					$"C ABI type '{aggregate.Key}' has no field '{fieldName}'.");
			return new CompileTimeConstantValue(new ResolvedType(CyberLowType.Usize, "usize"),
				CyberLowValue.Usize((ulong)field.Offset), null);
		}

		int bytes;
		if (semantic.CAbiType is { } cType) {
			if (cType.LayoutBuilding && !cType.LayoutBuilt)
				return ConstantError(filePath, call.Span,
					$"Circular layout dependency: {name.Name}({cType.Key}) is evaluated while its fields are being laid out.");
			BuildCAbiTypeLayout(cType);
			bytes = name.Name == "sizeof" ? cType.Size : cType.Alignment;
		} else {
			// For non-C Cyber objects the existing Low IR representation is
			// pointer-sized. Preserve that meaning for generic sizeof(T) used by
			// source-owned Span/Memory instead of pretending it is a C field ABI.
			bytes = CAbiScalarSize(semantic.LowType);
		}
		if (bytes <= 0)
			return ConstantError(filePath, call.Span, $"Cannot determine native layout of '{semantic.Key}'.");
		return new CompileTimeConstantValue(new ResolvedType(CyberLowType.Usize, "usize"),
			CyberLowValue.Usize((ulong)bytes), null);
	}
}
