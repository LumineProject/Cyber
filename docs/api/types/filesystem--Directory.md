# Directory

[Документация](../../README.md) · [Модули](../README.md) · [std/filesystem](../modules/filesystem.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/filesystem.cyber#L154)

```cyber
struct Directory
```

## Члены типа

### `Exists`

```cyber
pub static fn Exists(path: string8) -> bool;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L155)

### `Create`

```cyber
pub static fn Create(path: string8) -> void;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L159)

### `Delete`

```cyber
pub static fn Delete(path: string8) -> bool;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L163)

### `Delete`

```cyber
pub static fn Delete(path: string8, recursive: bool) -> bool;
```

[Исходник](../../../stdlib/src/filesystem.cyber#L167)
