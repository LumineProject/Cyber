# Sha256

[Документация](../../README.md) · [Модули](../README.md) · [std/crypto](../modules/crypto.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/crypto.cyber#L34)

```cyber
struct Sha256
```

## Члены типа

### `HashData`

```cyber
pub static fn HashData(data: ReadOnlySpan<u8>) -> u8[];
```

[Исходник](../../../stdlib/src/crypto.cyber#L132)

### `HashData`

```cyber
pub static fn HashData(data: ReadOnlySpan<u8>, destination: Span<u8>) -> void;
```

[Исходник](../../../stdlib/src/crypto.cyber#L138)
