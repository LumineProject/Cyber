# Dictionary

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L708)

```cyber
class Dictionary<TKey, TValue> : IDictionary<TKey, TValue>, IDisposable
```

Dictionary correctness is completely source-owned. The baseline uses compact parallel arrays and linear key lookup. A future stdlib-only implementation may replace this with open addressing/Robin-Hood hashing without changing compiler or VM ABI.

## Члены типа

### `new`

```cyber
new();
```

[Исходник](../../../stdlib/src/collections.cyber#L713)

### `new`

```cyber
new(capacity: i32);
```

[Исходник](../../../stdlib/src/collections.cyber#L719)

### `Count`

```cyber
pub prop Count: i32;
```

[Исходник](../../../stdlib/src/collections.cyber#L734)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L735)

### `Capacity`

```cyber
pub prop Capacity: i32;
```

[Исходник](../../../stdlib/src/collections.cyber#L736)

### `ContainsKey`

```cyber
pub fn ContainsKey(key: TKey) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L773)

### `ContainsValue`

```cyber
pub fn ContainsValue(value: TValue) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L777)

### `Add`

```cyber
pub fn Add(key: TKey, value: TValue) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L788)

### `Set`

```cyber
pub fn Set(key: TKey, value: TValue) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L801)

### `Get`

```cyber
pub fn Get(key: TKey) -> TValue;
```

[Исходник](../../../stdlib/src/collections.cyber#L810)

### `TryGet`

```cyber
pub fn TryGet(key: TKey) -> Option<TValue>;
```

[Исходник](../../../stdlib/src/collections.cyber#L818)

### `TryGetValue`

```cyber
pub fn TryGetValue(key: TKey, out value: TValue) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L826)

### `Remove`

```cyber
pub fn Remove(key: TKey) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L835)

### `Clear`

```cyber
pub fn Clear() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L850)

### `Keys`

```cyber
pub fn Keys() -> TKey[];
```

[Исходник](../../../stdlib/src/collections.cyber#L863)

### `Values`

```cyber
pub fn Values() -> TValue[];
```

[Исходник](../../../stdlib/src/collections.cyber#L873)

### `ToArray`

```cyber
pub fn ToArray() -> KeyValuePair<TKey, TValue>[];
```

[Исходник](../../../stdlib/src/collections.cyber#L883)

### `GetEnumerator`

```cyber
pub fn GetEnumerator() -> IEnumerator<KeyValuePair<TKey, TValue>>;
```

[Исходник](../../../stdlib/src/collections.cyber#L893)

### `Dispose`

```cyber
pub fn Dispose() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L898)
