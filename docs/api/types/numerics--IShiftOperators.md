# IShiftOperators

[Документация](../../README.md) · [Модули](../README.md) · [std/numerics](../modules/numerics.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/numerics.cyber#L35)

```cyber
interface IShiftOperators<TSelf, TOther, TResult>
```

## Члены типа

### `ShiftLeft`

```cyber
static fn ShiftLeft(value: TSelf, amount: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L36)

### `ShiftRight`

```cyber
static fn ShiftRight(value: TSelf, amount: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L37)
