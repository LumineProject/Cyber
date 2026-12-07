# String

[Документация](../../README.md) · [Модули](../README.md) · [std/string](../modules/string.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/string.cyber#L13)

```cyber
class String<TCodeUnit, TEncoding>
```

## Члены типа

### `new`

```cyber
new(data: TCodeUnit*, length: usize);
```

[Исходник](../../../stdlib/src/string.cyber#L22)

### `new`

```cyber
new(array: TCodeUnit[]);
```

[Исходник](../../../stdlib/src/string.cyber#L29)

### `new`

```cyber
new(array: TCodeUnit[], length: usize);
```

[Исходник](../../../stdlib/src/string.cyber#L36)

### `Length`

```cyber
pub prop Length: usize;
```

[Исходник](../../../stdlib/src/string.cyber#L47)

### `Capacity`

```cyber
pub prop Capacity: usize;
```

[Исходник](../../../stdlib/src/string.cyber#L48)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/string.cyber#L49)

### `[]`

```cyber
pub oper [](index: usize) -> readonly TCodeUnit&;
```

[Исходник](../../../stdlib/src/string.cyber#L51)

### `AsSpan`

```cyber
pub fn AsSpan() -> ReadOnlySpan<TCodeUnit>;
```

[Исходник](../../../stdlib/src/string.cyber#L61)

### `Slice`

```cyber
pub fn Slice(start: usize) -> ReadOnlySpan<TCodeUnit>;
```

[Исходник](../../../stdlib/src/string.cyber#L65)

### `Slice`

```cyber
pub fn Slice(start: usize, length: usize) -> ReadOnlySpan<TCodeUnit>;
```

[Исходник](../../../stdlib/src/string.cyber#L68)

### `Substring`

```cyber
pub fn Substring(start: usize) -> String<TCodeUnit, TEncoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L72)

### `Substring`

```cyber
pub fn Substring(start: usize, length: usize) -> String<TCodeUnit, TEncoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L79)

### `IndexOf`

```cyber
pub fn IndexOf(value: TCodeUnit) -> isize;
```

[Исходник](../../../stdlib/src/string.cyber#L95)

### `Contains`

```cyber
pub fn Contains(value: TCodeUnit) -> bool;
```

[Исходник](../../../stdlib/src/string.cyber#L109)

### `LastIndexOf`

```cyber
pub fn LastIndexOf(value: TCodeUnit) -> isize;
```

[Исходник](../../../stdlib/src/string.cyber#L113)

### `IndexOf`

```cyber
pub fn IndexOf(other: String<TCodeUnit, TEncoding>) -> isize;
```

[Исходник](../../../stdlib/src/string.cyber#L127)

### `Contains`

```cyber
pub fn Contains(other: String<TCodeUnit, TEncoding>) -> bool;
```

[Исходник](../../../stdlib/src/string.cyber#L152)

### `CompareOrdinal`

```cyber
pub fn CompareOrdinal(other: String<TCodeUnit, TEncoding>) -> i32;
```

[Исходник](../../../stdlib/src/string.cyber#L156)

### `StartsWith`

```cyber
pub fn StartsWith(other: String<TCodeUnit, TEncoding>) -> bool;
```

[Исходник](../../../stdlib/src/string.cyber#L174)

### `EndsWith`

```cyber
pub fn EndsWith(other: String<TCodeUnit, TEncoding>) -> bool;
```

[Исходник](../../../stdlib/src/string.cyber#L191)

### `SequenceEqual`

```cyber
pub fn SequenceEqual(other: String<TCodeUnit, TEncoding>) -> bool;
```

[Исходник](../../../stdlib/src/string.cyber#L209)

### `CopyTo`

```cyber
pub fn CopyTo(destination: Span<TCodeUnit>) -> void;
```

[Исходник](../../../stdlib/src/string.cyber#L228)

### `ToArray`

```cyber
pub fn ToArray() -> TCodeUnit[];
```

[Исходник](../../../stdlib/src/string.cyber#L231)

### `Clone`

```cyber
pub fn Clone() -> String<TCodeUnit, TEncoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L235)

### `Insert`

```cyber
pub fn Insert(index: usize, value: String<TCodeUnit, TEncoding>) -> String<TCodeUnit, TEncoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L240)

### `Remove`

```cyber
pub fn Remove(start: usize, length: usize) -> String<TCodeUnit, TEncoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L270)

### `Replace`

```cyber
pub fn Replace(oldValue: TCodeUnit, newValue: TCodeUnit) -> String<TCodeUnit, TEncoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L292)

### `Concat`

```cyber
pub fn Concat(other: String<TCodeUnit, TEncoding>) -> String<TCodeUnit, TEncoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L306)

### `+`

```cyber
pub oper +(other: String<TCodeUnit, TEncoding>) -> String<TCodeUnit, TEncoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L328)

### `Empty`

```cyber
pub static fn Empty() -> String<TCodeUnit, TEncoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L332)

### `DataPointer`

```cyber
pub fn DataPointer() -> TCodeUnit*;
```

[Исходник](../../../stdlib/src/string.cyber#L337)
