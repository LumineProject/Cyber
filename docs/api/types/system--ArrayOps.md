# ArrayOps

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L663)

```cyber
struct ArrayOps
```

The compiler currently treats imported declarations as sharing one type namespace. Keeping the helper named Array would collide with std/core::Array<T> in all standard-profile projects before their own source is compiled.

## Члены типа

### `Length`

```cyber
pub static fn Length<T>(array: T[]) -> usize;
```

[Исходник](../../../stdlib/src/system.cyber#L664)

### `AsSpan`

```cyber
pub static fn AsSpan<T>(array: T[]) -> Span<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L667)

### `AsSpan`

```cyber
pub static fn AsSpan<T>(array: T[], start: usize, length: usize) -> Span<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L670)

### `AsReadOnlySpan`

```cyber
pub static fn AsReadOnlySpan<T>(array: T[]) -> ReadOnlySpan<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L673)

### `AsReadOnlySpan`

```cyber
pub static fn AsReadOnlySpan<T>(array: T[], start: usize, length: usize) -> ReadOnlySpan<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L676)

### `AsMemory`

```cyber
pub static fn AsMemory<T>(array: T[]) -> Memory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L679)

### `AsMemory`

```cyber
pub static fn AsMemory<T>(array: T[], start: usize, length: usize) -> Memory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L682)

### `AsReadOnlyMemory`

```cyber
pub static fn AsReadOnlyMemory<T>(array: T[]) -> ReadOnlyMemory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L685)

### `AsReadOnlyMemory`

```cyber
pub static fn AsReadOnlyMemory<T>(array: T[], start: usize, length: usize) -> ReadOnlyMemory<T>;
```

[Исходник](../../../stdlib/src/system.cyber#L688)

### `Fill`

```cyber
pub static fn Fill<T>(array: T[], value: T) -> void;
```

[Исходник](../../../stdlib/src/system.cyber#L692)

### `Copy`

```cyber
pub static fn Copy<T>(source: T[], destination: T[]) -> void;
```

[Исходник](../../../stdlib/src/system.cyber#L697)

### `Copy`

```cyber
pub static fn Copy<T>(source: T[], sourceIndex: usize, destination: T[], destinationIndex: usize, length: usize) -> void;
```

[Исходник](../../../stdlib/src/system.cyber#L701)

### `IndexOf`

```cyber
pub static fn IndexOf<T>(array: T[], value: T) -> isize;
```

[Исходник](../../../stdlib/src/system.cyber#L708)

### `Contains`

```cyber
pub static fn Contains<T>(array: T[], value: T) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L720)

### `Reverse`

```cyber
pub static fn Reverse<T>(array: T[]) -> void;
```

[Исходник](../../../stdlib/src/system.cyber#L724)
