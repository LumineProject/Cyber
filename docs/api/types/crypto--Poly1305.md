# Poly1305

[Документация](../../README.md) · [Модули](../README.md) · [std/crypto](../modules/crypto.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/crypto.cyber#L569)

```cyber
struct Poly1305
```

## Члены типа

### `ComputeTag`

```cyber
pub static fn ComputeTag(key: ReadOnlySpan<u8>, message: ReadOnlySpan<u8>, destination: Span<u8>) -> void;
```

[Исходник](../../../stdlib/src/crypto.cyber#L580)
