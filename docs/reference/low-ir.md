# Low IR

[Документация](../README.md) · [Compiler reference](README.md) · [Исходник](../../src/Cyber.Compiler/Lowering/CyberLowIr.cs)

Внутренние объявления компилятора. Наличие узла или токена не гарантирует поддержку во всех backend.

- `Nop`
- `Const`
- `Move`
- `Add`
- `Sub`
- `Mul`
- `Div`
- `Rem`
- `Neg`
- `BitAnd`
- `BitOr`
- `BitXor`
- `Shl`
- `Shr`
- `CmpEq`
- `CmpNe`
- `CmpLt`
- `CmpLe`
- `CmpGt`
- `CmpGe`
- `Convert`
- `Jump`
- `Branch`
- `Call`
- `CallHost`
- `Return`
- `Alloc`
- `Free`
- `PtrAdd`
- `Load`
- `Store`
- `MemCopy`
- `Trap`
- `StackAlloc`
- `InlineAsm`
- `MemSet`
- `CallIndirect`
- `StringLiteral`
- `CStringLiteral`
- `ManagedAlloc`
- `FunctionAddress`
- `GlobalAddress`
- `VolatileLoad`
- `VolatileStore`
- `AtomicLoad`
- `AtomicStore`
- `AtomicExchange`
- `AtomicCompareExchange`
- `AtomicFetchAdd`
- `AtomicFetchSub`
- `AtomicFetchAnd`
- `AtomicFetchOr`
- `AtomicFetchXor`
- `AtomicFence`
