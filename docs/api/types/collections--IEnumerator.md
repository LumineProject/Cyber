# IEnumerator

[Документация](../../README.md) · [Модули](../README.md) · [std/collections](../modules/collections.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/collections.cyber#L8)

```cyber
interface IEnumerator<T> : IDisposable
```

 Concrete collections are implemented in Cyber over the source-owned Array<T> standard type. There is no cyber.collections.* lowering in Cyber.Compiler for these implementations.

## Члены типа

### `Current`

```cyber
fn Current() -> T;
```

[Исходник](../../../stdlib/src/collections.cyber#L9)

### `MoveNext`

```cyber
fn MoveNext() -> bool;
```

[Исходник](../../../stdlib/src/collections.cyber#L10)
