using Cyber.Compiler.Lowering;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	private void RejectPlacementOnUnbackedStorage(string filePath, IReadOnlyList<AttributeSyntax> attributes) {
		foreach (var attribute in attributes) {
			if (attribute.Name is "Section" or "Align" or "ThreadLocal" or "Packed" or "Pack")
				Add(filePath, attribute.Span,
					$"[{attribute.Name}] requires actual module/static variable storage; const, type and instance-field declarations are not supported.");
		}
	}

	/// <summary>
	/// Per-declaration native placement. Validation happens at the source boundary so
	/// non-LLVM backends cannot silently drop storage/ABI guarantees.
	/// </summary>
	private CyberNativePlacement? ReadNativePlacement(
		string filePath, IReadOnlyList<AttributeSyntax> attributes, bool allowThreadLocal) {
		string? section = null;
		int alignment = 0;
		bool threadLocal = false;
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var attribute in attributes) {
			if (attribute.Name is "Packed" or "Pack") {
				Add(filePath, attribute.Span,
					$"[{attribute.Name}] applies only to [Layout(.C)] struct/union types, not global variables or functions.");
				continue;
			}
			if (attribute.Name is not ("Section" or "Align" or "ThreadLocal")) continue;
			if (!seen.Add(attribute.Name)) {
				Add(filePath, attribute.Span, $"Duplicate native [{attribute.Name}] attribute.");
				continue;
			}
			if (!_project.Target.IsNativeLlvm) {
				Add(filePath, attribute.Span,
					$"[{attribute.Name}] requires a native LLVM target; it has no Lumine VM equivalent.");
				continue;
			}
			switch (attribute.Name) {
				case "Section":
					if (attribute.Arguments.Count != 1 ||
						attribute.Arguments[0] is not LiteralExpressionSyntax { Value: string value } ||
						string.IsNullOrWhiteSpace(value) || value.Length > 255 ||
						value.Any(char.IsControl)) {
						Add(filePath, attribute.Span,
							"[Section] requires one nonempty string literal (at most 255 characters, no control characters).");
						break;
					}
					section = value;
					break;
				case "Align":
					if (attribute.Arguments.Count != 1) {
						Add(filePath, attribute.Span, "[Align] requires one constant power-of-two byte alignment.");
						break;
					}
					var constant = EvaluateConstantExpression(filePath, attribute.Arguments[0], null);
					var size = constant?.Scalar;
					if (size is not { } number || number.Type is not (
							CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64
							or CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64
							or CyberLowType.Isize or CyberLowType.Usize)
						|| number.Bits is < 1 or > 1048576 ||
						(number.Bits & (number.Bits - 1)) != 0) {
						Add(filePath, attribute.Span,
							"[Align] requires a compile-time integer power of two between 1 and 1048576 bytes.");
						break;
					}
					alignment = (int)number.Bits;
					break;
				case "ThreadLocal":
					if (!allowThreadLocal || attribute.Arguments.Count != 0) {
						Add(filePath, attribute.Span,
							"[ThreadLocal] is valid only on mutable/immutable module or static fields, with no arguments.");
						break;
					}
					threadLocal = true;
					break;
			}
		}
		return section is not null || alignment != 0 || threadLocal
			? new CyberNativePlacement(section, alignment, threadLocal)
			: null;
	}
}
