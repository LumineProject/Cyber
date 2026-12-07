# Sha512

[Документация](../../README.md) · [Модули](../README.md) · [std/crypto](../modules/crypto.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/crypto.cyber#L800)

```cyber
struct Sha512
```

SHA-512 / HMAC-SHA512 for signatures, key derivation and protocols that require the SHA-2/64 family.

## Члены типа

### `HashData`

```cyber
pub static fn HashData(data:ReadOnlySpan<u8>)->u8[];
```

[Исходник](../../../stdlib/src/crypto.cyber#L911)

### `HashData`

```cyber
pub static fn HashData(data:ReadOnlySpan<u8>,destination:Span<u8>)->void;
```

[Исходник](../../../stdlib/src/crypto.cyber#L916)
