# CryptographicOperations

[Документация](../../README.md) · [Модули](../README.md) · [std/crypto](../modules/crypto.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/crypto.cyber#L11)

```cyber
struct CryptographicOperations
```

Portable source-owned implementations with standard algorithms and explicit span APIs. High-level authenticated encryption is ChaCha20-Poly1305 (RFC 8439). Raw ChaCha20 is exposed for protocol implementations, but applications should prefer the AEAD API.

## Члены типа

### `FixedTimeEquals`

```cyber
pub static fn FixedTimeEquals(left: ReadOnlySpan<u8>, right: ReadOnlySpan<u8>) -> bool;
```

[Исходник](../../../stdlib/src/crypto.cyber#L12)

### `ZeroMemory`

```cyber
pub static fn ZeroMemory(destination: Span<u8>) -> void;
```

[Исходник](../../../stdlib/src/crypto.cyber#L25)
