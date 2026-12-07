# Algorithm

[Документация](../../README.md) · [Модули](../README.md) · [std/algorithm](../modules/algorithm.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/algorithm.cyber#L5)

```cyber
struct Algorithm
```

Implemented entirely in Cyber over spans/arrays so projects can replace or omit it.

## Члены типа

### `IndexOf`

```cyber
pub static fn IndexOf<T>(values: ReadOnlySpan<T>, value: T) -> isize;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L6)

### `Contains`

```cyber
pub static fn Contains<T>(values: ReadOnlySpan<T>, value: T) -> bool;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L17)

### `Fill`

```cyber
pub static fn Fill<T>(values: Span<T>, value: T) -> void;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L21)

### `Reverse`

```cyber
pub static fn Reverse<T>(values: Span<T>) -> void;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L24)

### `SequenceEqual`

```cyber
pub static fn SequenceEqual<T>(left: ReadOnlySpan<T>, right: ReadOnlySpan<T>) -> bool;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L28)

### `Copy`

```cyber
pub static fn Copy<T>(source: ReadOnlySpan<T>, destination: Span<T>) -> void;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L32)

### `Swap`

```cyber
pub static fn Swap<T>(values: Span<T>, left: usize, right: usize) -> void;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L36)

### `FindFirst`

```cyber
pub static fn FindFirst<T>(values: ReadOnlySpan<T>, value: T) -> Option<usize>;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L48)

### `LastIndexOf`

```cyber
pub static fn LastIndexOf<T>(values: ReadOnlySpan<T>, value: T) -> isize;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L57)

### `Count`

```cyber
pub static fn Count<T>(values: ReadOnlySpan<T>, value: T) -> usize;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L68)

### `IsSorted`

```cyber
pub static fn IsSorted<T>(values: ReadOnlySpan<T>) -> bool;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L80)

### `Sort`

```cyber
pub static fn Sort<T>(values: Span<T>) -> void;
```

In-place heapsort: O(n log n) worst-case, O(1) additional storage and no recursion.

[Исходник](../../../stdlib/src/algorithm.cyber#L111)

### `BinarySearch`

```cyber
pub static fn BinarySearch<T>(values: ReadOnlySpan<T>, value: T) -> isize;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L128)

### `LowerBound`

```cyber
pub static fn LowerBound<T>(values: ReadOnlySpan<T>, value: T) -> usize;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L145)

### `UpperBound`

```cyber
pub static fn UpperBound<T>(values: ReadOnlySpan<T>, value: T) -> usize;
```

[Исходник](../../../stdlib/src/algorithm.cyber#L157)
