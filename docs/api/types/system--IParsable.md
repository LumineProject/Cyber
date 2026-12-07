# IParsable

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L38)

```cyber
interface IParsable<TSelf>
```

## Члены типа

### `Parse`

```cyber
static fn Parse(value: string) -> TSelf;
```

[Исходник](../../../stdlib/src/system.cyber#L39)

### `TryParse`

```cyber
static fn TryParse(value: string, out result: TSelf) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L40)
