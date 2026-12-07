# Utf8

[Документация](../../README.md) · [Модули](../README.md) · [std/text](../modules/text.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/text.cyber#L90)

```cyber
struct Utf8
```

## Члены типа

### `TryDecodeNext`

```cyber
pub static fn TryDecodeNext(data: ReadOnlySpan<u8>, ref index: usize, out rune: Rune) -> bool;
```

[Исходник](../../../stdlib/src/text.cyber#L95)

### `IsValid`

```cyber
pub static fn IsValid(data: ReadOnlySpan<u8>) -> bool;
```

[Исходник](../../../stdlib/src/text.cyber#L164)

### `RuneCount`

```cyber
pub static fn RuneCount(data: ReadOnlySpan<u8>) -> usize;
```

[Исходник](../../../stdlib/src/text.cyber#L175)
