# IStream

[Документация](../../README.md) · [Модули](../README.md) · [std/io](../modules/io.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/io.cyber#L27)

```cyber
interface IStream : IDisposable
```

## Члены типа

### `CanRead`

```cyber
prop CanRead: bool;
```

[Исходник](../../../stdlib/src/io.cyber#L28)

### `CanSeek`

```cyber
prop CanSeek: bool;
```

[Исходник](../../../stdlib/src/io.cyber#L29)

### `CanWrite`

```cyber
prop CanWrite: bool;
```

[Исходник](../../../stdlib/src/io.cyber#L30)

### `Length`

```cyber
prop Length: usize;
```

[Исходник](../../../stdlib/src/io.cyber#L31)

### `Position`

```cyber
prop Position: usize;
```

[Исходник](../../../stdlib/src/io.cyber#L32)

### `Read`

```cyber
fn Read(destination: Span<u8>) -> usize;
```

[Исходник](../../../stdlib/src/io.cyber#L33)

### `Write`

```cyber
fn Write(source: ReadOnlySpan<u8>) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L34)

### `Seek`

```cyber
fn Seek(offset: i64, origin: i32) -> usize;
```

[Исходник](../../../stdlib/src/io.cyber#L35)

### `SetLength`

```cyber
fn SetLength(value: usize) -> void;
```

[Исходник](../../../stdlib/src/io.cyber#L36)
