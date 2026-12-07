# BinaryPrimitives

[Документация](../../README.md) · [Модули](../README.md) · [std/io](../modules/io.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/io.cyber#L333)

```cyber
struct BinaryPrimitives
```

Endian-aware binary primitives. These operate on spans and do not depend on the host OS.

## Члены типа

### `ReadUInt16LittleEndian`

```cyber
pub static fn ReadUInt16LittleEndian(source: ReadOnlySpan<u8>) -> u16;
```

[Исходник](../../../stdlib/src/io.cyber#L346)

### `ReadUInt16BigEndian`

```cyber
pub static fn ReadUInt16BigEndian(source: ReadOnlySpan<u8>) -> u16;
```

[Исходник](../../../stdlib/src/io.cyber#L351)

### `ReadUInt32LittleEndian`

```cyber
pub static fn ReadUInt32LittleEndian(source: ReadOnlySpan<u8>) -> u32;
```

[Исходник](../../../stdlib/src/io.cyber#L356)

### `ReadUInt32BigEndian`

```cyber
pub static fn ReadUInt32BigEndian(source: ReadOnlySpan<u8>) -> u32;
```

[Исходник](../../../stdlib/src/io.cyber#L364)

### `ReadUInt64LittleEndian`

```cyber
pub static fn ReadUInt64LittleEndian(source: ReadOnlySpan<u8>) -> u64;
```

[Исходник](../../../stdlib/src/io.cyber#L369)

### `ReadUInt64BigEndian`

```cyber
pub static fn ReadUInt64BigEndian(source: ReadOnlySpan<u8>) -> u64;
```

[Исходник](../../../stdlib/src/io.cyber#L376)

### `WriteUInt16LittleEndian`

```cyber
pub static fn WriteUInt16LittleEndian(destination: Span<u8>, value: u16) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L381)

### `WriteUInt16BigEndian`

```cyber
pub static fn WriteUInt16BigEndian(destination: Span<u8>, value: u16) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L387)

### `WriteUInt32LittleEndian`

```cyber
pub static fn WriteUInt32LittleEndian(destination: Span<u8>, value: u32) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L391)

### `WriteUInt32BigEndian`

```cyber
pub static fn WriteUInt32BigEndian(destination: Span<u8>, value: u32) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L399)

### `WriteUInt64LittleEndian`

```cyber
pub static fn WriteUInt64LittleEndian(destination: Span<u8>, value: u64) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L403)

### `WriteUInt64BigEndian`

```cyber
pub static fn WriteUInt64BigEndian(destination: Span<u8>, value: u64) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L409)

### `ReadInt16LittleEndian`

```cyber
pub static fn ReadInt16LittleEndian(source: ReadOnlySpan<u8>) -> i16;
```

[Исходник](../../../stdlib/src/io.cyber#L414)

### `ReadInt16BigEndian`

```cyber
pub static fn ReadInt16BigEndian(source: ReadOnlySpan<u8>) -> i16;
```

[Исходник](../../../stdlib/src/io.cyber#L417)

### `ReadInt32LittleEndian`

```cyber
pub static fn ReadInt32LittleEndian(source: ReadOnlySpan<u8>) -> i32;
```

[Исходник](../../../stdlib/src/io.cyber#L420)

### `ReadInt32BigEndian`

```cyber
pub static fn ReadInt32BigEndian(source: ReadOnlySpan<u8>) -> i32;
```

[Исходник](../../../stdlib/src/io.cyber#L423)

### `ReadInt64LittleEndian`

```cyber
pub static fn ReadInt64LittleEndian(source: ReadOnlySpan<u8>) -> i64;
```

[Исходник](../../../stdlib/src/io.cyber#L426)

### `ReadInt64BigEndian`

```cyber
pub static fn ReadInt64BigEndian(source: ReadOnlySpan<u8>) -> i64;
```

[Исходник](../../../stdlib/src/io.cyber#L429)

### `WriteInt16LittleEndian`

```cyber
pub static fn WriteInt16LittleEndian(destination: Span<u8>, value: i16) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L432)

### `WriteInt16BigEndian`

```cyber
pub static fn WriteInt16BigEndian(destination: Span<u8>, value: i16) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L435)

### `WriteInt32LittleEndian`

```cyber
pub static fn WriteInt32LittleEndian(destination: Span<u8>, value: i32) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L438)

### `WriteInt32BigEndian`

```cyber
pub static fn WriteInt32BigEndian(destination: Span<u8>, value: i32) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L441)

### `WriteInt64LittleEndian`

```cyber
pub static fn WriteInt64LittleEndian(destination: Span<u8>, value: i64) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L444)

### `WriteInt64BigEndian`

```cyber
pub static fn WriteInt64BigEndian(destination: Span<u8>, value: i64) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L447)
