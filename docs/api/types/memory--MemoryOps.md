# MemoryOps

[Документация](../../README.md) · [Модули](../README.md) · [std/memory](../modules/memory.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/memory.cyber#L6)

```cyber
struct MemoryOps
```

These helpers are ordinary Cyber code. Volatile/atomic/MMIO operations are intentionally not emulated here because those require compiler/backend memory semantics.

## Члены типа

### `Copy`

```cyber
pub static fn Copy<T>(source: T*, destination: T*, count: usize) -> void;
```

[Исходник](../../../stdlib/src/memory.cyber#L7)

### `Move`

```cyber
pub static fn Move<T>(source: T*, destination: T*, count: usize) -> void;
```

[Исходник](../../../stdlib/src/memory.cyber#L23)

### `Fill`

```cyber
pub static fn Fill<T>(destination: T*, count: usize, value: T) -> void;
```

[Исходник](../../../stdlib/src/memory.cyber#L50)

### `Zero`

```cyber
pub static fn Zero(destination: u8*, byteCount: usize) -> void;
```

[Исходник](../../../stdlib/src/memory.cyber#L66)

### `Compare`

```cyber
pub static fn Compare(left: u8*, right: u8*, byteCount: usize) -> i32;
```

[Исходник](../../../stdlib/src/memory.cyber#L70)

### `AlignDown`

```cyber
pub static pure fn AlignDown(value: usize, alignment: usize) -> usize;
```

[Исходник](../../../stdlib/src/memory.cyber#L94)

### `AlignUp`

```cyber
pub static pure fn AlignUp(value: usize, alignment: usize) -> usize;
```

[Исходник](../../../stdlib/src/memory.cyber#L101)

### `IsAligned`

```cyber
pub static pure fn IsAligned(value: usize, alignment: usize) -> bool;
```

[Исходник](../../../stdlib/src/memory.cyber#L112)
