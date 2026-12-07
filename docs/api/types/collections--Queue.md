# Queue

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L333)

```cyber
class Queue<T> : IReadOnlyCollection<T>, IDisposable
```

## Члены типа

### `new`

```cyber
new();
```

[Исходник](../../../stdlib/src/collections.cyber#L338)

### `new`

```cyber
new(capacity: i32);
```

[Исходник](../../../stdlib/src/collections.cyber#L344)

### `Count`

```cyber
pub prop Count: i32;
```

[Исходник](../../../stdlib/src/collections.cyber#L358)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L359)

### `Enqueue`

```cyber
pub fn Enqueue(value: T) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L388)

### `Dequeue`

```cyber
pub fn Dequeue() -> T;
```

[Исходник](../../../stdlib/src/collections.cyber#L398)

### `Peek`

```cyber
pub fn Peek() -> T;
```

[Исходник](../../../stdlib/src/collections.cyber#L411)

### `TryDequeue`

```cyber
pub fn TryDequeue() -> Option<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L418)

### `TryPeek`

```cyber
pub fn TryPeek() -> Option<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L425)

### `Contains`

```cyber
pub fn Contains(value: T) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L432)

### `Clear`

```cyber
pub fn Clear() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L443)

### `ToArray`

```cyber
pub fn ToArray() -> T[];
```

[Исходник](../../../stdlib/src/collections.cyber#L453)

### `GetEnumerator`

```cyber
pub fn GetEnumerator() -> IEnumerator<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L463)

### `Dispose`

```cyber
pub fn Dispose() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L468)
