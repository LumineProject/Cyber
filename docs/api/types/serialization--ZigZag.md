# ZigZag

[Документация](../../README.md) · [Модули](../README.md) · [std/serialization](../modules/serialization.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/serialization.cyber#L5)

```cyber
struct ZigZag
```

Reflection-free building blocks suitable for protocols, files and save formats.

## Члены типа

### `Encode`

```cyber
pub static pure fn Encode(value: i64) -> u64;
```

[Исходник](../../../stdlib/src/serialization.cyber#L6)

### `Decode`

```cyber
pub static pure fn Decode(value: u64) -> i64;
```

[Исходник](../../../stdlib/src/serialization.cyber#L13)
