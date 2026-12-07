# IList

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L32)

```cyber
interface IList<T> : ICollection<T>
```

## Члены типа

### `Get`

```cyber
fn Get(index: i32) -> T;
```

[Исходник](../../../stdlib/src/collections.cyber#L33)

### `Set`

```cyber
fn Set(index: i32, value: T) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L34)

### `Insert`

```cyber
fn Insert(index: i32, value: T) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L35)

### `Remove`

```cyber
fn Remove(value: T) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L36)

### `RemoveAt`

```cyber
fn RemoveAt(index: i32) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L37)

### `IndexOf`

```cyber
fn IndexOf(value: T) -> i32;
```

[Исходник](../../../stdlib/src/collections.cyber#L38)
