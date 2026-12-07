# VolatileRef

[Документация](../../README.md) · [Модули](../README.md) · [std/atomic](../modules/atomic.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/atomic.cyber#L63)

```cyber
readonly struct VolatileRef<T>
```

## Члены типа

### `new`

```cyber
new(address: T*);
```

[Исходник](../../../stdlib/src/atomic.cyber#L66)

### `Load`

```cyber
pub fn Load() -> T;
```

[Исходник](../../../stdlib/src/atomic.cyber#L70)

### `Store`

```cyber
pub fn Store(value: T) -> void;
```

[Исходник](../../../stdlib/src/atomic.cyber#L73)
