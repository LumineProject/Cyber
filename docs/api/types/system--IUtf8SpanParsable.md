# IUtf8SpanParsable

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L48)

```cyber
interface IUtf8SpanParsable<TSelf>
```

## Члены типа

### `Parse`

```cyber
static fn Parse(value: ReadOnlySpan<u8>) -> TSelf;
```

[Исходник](../../../stdlib/src/system.cyber#L49)

### `TryParse`

```cyber
static fn TryParse(value: ReadOnlySpan<u8>, out result: TSelf) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L50)
