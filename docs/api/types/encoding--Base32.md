# Base32

[Документация](../../README.md) · [Модули](../README.md) · [std/encoding](../modules/encoding.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/encoding.cyber#L306)

```cyber
struct Base32
```

RFC 4648 Base32 (uppercase alphabet, optional '=' padding on encode).

## Члены типа

### `GetEncodedLength`

```cyber
pub static fn GetEncodedLength(byteCount:usize,padded:bool)->usize;
```

[Исходник](../../../stdlib/src/encoding.cyber#L323)

### `Encode`

```cyber
pub static fn Encode(data:ReadOnlySpan<u8>)->string8;
```

[Исходник](../../../stdlib/src/encoding.cyber#L343)

### `Encode`

```cyber
pub static fn Encode(data:ReadOnlySpan<u8>,padded:bool)->string8;
```

[Исходник](../../../stdlib/src/encoding.cyber#L346)

### `TryDecode`

```cyber
pub static fn TryDecode(text:ReadOnlySpan<u8>,destination:Span<u8>,out bytesWritten:usize)->bool;
```

[Исходник](../../../stdlib/src/encoding.cyber#L387)

### `Decode`

```cyber
pub static fn Decode(text:ReadOnlySpan<u8>)->u8[];
```

[Исходник](../../../stdlib/src/encoding.cyber#L438)
