# HkdfSha512

[Документация](../../README.md) · [Модули](../README.md) · [std/crypto](../modules/crypto.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/crypto.cyber#L1049)

```cyber
struct HkdfSha512
```

RFC 5869 HKDF using HMAC-SHA512.

## Члены типа

### `Extract`

```cyber
pub static fn Extract(salt: ReadOnlySpan<u8>, inputKeyMaterial: ReadOnlySpan<u8>) -> u8[];
```

[Исходник](../../../stdlib/src/crypto.cyber#L1050)

### `Expand`

```cyber
pub static fn Expand(pseudorandomKey: ReadOnlySpan<u8>, info: ReadOnlySpan<u8>, outputLength: usize) -> u8[];
```

[Исходник](../../../stdlib/src/crypto.cyber#L1054)

### `DeriveKey`

```cyber
pub static fn DeriveKey(inputKeyMaterial: ReadOnlySpan<u8>, salt: ReadOnlySpan<u8>, info: ReadOnlySpan<u8>, outputLength: usize) -> u8[];
```

[Исходник](../../../stdlib/src/crypto.cyber#L1116)
