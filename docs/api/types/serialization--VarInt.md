# VarInt

[Документация](../../README.md) · [Модули](../README.md) · [std/serialization](../modules/serialization.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/serialization.cyber#L22)

```cyber
struct VarInt
```

## Члены типа

### `EncodedLength`

```cyber
pub static pure fn EncodedLength(value: u64) -> usize;
```

[Исходник](../../../stdlib/src/serialization.cyber#L23)

### `Encode`

```cyber
pub static fn Encode(value: u64) -> u8[];
```

[Исходник](../../../stdlib/src/serialization.cyber#L33)

### `TryWrite`

```cyber
pub static fn TryWrite(destination: Span<u8>, value: u64, out bytesWritten: usize) -> bool;
```

[Исходник](../../../stdlib/src/serialization.cyber#L42)

### `TryRead`

```cyber
pub static fn TryRead(source: ReadOnlySpan<u8>, out value: u64, out bytesRead: usize) -> bool;
```

[Исходник](../../../stdlib/src/serialization.cyber#L60)

### `EncodeSigned`

```cyber
pub static fn EncodeSigned(value:i64)->u8[];
```

[Исходник](../../../stdlib/src/serialization.cyber#L88)

### `TryReadSigned`

```cyber
pub static fn TryReadSigned(source:ReadOnlySpan<u8>,out value:i64,out bytesRead:usize)->bool;
```

[Исходник](../../../stdlib/src/serialization.cyber#L91)
