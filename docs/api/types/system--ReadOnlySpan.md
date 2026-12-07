# ReadOnlySpan

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L333)

```cyber
readonly struct ReadOnlySpan<T>
```

## Члены типа

### `new`

```cyber
new(data: T*, length: usize);
```

[Исходник](../../../stdlib/src/system.cyber#L337)

### `new`

```cyber
new(array: T[]);
```

[Исходник](../../../stdlib/src/system.cyber#L345)

### `new`

```cyber
new(array: T[], start: usize, length: usize);
```

[Исходник](../../../stdlib/src/system.cyber#L350)

### `Empty`

```cyber
pub static fn Empty() -> ReadOnlySpan<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L364)

### `Length`

```cyber
pub prop Length: usize;
```

[Исходник](../../../stdlib/src/system.cyber#L369)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/system.cyber#L370)

### `Get`

```cyber
pub fn Get(index: usize) -> T;
```

[Исходник](../../../stdlib/src/system.cyber#L372)

### `TryGet`

```cyber
pub fn TryGet(index: usize) -> Option<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L375)

### `First`

```cyber
pub fn First() -> T;
```

[Исходник](../../../stdlib/src/system.cyber#L381)

### `Last`

```cyber
pub fn Last() -> T;
```

[Исходник](../../../stdlib/src/system.cyber#L387)

### `[]`

```cyber
pub oper [](index: usize) -> readonly T&;
```

[Исходник](../../../stdlib/src/system.cyber#L394)

### `Slice`

```cyber
pub fn Slice(start: usize) -> ReadOnlySpan<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L404)

### `Slice`

```cyber
pub fn Slice(start: usize, length: usize) -> ReadOnlySpan<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L418)

### `Slice`

```cyber
pub fn Slice(range: Range) -> ReadOnlySpan<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L431)

### `AsSpan`

```cyber
pub fn AsSpan() -> ReadOnlySpan<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L436)

### `SequenceEqual`

```cyber
pub fn SequenceEqual(other: ReadOnlySpan<T>) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L440)

### `CopyTo`

```cyber
pub fn CopyTo(destination: Span<T>) -> void;
```

[Исходник](../../../stdlib/src/system.cyber#L459)

### `TryCopyTo`

```cyber
pub fn TryCopyTo(destination: Span<T>) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L465)

### `ToArray`

```cyber
pub fn ToArray() -> T[];
```

[Исходник](../../../stdlib/src/system.cyber#L496)

### `DataPointer`

```cyber
pub fn DataPointer() -> T*;
```

[Исходник](../../../stdlib/src/system.cyber#L511)
