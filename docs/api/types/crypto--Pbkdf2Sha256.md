# Pbkdf2Sha256

[Документация](../../README.md) · [Модули](../README.md) · [std/crypto](../modules/crypto.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/crypto.cyber#L380)

```cyber
struct Pbkdf2Sha256
```

## Члены типа

### `DeriveKey`

```cyber
pub static fn DeriveKey(password: ReadOnlySpan<u8>, salt: ReadOnlySpan<u8>, iterations: u32, outputLength: usize) -> u8[];
```

[Исходник](../../../stdlib/src/crypto.cyber#L381)
