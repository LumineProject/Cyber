# AtomicRef

[Документация](../../README.md) · [Модули](../README.md) · [std/atomic](../modules/atomic.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/atomic.cyber#L11)

```cyber
readonly struct AtomicRef<T>
```

Memory order is a *compile-time* property in Cyber. API methods therefore encode their order as literals; accepting a runtime order parameter here would be incorrect and the compiler deliberately rejects it.

## Члены типа

### `new`

```cyber
new(address: T*);
```

[Исходник](../../../stdlib/src/atomic.cyber#L14)

### `Load`

```cyber
pub fn Load() -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L18)

### `LoadAcquire`

```cyber
pub fn LoadAcquire() -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L21)

### `LoadRelaxed`

```cyber
pub fn LoadRelaxed() -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L24)

### `Store`

```cyber
pub fn Store(value: T) -> void;
```

[Исходник](../../../stdlib/src/atomic.cyber#L27)

### `StoreRelease`

```cyber
pub fn StoreRelease(value: T) -> void;
```

[Исходник](../../../stdlib/src/atomic.cyber#L30)

### `StoreRelaxed`

```cyber
pub fn StoreRelaxed(value: T) -> void;
```

[Исходник](../../../stdlib/src/atomic.cyber#L33)

### `Exchange`

```cyber
pub fn Exchange(value: T) -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L36)

### `CompareExchange`

```cyber
pub fn CompareExchange(expected: T, desired: T) -> T;
```

Returns the previous value; compare it with expected to detect success.

[Исходник](../../../stdlib/src/atomic.cyber#L40)

### `CompareExchangeAcqRel`

```cyber
pub fn CompareExchangeAcqRel(expected: T, desired: T) -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L43)

### `FetchAdd`

```cyber
pub fn FetchAdd(value: T) -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L46)

### `FetchSub`

```cyber
pub fn FetchSub(value: T) -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L49)

### `FetchAnd`

```cyber
pub fn FetchAnd(value: T) -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L52)

### `FetchOr`

```cyber
pub fn FetchOr(value: T) -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L55)

### `FetchXor`

```cyber
pub fn FetchXor(value: T) -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L58)
