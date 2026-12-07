# ChaCha20Poly1305

[Документация](../../README.md) · [Модули](../README.md) · [std/crypto](../modules/crypto.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/crypto.cyber#L705)

```cyber
struct ChaCha20Poly1305
```

## Члены типа

### `Encrypt`

```cyber
pub static fn Encrypt(key: ReadOnlySpan<u8>, nonce: ReadOnlySpan<u8>, plaintext: ReadOnlySpan<u8>, associatedData: ReadOnlySpan<u8>, ciphertext: Span<u8>, tag: Span<u8>) -> void;
```

[Исходник](../../../stdlib/src/crypto.cyber#L706)

### `Decrypt`

```cyber
pub static fn Decrypt(key: ReadOnlySpan<u8>, nonce: ReadOnlySpan<u8>, ciphertext: ReadOnlySpan<u8>, associatedData: ReadOnlySpan<u8>, tag: ReadOnlySpan<u8>, plaintext: Span<u8>) -> bool;
```

[Исходник](../../../stdlib/src/crypto.cyber#L749)
