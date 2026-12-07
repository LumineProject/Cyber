# List

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L111)

```cyber
class List<T> : IList<T>, IReadOnlyList<T>, IDisposable
```

## Члены типа

### `new`

```cyber
new();
```

[Исходник](../../../stdlib/src/collections.cyber#L115)

### `new`

```cyber
new(capacity: i32);
```

[Исходник](../../../stdlib/src/collections.cyber#L120)

### `Count`

```cyber
pub prop Count: i32;
```

[Исходник](../../../stdlib/src/collections.cyber#L133)

### `Capacity`

```cyber
pub prop Capacity: i32;
```

[Исходник](../../../stdlib/src/collections.cyber#L134)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L135)

### `[]`

```cyber
pub oper [](index: usize) -> T&;
```

[Исходник](../../../stdlib/src/collections.cyber#L166)

### `Add`

```cyber
pub fn Add(value: T) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L173)

### `AddRange`

```cyber
pub fn AddRange(values: ReadOnlySpan<T>) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L182)

### `Get`

```cyber
pub fn Get(index: i32) -> T;
```

[Исходник](../../../stdlib/src/collections.cyber#L202)

### `Set`

```cyber
pub fn Set(index: i32, value: T) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L207)

### `TryGet`

```cyber
pub fn TryGet(index: i32) -> Option<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L212)

### `First`

```cyber
pub fn First() -> T;
```

[Исходник](../../../stdlib/src/collections.cyber#L219)

### `Last`

```cyber
pub fn Last() -> T;
```

[Исходник](../../../stdlib/src/collections.cyber#L226)

### `Insert`

```cyber
pub fn Insert(index: i32, value: T) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L233)

### `Remove`

```cyber
pub fn Remove(value: T) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L248)

### `RemoveAt`

```cyber
pub fn RemoveAt(index: i32) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L257)

### `RemoveRange`

```cyber
pub fn RemoveRange(index: i32, count: i32) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L267)

### `IndexOf`

```cyber
pub fn IndexOf(value: T) -> i32;
```

[Исходник](../../../stdlib/src/collections.cyber#L282)

### `Contains`

```cyber
pub fn Contains(value: T) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L293)

### `Clear`

```cyber
pub fn Clear() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L297)

### `ToArray`

```cyber
pub fn ToArray() -> T[];
```

[Исходник](../../../stdlib/src/collections.cyber#L306)

### `AsSpan`

```cyber
pub fn AsSpan() -> Span<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L316)

### `AsReadOnlySpan`

```cyber
pub fn AsReadOnlySpan() -> ReadOnlySpan<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L320)

### `GetEnumerator`

```cyber
pub fn GetEnumerator() -> IEnumerator<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L324)

### `Dispose`

```cyber
pub fn Dispose() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L328)
