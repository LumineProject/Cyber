# Fnv1a

[Документация](../../README.md) · [Модули](../README.md) · [std/hashing](../modules/hashing.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/hashing.cyber#L6)

```cyber
struct Fnv1a
```

Use std/crypto for authentication, password derivation or security-sensitive hashing.

## Члены типа

### `Hash32`

```cyber
pub static fn Hash32(data: ReadOnlySpan<u8>) -> u32;
```

[Исходник](../../../stdlib/src/hashing.cyber#L7)

### `Hash64`

```cyber
pub static fn Hash64(data: ReadOnlySpan<u8>) -> u64;
```

[Исходник](../../../stdlib/src/hashing.cyber#L18)
