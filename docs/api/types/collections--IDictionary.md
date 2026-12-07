# IDictionary

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L698)

```cyber
interface IDictionary<TKey, TValue> : IReadOnlyDictionary<TKey, TValue>
```

## Члены типа

### `Add`

```cyber
fn Add(key: TKey, value: TValue) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L699)

### `Set`

```cyber
fn Set(key: TKey, value: TValue) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L700)

### `Remove`

```cyber
fn Remove(key: TKey) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L701)

### `Clear`

```cyber
fn Clear() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L702)
