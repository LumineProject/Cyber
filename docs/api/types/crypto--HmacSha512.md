# HmacSha512

[Документация](../../README.md) · [Модули](../README.md) · [std/crypto](../modules/crypto.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/crypto.cyber#L1009)

```cyber
struct HmacSha512
```

## Члены типа

### `HashData`

```cyber
pub static fn HashData(key:ReadOnlySpan<u8>,data:ReadOnlySpan<u8>)->u8[];
```

[Исходник](../../../stdlib/src/crypto.cyber#L1010)

### `HashData`

```cyber
pub static fn HashData(key:ReadOnlySpan<u8>,data:ReadOnlySpan<u8>,destination:Span<u8>)->void;
```

[Исходник](../../../stdlib/src/crypto.cyber#L1015)
