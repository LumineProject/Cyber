# IComparable

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L10)

```cyber
interface IComparable<T>
```

language primitives they are built from: generics, raw pointers, allocation, pointer indexing and trap. Array<T>, Length and GetPtr() are source-owned std APIs; no Span/Memory/Array method is lowered by name inside the compiler.

## Члены типа

### `CompareTo`

```cyber
fn CompareTo(other: T) -> i32;
```

[Исходник](../../../stdlib/src/system.cyber#L11)
