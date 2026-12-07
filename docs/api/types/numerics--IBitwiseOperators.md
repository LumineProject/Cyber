# IBitwiseOperators

[Документация](../../README.md) · [Модули](../README.md) · [std/numerics](../modules/numerics.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/numerics.cyber#L11)

```cyber
interface IBitwiseOperators<TSelf, TOther, TResult>
```

## Члены типа

### `BitAnd`

```cyber
static fn BitAnd(left: TSelf, right: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L12)

### `BitOr`

```cyber
static fn BitOr(left: TSelf, right: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L13)

### `BitXor`

```cyber
static fn BitXor(left: TSelf, right: TOther) -> TResult;
```

[Исходник](../../../stdlib/src/numerics.cyber#L14)
