# IEqualityOperators

[Документация](../../README.md) · [Модули](../README.md) · [std/numerics](../modules/numerics.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/numerics.cyber#L24)

```cyber
interface IEqualityOperators<TSelf, TOther, TResult>
```

## Члены типа

### `Equal`

```cyber
static fn Equal(left: TSelf, right: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L25)

### `NotEqual`

```cyber
static fn NotEqual(left: TSelf, right: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L26)
