# IComparisonOperators

[Документация](../../README.md) · [Модули](../README.md) · [std/numerics](../modules/numerics.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/numerics.cyber#L16)

```cyber
interface IComparisonOperators<TSelf, TOther, TResult>
```

## Члены типа

### `LessThan`

```cyber
static fn LessThan(left: TSelf, right: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L17)

### `LessThanOrEqual`

```cyber
static fn LessThanOrEqual(left: TSelf, right: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L18)

### `GreaterThan`

```cyber
static fn GreaterThan(left: TSelf, right: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L19)

### `GreaterThanOrEqual`

```cyber
static fn GreaterThanOrEqual(left: TSelf, right: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L20)
