# Base64

[Документация](../../README.md) · [Модули](../README.md) · [std/encoding](../modules/encoding.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/encoding.cyber#L91)

```cyber
struct Base64
```

## Члены типа

### `GetEncodedLength`

```cyber
pub static fn GetEncodedLength(byteCount: usize) -> usize;
```

[Исходник](../../../stdlib/src/encoding.cyber#L124)

### `Encode`

```cyber
pub static fn Encode(data: ReadOnlySpan<u8>) -> string8;
```

[Исходник](../../../stdlib/src/encoding.cyber#L131)

### `GetMaxDecodedLength`

```cyber
pub static fn GetMaxDecodedLength(charCount: usize) -> usize;
```

[Исходник](../../../stdlib/src/encoding.cyber#L165)

### `TryDecode`

```cyber
pub static fn TryDecode(text: ReadOnlySpan<u8>, destination: Span<u8>, out bytesWritten: usize) -> bool;
```

[Исходник](../../../stdlib/src/encoding.cyber#L172)

### `Decode`

```cyber
pub static fn Decode(text: ReadOnlySpan<u8>) -> u8[];
```

[Исходник](../../../stdlib/src/encoding.cyber#L237)
