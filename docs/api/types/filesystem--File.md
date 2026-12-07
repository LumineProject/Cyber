# File

[Документация](../../README.md) · [Модули](../README.md) · [std/filesystem](../modules/filesystem.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/filesystem.cyber#L83)

```cyber
struct File
```

## Члены типа

### `Exists`

```cyber
pub static fn Exists(path: string8) -> bool;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L84)

### `Length`

```cyber
pub static fn Length(path: string8) -> i64;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L88)

### `ReadAllBytes`

```cyber
pub static fn ReadAllBytes(path: string8) -> u8[];
```

[Исходник](../../../stdlib/src/filesystem.cyber#L96)

### `ReadAllText`

```cyber
pub static fn ReadAllText(path: string8) -> string8;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L109)

### `WriteAllBytes`

```cyber
pub static fn WriteAllBytes(path: string8, data: ReadOnlySpan<u8>) -> void;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L117)

### `WriteAllText`

```cyber
pub static fn WriteAllText(path: string8, text: string8) -> void;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L121)

### `AppendAllBytes`

```cyber
pub static fn AppendAllBytes(path: string8, data: ReadOnlySpan<u8>) -> void;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L125)

### `AppendAllText`

```cyber
pub static fn AppendAllText(path: string8, text: string8) -> void;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L129)

### `Delete`

```cyber
pub static fn Delete(path: string8) -> bool;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L133)

### `Copy`

```cyber
pub static fn Copy(source: string8, destination: string8) -> void;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L137)

### `Copy`

```cyber
pub static fn Copy(source: string8, destination: string8, overwrite: bool) -> void;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L141)

### `Move`

```cyber
pub static fn Move(source: string8, destination: string8) -> void;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L145)

### `Move`

```cyber
pub static fn Move(source: string8, destination: string8, overwrite: bool) -> void;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L149)
