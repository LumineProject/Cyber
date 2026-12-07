# HashSet

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L596)

```cyber
class HashSet<T> : ISet<T>, IReadOnlySet<T>, IDisposable
```

Baseline HashSet semantics are implemented entirely in Cyber. The first implementation deliberately uses a compact linear backing store; hashing/bucket policies can evolve in stdlib without changing the language/compiler ABI.

## Члены типа

### `new`

```cyber
new();
```

[Исходник](../../../stdlib/src/collections.cyber#L599)

### `new`

```cyber
new(capacity: i32);
```

[Исходник](../../../stdlib/src/collections.cyber#L602)

### `Count`

```cyber
pub prop Count: i32;
```

[Исходник](../../../stdlib/src/collections.cyber#L610)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L611)

### `Add`

```cyber
pub fn Add(value: T) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L613)

### `Remove`

```cyber
pub fn Remove(value: T) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L621)

### `Contains`

```cyber
pub fn Contains(value: T) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L624)

### `UnionWith`

```cyber
pub fn UnionWith(values: ReadOnlySpan<T>) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L628)

### `ExceptWith`

```cyber
pub fn ExceptWith(values: ReadOnlySpan<T>) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L636)

### `IsSubsetOf`

```cyber
pub fn IsSubsetOf(values: ReadOnlySpan<T>) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L644)

### `Clear`

```cyber
pub fn Clear() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L665)

### `ToArray`

```cyber
pub fn ToArray() -> T[];
```

[Исходник](../../../stdlib/src/collections.cyber#L668)

### `GetEnumerator`

```cyber
pub fn GetEnumerator() -> IEnumerator<T>;
```

[Исходник](../../../stdlib/src/collections.cyber#L671)

### `Dispose`

```cyber
pub fn Dispose() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L674)
