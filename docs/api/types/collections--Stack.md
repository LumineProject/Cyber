# Stack

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L473)

```cyber
class Stack<T> : IReadOnlyCollection<T>, IDisposable
```

## Члены типа

### `new`

```cyber
new();
```

[Исходник](../../../stdlib/src/collections.cyber#L477)

### `new`

```cyber
new(capacity: i32);
```

[Исходник](../../../stdlib/src/collections.cyber#L482)

### `Count`

```cyber
pub prop Count: i32;
```

[Исходник](../../../stdlib/src/collections.cyber#L495)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L496)

### `Push`

```cyber
pub fn Push(value: T) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L515)

### `Pop`

```cyber
pub fn Pop() -> T;
```

[Исходник](../../../stdlib/src/collections.cyber#L524)

### `Peek`

```cyber
pub fn Peek() -> T;
```

[Исходник](../../../stdlib/src/collections.cyber#L532)

### `TryPop`

```cyber
pub fn TryPop() -> Option<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L539)

### `TryPeek`

```cyber
pub fn TryPeek() -> Option<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L546)

### `Contains`

```cyber
pub fn Contains(value: T) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L553)

### `Clear`

```cyber
pub fn Clear() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L564)

### `ToArray`

```cyber
pub fn ToArray() -> T[];
```

[Исходник](../../../stdlib/src/collections.cyber#L573)

### `GetEnumerator`

```cyber
pub fn GetEnumerator() -> IEnumerator<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L583)

### `Dispose`

```cyber
pub fn Dispose() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L588)
