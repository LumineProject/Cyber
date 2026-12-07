namespace Cyber.Compiler.Lowering;

/// <summary>
/// Canonical structural metadata for Cyber Low IR opcodes. Keep operand layout facts here
/// so serializers, verifiers and backends do not grow independent opcode tables.
/// </summary>
public readonly record struct CyberLowOpDescriptor(
	int OperandCount,
	bool IsTerminator = false,
	bool ProducesValue = false,
	bool Portable = true);

public static class CyberLowOpInfo {
	public static bool TryGet(CyberLowOp op, out CyberLowOpDescriptor descriptor) {
		descriptor = op switch {
			CyberLowOp.Nop => new(0),
			CyberLowOp.Const => new(2, ProducesValue: true),
			CyberLowOp.Move => new(2, ProducesValue: true),
			CyberLowOp.Neg => new(2, ProducesValue: true),
			CyberLowOp.Convert => new(2, ProducesValue: true),
			CyberLowOp.Alloc => new(2, ProducesValue: true),
			CyberLowOp.ManagedAlloc => new(2, ProducesValue: true),
			CyberLowOp.StackAlloc => new(2, ProducesValue: true),
			CyberLowOp.Load => new(2, ProducesValue: true),
			CyberLowOp.VolatileLoad or CyberLowOp.AtomicLoad => new(4, ProducesValue: true, Portable: false),
			CyberLowOp.AtomicExchange or CyberLowOp.AtomicCompareExchange
				or CyberLowOp.AtomicFetchAdd or CyberLowOp.AtomicFetchSub
				or CyberLowOp.AtomicFetchAnd or CyberLowOp.AtomicFetchOr or CyberLowOp.AtomicFetchXor => new(4,
					ProducesValue: true, Portable: false),
			CyberLowOp.StringLiteral => new(2, ProducesValue: true),
			CyberLowOp.CStringLiteral => new(2, ProducesValue: true),
			CyberLowOp.FunctionAddress => new(2, ProducesValue: true),
			CyberLowOp.GlobalAddress => new(2, ProducesValue: true),

			CyberLowOp.Add or CyberLowOp.Sub or CyberLowOp.Mul or CyberLowOp.Div or CyberLowOp.Rem
				or CyberLowOp.BitAnd or CyberLowOp.BitOr or CyberLowOp.BitXor or CyberLowOp.Shl or CyberLowOp.Shr
				or CyberLowOp.CmpEq or CyberLowOp.CmpNe or CyberLowOp.CmpLt or CyberLowOp.CmpLe or CyberLowOp.CmpGt or CyberLowOp.CmpGe
				or CyberLowOp.PtrAdd => new(3, ProducesValue: true),
			CyberLowOp.Branch => new(3, IsTerminator: true),
			CyberLowOp.MemCopy or CyberLowOp.MemSet => new(3),

			CyberLowOp.Jump => new(1, IsTerminator: true),
			CyberLowOp.Return => new(1, IsTerminator: true),
			CyberLowOp.Free or CyberLowOp.Trap => new(1),
			CyberLowOp.InlineAsm => new(1, Portable: false),

			CyberLowOp.Call or CyberLowOp.CallHost or CyberLowOp.CallIndirect => new(4, ProducesValue: true),
			CyberLowOp.Store => new(2),
			CyberLowOp.VolatileStore or CyberLowOp.AtomicStore => new(4, Portable: false),
			CyberLowOp.AtomicFence => new(4, Portable: false),
			_ => default
		};
		return Enum.IsDefined(op);
	}

	public static CyberLowOpDescriptor Get(CyberLowOp op) => TryGet(op, out var descriptor)
		? descriptor
		: throw new ArgumentOutOfRangeException(nameof(op), op, "Unknown Cyber Low IR opcode.");
}
