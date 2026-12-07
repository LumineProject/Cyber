# IReadOnlyDictionary

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L692)

```cyber
interface IReadOnlyDictionary<TKey, TValue> : IReadOnlyCollection<KeyValuePair<TKey, TValue>>
```

## Члены типа

### `ContainsKey`

```cyber
fn ContainsKey(key: TKey) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L693)

### `Get`

```cyber
fn Get(key: TKey) -> TValue;
```

[Исходник](../../../stdlib/src/collections.cyber#L694)

### `TryGetValue`

```cyber
fn TryGetValue(key: TKey, out value: TValue) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L695)
