# Memory

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L518)

```cyber
readonly struct Memory<T> : IEquatable<Memory<T>>
```

Memory<T> keeps the runtime array owner, so unlike a raw Span descriptor it is safe to store in heap objects and return from functions without losing the allocation owner.

## Члены типа

### `new`

```cyber
new(array: T[]);
```

[Исходник](../../../stdlib/src/system.cyber#L523)

### `new`

```cyber
new(array: T[], start: usize, length: usize);
```

[Исходник](../../../stdlib/src/system.cyber#L529)

### `Empty`

```cyber
pub static fn Empty() -> Memory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L539)

### `Length`

```cyber
pub prop Length: usize;
```

[Исходник](../../../stdlib/src/system.cyber#L543)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/system.cyber#L544)

### `Span`

```cyber
pub fn Span() -> Span<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L546)

### `Slice`

```cyber
pub fn Slice(start: usize) -> Memory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L550)

### `Slice`

```cyber
pub fn Slice(start: usize, length: usize) -> Memory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L557)

### `Slice`

```cyber
pub fn Slice(range: Range) -> Memory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L564)

### `AsMemory`

```cyber
pub fn AsMemory() -> Memory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L569)

### `AsReadOnlyMemory`

```cyber
pub fn AsReadOnlyMemory() -> ReadOnlyMemory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L573)

### `ToArray`

```cyber
pub fn ToArray() -> T[];
```

[Исходник](../../../stdlib/src/system.cyber#L577)

### `DataPointer`

```cyber
pub fn DataPointer() -> T*;
```

[Исходник](../../../stdlib/src/system.cyber#L580)

### `WritableDataPointer`

```cyber
pub fn WritableDataPointer() -> T*;
```

[Исходник](../../../stdlib/src/system.cyber#L583)

### `Equals`

```cyber
pub fn Equals(other: Memory<T>) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L587)
