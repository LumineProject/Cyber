# ChaCha20

[Документация](../../README.md) · [Модули](../README.md) · [std/crypto](../modules/crypto.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/crypto.cyber#L453)

```cyber
struct ChaCha20
```

## Члены типа

### `Block`

```cyber
pub static fn Block(key: ReadOnlySpan<u8>, nonce: ReadOnlySpan<u8>, counter: u32, destination: Span<u8>) -> void;
```

[Исходник](../../../stdlib/src/crypto.cyber#L485)

### `XorKeyStream`

```cyber
pub static fn XorKeyStream(key: ReadOnlySpan<u8>, nonce: ReadOnlySpan<u8>, counter: u32, source: ReadOnlySpan<u8>, destination: Span<u8>) -> void;
```

[Исходник](../../../stdlib/src/crypto.cyber#L536)
