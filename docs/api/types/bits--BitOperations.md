# BitOperations

[Документация](../../README.md) · [Модули](../README.md) · [std/bits](../modules/bits.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/bits.cyber#L3)

```cyber
struct BitOperations
```

Source implementation keeps these helpers usable even where target-specific intrinsics are absent.

## Члены типа

### `ByteSwap`

```cyber
pub static pure fn ByteSwap(value: u16) -> u16;
```

[Исходник](../../../stdlib/src/bits.cyber#L4)

### `ByteSwap`

```cyber
pub static pure fn ByteSwap(value: u32) -> u32;
```

[Исходник](../../../stdlib/src/bits.cyber#L8)

### `ByteSwap`

```cyber
pub static pure fn ByteSwap(value: u64) -> u64;
```

[Исходник](../../../stdlib/src/bits.cyber#L15)

### `RotateLeft`

```cyber
pub static pure fn RotateLeft(value: u32, count: u32) -> u32;
```

[Исходник](../../../stdlib/src/bits.cyber#L21)

### `RotateRight`

```cyber
pub static pure fn RotateRight(value: u32, count: u32) -> u32;
```

[Исходник](../../../stdlib/src/bits.cyber#L29)

### `RotateLeft`

```cyber
pub static pure fn RotateLeft(value: u64, count: u32) -> u64;
```

[Исходник](../../../stdlib/src/bits.cyber#L37)

### `RotateRight`

```cyber
pub static pure fn RotateRight(value: u64, count: u32) -> u64;
```

[Исходник](../../../stdlib/src/bits.cyber#L45)

### `PopCount`

```cyber
pub static pure fn PopCount(value: u32) -> i32;
```

[Исходник](../../../stdlib/src/bits.cyber#L53)

### `PopCount`

```cyber
pub static pure fn PopCount(value: u64) -> i32;
```

[Исходник](../../../stdlib/src/bits.cyber#L63)

### `LeadingZeroCount`

```cyber
pub static pure fn LeadingZeroCount(value: u32) -> i32;
```

[Исходник](../../../stdlib/src/bits.cyber#L73)

### `TrailingZeroCount`

```cyber
pub static pure fn TrailingZeroCount(value: u32) -> i32;
```

[Исходник](../../../stdlib/src/bits.cyber#L86)

### `LeadingZeroCount`

```cyber
pub static pure fn LeadingZeroCount(value: u64) -> i32;
```

[Исходник](../../../stdlib/src/bits.cyber#L99)

### `TrailingZeroCount`

```cyber
pub static pure fn TrailingZeroCount(value: u64) -> i32;
```

[Исходник](../../../stdlib/src/bits.cyber#L112)

### `IsPowerOfTwo`

```cyber
pub static pure fn IsPowerOfTwo(value: u32) -> bool;
```

[Исходник](../../../stdlib/src/bits.cyber#L126)

### `IsPowerOfTwo`

```cyber
pub static pure fn IsPowerOfTwo(value: u64) -> bool;
```

[Исходник](../../../stdlib/src/bits.cyber#L129)

### `Log2`

```cyber
pub static pure fn Log2(value: u32) -> i32;
```

[Исходник](../../../stdlib/src/bits.cyber#L133)

### `Log2`

```cyber
pub static pure fn Log2(value: u64) -> i32;
```

[Исходник](../../../stdlib/src/bits.cyber#L139)

### `RoundUpToPowerOfTwo`

```cyber
pub static pure fn RoundUpToPowerOfTwo(value: u32) -> u32;
```

[Исходник](../../../stdlib/src/bits.cyber#L146)

### `RoundUpToPowerOfTwo`

```cyber
pub static pure fn RoundUpToPowerOfTwo(value: u64) -> u64;
```

[Исходник](../../../stdlib/src/bits.cyber#L162)

### `ReverseBits`

```cyber
pub static pure fn ReverseBits(value: u32) -> u32;
```

[Исходник](../../../stdlib/src/bits.cyber#L179)

### `ReverseBits`

```cyber
pub static pure fn ReverseBits(value: u64) -> u64;
```

[Исходник](../../../stdlib/src/bits.cyber#L188)
