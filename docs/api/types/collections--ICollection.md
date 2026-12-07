# ICollection

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L25)

```cyber
interface ICollection<T> : IEnumerable<T>
```

## Члены типа

### `Count`

```cyber
prop Count: i32;
```

[Исходник](../../../stdlib/src/collections.cyber#L26)

### `Add`

```cyber
fn Add(value: T) -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L27)

### `Contains`

```cyber
fn Contains(value: T) -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L28)

### `Clear`

```cyber
fn Clear() -> void;
```

[Исходник](../../../stdlib/src/collections.cyber#L29)
