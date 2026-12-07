# Path

[Документация](../../README.md) · [Модули](../README.md) · [std/path](../modules/path.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/path.cyber#L6)

```cyber
struct Path
```

These functions never touch the file system and are therefore safe in restricted sandboxes.

## Члены типа

### `DirectorySeparatorChar`

```cyber
pub static pure fn DirectorySeparatorChar() -> u8;
```

[Исходник](../../../stdlib/src/path.cyber#L7)

### `AltDirectorySeparatorChar`

```cyber
pub static pure fn AltDirectorySeparatorChar() -> u8;
```

[Исходник](../../../stdlib/src/path.cyber#L17)

### `IsPathSeparator`

```cyber
pub static pure fn IsPathSeparator(value: u8) -> bool;
```

[Исходник](../../../stdlib/src/path.cyber#L21)

### `IsPathRooted`

```cyber
pub static pure fn IsPathRooted(path: ReadOnlySpan<u8>) -> bool;
```

[Исходник](../../../stdlib/src/path.cyber#L31)

### `GetRootLength`

```cyber
pub static pure fn GetRootLength(path: ReadOnlySpan<u8>) -> usize;
```

Number of bytes occupied by a lexical root. On Windows this recognizes drive roots and UNC roots (//server/share/); on POSIX it recognizes '/'.

[Исходник](../../../stdlib/src/path.cyber#L50)

### `GetPathRoot`

```cyber
pub static fn GetPathRoot(path: ReadOnlySpan<u8>) -> string8;
```

[Исходник](../../../stdlib/src/path.cyber#L94)

### `GetFileName`

```cyber
pub static fn GetFileName(path: ReadOnlySpan<u8>) -> string8;
```

[Исходник](../../../stdlib/src/path.cyber#L101)

### `GetDirectoryName`

```cyber
pub static fn GetDirectoryName(path: ReadOnlySpan<u8>) -> string8;
```

[Исходник](../../../stdlib/src/path.cyber#L112)

### `GetExtension`

```cyber
pub static fn GetExtension(path: ReadOnlySpan<u8>) -> string8;
```

[Исходник](../../../stdlib/src/path.cyber#L145)

### `GetFileNameWithoutExtension`

```cyber
pub static fn GetFileNameWithoutExtension(path: ReadOnlySpan<u8>) -> string8;
```

[Исходник](../../../stdlib/src/path.cyber#L171)

### `Combine`

```cyber
pub static fn Combine(left: ReadOnlySpan<u8>, right: ReadOnlySpan<u8>) -> string8;
```

[Исходник](../../../stdlib/src/path.cyber#L191)

### `NormalizeSeparators`

```cyber
pub static fn NormalizeSeparators(path: ReadOnlySpan<u8>) -> string8;
```

[Исходник](../../../stdlib/src/path.cyber#L235)
