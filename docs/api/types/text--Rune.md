# Rune

[Документация](../../README.md) · [Модули](../README.md) · [std/text](../modules/text.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/text.cyber#L35)

```cyber
readonly struct Rune
```

## Члены типа

### `new`

```cyber
new(value: u32);
```

[Исходник](../../../stdlib/src/text.cyber#L38)

### `Value`

```cyber
pub prop Value: u32;
```

[Исходник](../../../stdlib/src/text.cyber#L45)

### `IsAscii`

```cyber
pub prop IsAscii: bool;
```

[Исходник](../../../stdlib/src/text.cyber#L46)

### `IsValidValue`

```cyber
pub static pure fn IsValidValue(value: u32) -> bool;
```

[Исходник](../../../stdlib/src/text.cyber#L48)

### `Utf8SequenceLength`

```cyber
pub fn Utf8SequenceLength() -> usize;
```

[Исходник](../../../stdlib/src/text.cyber#L52)

### `EncodeUtf8`

```cyber
pub fn EncodeUtf8(destination: Span<u8>) -> usize;
```

[Исходник](../../../stdlib/src/text.cyber#L65)
