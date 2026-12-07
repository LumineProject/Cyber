# StringBuilder8

[Документация](../../README.md) · [Модули](../README.md) · [std/text](../modules/text.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/text.cyber#L198)

```cyber
class StringBuilder8 : IDisposable
```

## Члены типа

### `new`

```cyber
new();
```

[Исходник](../../../stdlib/src/text.cyber#L203)

### `new`

```cyber
new(capacity: usize);
```

[Исходник](../../../stdlib/src/text.cyber#L208)

### `Length`

```cyber
pub prop Length: usize;
```

[Исходник](../../../stdlib/src/text.cyber#L218)

### `Capacity`

```cyber
pub prop Capacity: usize;
```

[Исходник](../../../stdlib/src/text.cyber#L219)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/text.cyber#L220)

### `Append`

```cyber
pub fn Append(value: u8) -> StringBuilder8;
```

[Исходник](../../../stdlib/src/text.cyber#L251)

### `Append`

```cyber
pub fn Append(value: ReadOnlySpan<u8>) -> StringBuilder8;
```

[Исходник](../../../stdlib/src/text.cyber#L262)

### `Append`

```cyber
pub fn Append(value: string8) -> StringBuilder8;
```

[Исходник](../../../stdlib/src/text.cyber#L274)

### `AppendRune`

```cyber
pub fn AppendRune(value: Rune) -> StringBuilder8;
```

[Исходник](../../../stdlib/src/text.cyber#L278)

### `Clear`

```cyber
pub fn Clear() -> void;
```

[Исходник](../../../stdlib/src/text.cyber#L284)

### `AsSpan`

```cyber
pub fn AsSpan() -> ReadOnlySpan<u8>;
```

[Исходник](../../../stdlib/src/text.cyber#L288)

### `ToString`

```cyber
pub fn ToString() -> string8;
```

[Исходник](../../../stdlib/src/text.cyber#L292)

### `Dispose`

```cyber
pub fn Dispose() -> void;
```

[Исходник](../../../stdlib/src/text.cyber#L299)
