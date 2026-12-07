# ReadOnlyMemory

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L592)

```cyber
readonly struct ReadOnlyMemory<T> : IEquatable<ReadOnlyMemory<T>>
```

## Члены типа

### `new`

```cyber
new(array: T[]);
```

[Исходник](../../../stdlib/src/system.cyber#L597)

### `new`

```cyber
new(array: T[], start: usize, length: usize);
```

[Исходник](../../../stdlib/src/system.cyber#L603)

### `Empty`

```cyber
pub static fn Empty() -> ReadOnlyMemory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L613)

### `Length`

```cyber
pub prop Length: usize;
```

[Исходник](../../../stdlib/src/system.cyber#L617)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/system.cyber#L618)

### `Span`

```cyber
pub fn Span() -> ReadOnlySpan<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L620)

### `Slice`

```cyber
pub fn Slice(start: usize) -> ReadOnlyMemory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L624)

### `Slice`

```cyber
pub fn Slice(start: usize, length: usize) -> ReadOnlyMemory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L631)

### `Slice`

```cyber
pub fn Slice(range: Range) -> ReadOnlyMemory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L638)

### `AsMemory`

```cyber
pub fn AsMemory() -> ReadOnlyMemory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L643)

### `ToArray`

```cyber
pub fn ToArray() -> T[];
```

[Исходник](../../../stdlib/src/system.cyber#L647)

### `DataPointer`

```cyber
pub fn DataPointer() -> T*;
```

[Исходник](../../../stdlib/src/system.cyber#L650)

### `Equals`

```cyber
pub fn Equals(other: ReadOnlyMemory<T>) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L654)
