# ISpanParsable

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L43)

```cyber
interface ISpanParsable<TSelf>
```

## Члены типа

### `Parse`

```cyber
static fn Parse(value: ReadOnlySpan<char>) -> TSelf;
```

[Исходник](../../../stdlib/src/system.cyber#L44)

### `TryParse`

```cyber
static fn TryParse(value: ReadOnlySpan<char>, out result: TSelf) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L45)
