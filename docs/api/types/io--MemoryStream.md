# MemoryStream

[Документация](../../README.md) · [Модули](../README.md) · [std/io](../modules/io.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/io.cyber#L39)

```cyber
class MemoryStream : IStream
```

## Члены типа

### `new`

```cyber
new();
```

[Исходник](../../../stdlib/src/io.cyber#L47)

### `new`

```cyber
new(capacity: usize);
```

[Исходник](../../../stdlib/src/io.cyber#L56)

### `new`

```cyber
new(source: u8[]);
```

[Исходник](../../../stdlib/src/io.cyber#L65)

### `new`

```cyber
new(source: u8[], writable: bool);
```

[Исходник](../../../stdlib/src/io.cyber#L74)

### `CanRead`

```cyber
pub prop CanRead: bool;
```

[Исходник](../../../stdlib/src/io.cyber#L131)

### `CanSeek`

```cyber
pub prop CanSeek: bool;
```

[Исходник](../../../stdlib/src/io.cyber#L132)

### `CanWrite`

```cyber
pub prop CanWrite: bool;
```

[Исходник](../../../stdlib/src/io.cyber#L133)

### `Length`

```cyber
pub prop Length: usize;
```

[Исходник](../../../stdlib/src/io.cyber#L134)

### `Capacity`

```cyber
pub prop Capacity: usize;
```

[Исходник](../../../stdlib/src/io.cyber#L135)

### `Position`

```cyber
pub prop Position: usize;
```

[Исходник](../../../stdlib/src/io.cyber#L137)

### `Read`

```cyber
pub fn Read(destination: Span<u8>) -> usize;
```

[Исходник](../../../stdlib/src/io.cyber#L145)

### `ReadByte`

```cyber
pub fn ReadByte() -> i32;
```

[Исходник](../../../stdlib/src/io.cyber#L161)

### `Write`

```cyber
pub fn Write(source: ReadOnlySpan<u8>) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L171)

### `ReadExactly`

```cyber
pub fn ReadExactly(destination: Span<u8>) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L200)

### `CopyTo`

```cyber
pub fn CopyTo(destination: MemoryStream) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L211)

### `WriteByte`

```cyber
pub fn WriteByte(value: u8) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L227)

### `Seek`

```cyber
pub fn Seek(offset: i64, origin: i32) -> usize;
```

[Исходник](../../../stdlib/src/io.cyber#L246)

### `SetLength`

```cyber
pub fn SetLength(value: usize) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L275)

### `ToArray`

```cyber
pub fn ToArray() -> u8[];
```

[Исходник](../../../stdlib/src/io.cyber#L291)

### `AsSpan`

```cyber
pub fn AsSpan() -> Span<u8>;
```

[Исходник](../../../stdlib/src/io.cyber#L302)

### `AsReadOnlySpan`

```cyber
pub fn AsReadOnlySpan() -> ReadOnlySpan<u8>;
```

[Исходник](../../../stdlib/src/io.cyber#L307)

### `Clear`

```cyber
pub fn Clear() -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L312)

### `Dispose`

```cyber
pub fn Dispose() -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L318)
