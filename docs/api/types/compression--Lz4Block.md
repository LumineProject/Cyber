# Lz4Block

[Документация](../../README.md) · [Модули](../README.md) · [std/compression](../modules/compression.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/compression.cyber#L7)

```cyber
struct Lz4Block
```

This is the raw LZ4 block format, not the .lz4 frame container. It is deterministic, allocation-bounded and suitable for packets, assets and custom file formats.

## Члены типа

### `MaxCompressedLength`

```cyber
pub static pure fn MaxCompressedLength(inputLength:usize)->usize;
```

[Исходник](../../../stdlib/src/compression.cyber#L8)

### `Compress`

```cyber
pub static fn Compress(source:ReadOnlySpan<u8>)->u8[];
```

[Исходник](../../../stdlib/src/compression.cyber#L37)

### `Compress`

```cyber
pub static fn Compress(source:ReadOnlySpan<u8>,destination:Span<u8>)->usize;
```

[Исходник](../../../stdlib/src/compression.cyber#L43)

### `Decompress`

```cyber
pub static fn Decompress(source:ReadOnlySpan<u8>,uncompressedLength:usize)->u8[];
```

[Исходник](../../../stdlib/src/compression.cyber#L130)

### `Decompress`

```cyber
pub static fn Decompress(source:ReadOnlySpan<u8>,destination:Span<u8>)->usize;
```

[Исходник](../../../stdlib/src/compression.cyber#L136)
