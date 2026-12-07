# ArrayEnumerator

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L77)

```cyber
class ArrayEnumerator<T> : IEnumerator<T>
```

## Члены типа

### `new`

```cyber
new(items: T[], count: i32);
```

[Исходник](../../../stdlib/src/collections.cyber#L83)

### `Current`

```cyber
pub fn Current() -> T;
```

[Исходник](../../../stdlib/src/collections.cyber#L90)

### `MoveNext`

```cyber
pub fn MoveNext() -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L97)

### `Dispose`

```cyber
pub fn Dispose() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L108)
