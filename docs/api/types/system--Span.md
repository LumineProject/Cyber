# Span

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L107)

```cyber
readonly struct Span<T>
```

## Члены типа

### `new`

```cyber
new(data: T*, length: usize);
```

[Исходник](../../../stdlib/src/system.cyber#L111)

### `new`

```cyber
new(array: T[]);
```

[Исходник](../../../stdlib/src/system.cyber#L119)

### `new`

```cyber
new(array: T[], start: usize, length: usize);
```

[Исходник](../../../stdlib/src/system.cyber#L124)

### `Empty`

```cyber
pub static fn Empty() -> Span<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L138)

### `Length`

```cyber
pub prop Length: usize;
```

[Исходник](../../../stdlib/src/system.cyber#L143)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/system.cyber#L144)

### `Get`

```cyber
pub fn Get(index: usize) -> T;
```

[Исходник](../../../stdlib/src/system.cyber#L146)

### `TryGet`

```cyber
pub fn TryGet(index: usize) -> Option<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L149)

### `First`

```cyber
pub fn First() -> T;
```

[Исходник](../../../stdlib/src/system.cyber#L155)

### `Last`

```cyber
pub fn Last() -> T;
```

[Исходник](../../../stdlib/src/system.cyber#L161)

### `[]`

```cyber
pub oper [](index: usize) -> T&;
```

[Исходник](../../../stdlib/src/system.cyber#L168)

### `Slice`

```cyber
pub fn Slice(start: usize) -> Span<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L178)

### `Slice`

```cyber
pub fn Slice(start: usize, length: usize) -> Span<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L192)

### `Slice`

```cyber
pub fn Slice(range: Range) -> Span<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L205)

### `AsSpan`

```cyber
pub fn AsSpan() -> Span<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L210)

### `AsReadOnlySpan`

```cyber
pub fn AsReadOnlySpan() -> ReadOnlySpan<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L214)

### `Fill`

```cyber
pub fn Fill(value: T) -> void;
```

[Исходник](../../../stdlib/src/system.cyber#L218)

### `Reverse`

```cyber
pub fn Reverse() -> void;
```

[Исходник](../../../stdlib/src/system.cyber#L228)

### `CopyTo`

```cyber
pub fn CopyTo(destination: Span<T>) -> void;
```

[Исходник](../../../stdlib/src/system.cyber#L248)

### `TryCopyTo`

```cyber
pub fn TryCopyTo(destination: Span<T>) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L254)

### `SequenceEqual`

```cyber
pub fn SequenceEqual(other: ReadOnlySpan<T>) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L289)

### `ToArray`

```cyber
pub fn ToArray() -> T[];
```

[Исходник](../../../stdlib/src/system.cyber#L308)

### `DataPointer`

```cyber
pub fn DataPointer() -> T*;
```

Low-level bridge used by OS/interop libraries. This is implemented here rather than recognized by the compiler as a Span-specific operation.

[Исходник](../../../stdlib/src/system.cyber#L325)

### `WritableDataPointer`

```cyber
pub fn WritableDataPointer() -> T*;
```

[Исходник](../../../stdlib/src/system.cyber#L328)
