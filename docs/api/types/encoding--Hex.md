# Hex

[Документация](../../README.md) · [Модули](../README.md) · [std/encoding](../modules/encoding.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/encoding.cyber#L6)

```cyber
struct Hex
```

Pure Cyber implementation: no compiler or runtime special cases are required.

## Члены типа

### `Encode`

```cyber
pub static fn Encode(data: ReadOnlySpan<u8>) -> string8;
```

[Исходник](../../../stdlib/src/encoding.cyber#L27)

### `Encode`

```cyber
pub static fn Encode(data: ReadOnlySpan<u8>, upper: bool) -> string8;
```

[Исходник](../../../stdlib/src/encoding.cyber#L31)

### `GetDecodedLength`

```cyber
pub static fn GetDecodedLength(text: ReadOnlySpan<u8>) -> usize;
```

[Исходник](../../../stdlib/src/encoding.cyber#L46)

### `TryDecode`

```cyber
pub static fn TryDecode(text: ReadOnlySpan<u8>, destination: Span<u8>, out bytesWritten: usize) -> bool;
```

[Исходник](../../../stdlib/src/encoding.cyber#L53)

### `Decode`

```cyber
pub static fn Decode(text: ReadOnlySpan<u8>) -> u8[];
```

[Исходник](../../../stdlib/src/encoding.cyber#L78)
