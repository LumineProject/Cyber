using Cyber.Compiler.Syntax;
using Cyber.Compiler.Lowering;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	// C aggregate ABI metadata is a layout property and therefore works with
	// both native and Lumine targets. This is not LLVM-only [Section] placement.
	private void RejectInvalidCAbiPlacement(string path, IReadOnlyList<AttributeSyntax> attributes) {
		foreach (var attribute in attributes)
			if (attribute.Name is "Section" or "ThreadLocal")
				Add(path, attribute.Span,
					$"[{attribute.Name}] cannot be applied to a C ABI type: storage placement belongs to a global or static variable.");
	}

	private void RejectInvalidCAbiFieldPlacement(string path, IReadOnlyList<AttributeSyntax> attributes) {
		foreach (var attribute in attributes)
			if (attribute.Name is "Section" or "ThreadLocal")
				Add(path, attribute.Span,
					$"[{attribute.Name}] cannot be applied to a C ABI instance field.");
	}

	private (int Pack, int Align) ReadCAbiLayoutAttributes(string path, TypeDeclarationSyntax type) {
		var pack = 0;
		var align = 0;
		var packedSeen = false;
		foreach (var attribute in type.Attributes) {
			switch (attribute.Name) {
				case "Packed":
					if (packedSeen || pack != 0 || attribute.Arguments.Count != 0)
						Add(path, attribute.Span, "[Packed] must appear once without arguments and cannot be combined with [Pack].");
					else {
						packedSeen = true;
						pack = 1;
					}
					break;
				case "Pack":
					if (packedSeen || pack != 0 || !TryCAbiPowerOfTwo(path, attribute, out var packSize)
						|| packSize > 128)
						Add(path, attribute.Span, "[Pack] requires one power-of-two byte value <= 128 and cannot be combined with [Packed].");
					else pack = packSize;
					break;
				case "Align":
					if (align != 0 || !TryCAbiPowerOfTwo(path, attribute, out var alignment))
						Add(path, attribute.Span, "C ABI type [Align] requires one unique positive power-of-two value.");
					else align = alignment;
					break;
			}
		}
		return (pack, align);
	}

	private int ReadCAbiFieldAlignment(string path, FieldDeclarationSyntax field) {
		var alignment = 0;
		foreach (var attribute in field.Attributes) {
			if (attribute.Name is "Packed" or "Pack") {
				Add(path, attribute.Span, "[Packed]/[Pack] apply to a [Layout(.C)] type, not an individual field.");
				continue;
			}
			if (attribute.Name != "Align") continue;
			if (alignment != 0 || !TryCAbiPowerOfTwo(path, attribute, out var value))
				Add(path, attribute.Span, "C ABI field [Align] requires one unique positive power-of-two value.");
			else alignment = value;
		}
		return alignment;
	}

	private bool TryCAbiPowerOfTwo(string path, AttributeSyntax attribute, out int value) {
		value = 0;
		if (attribute.Arguments.Count != 1) return false;
		var scalar = EvaluateConstantExpression(path, attribute.Arguments[0], null)?.Scalar;
		if (scalar is not { } number || number.Type is not (
				CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64
				or CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64
				or CyberLowType.Isize or CyberLowType.Usize)
			|| number.Bits is < 1 or > 1048576
			|| (number.Bits & (number.Bits - 1)) != 0)
			return false;
		value = (int)number.Bits;
		return true;
	}
}
