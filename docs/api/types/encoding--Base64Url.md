# Base64Url

[Документация](../../README.md) · [Модули](../README.md) · [std/encoding](../modules/encoding.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/encoding.cyber#L260)

```cyber
struct Base64Url
```

## Члены типа

### `Encode`

```cyber
pub static fn Encode(data: ReadOnlySpan<u8>) -> string8;
```

[Исходник](../../../stdlib/src/encoding.cyber#L261)

### `Decode`

```cyber
pub static fn Decode(text: ReadOnlySpan<u8>) -> u8[];
```

[Исходник](../../../stdlib/src/encoding.cyber#L279)
