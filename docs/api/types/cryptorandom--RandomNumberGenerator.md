# RandomNumberGenerator

[Документация](../../README.md) · [Модули](../README.md) · [std/cryptorandom](../modules/cryptorandom.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/cryptorandom.cyber#L69)

```cyber
struct RandomNumberGenerator
```

## Члены типа

### `Fill`

```cyber
pub static fn Fill(destination: Span<u8>) -> void;
```

[Исходник](../../../stdlib/src/cryptorandom.cyber#L70)

### `GetBytes`

```cyber
pub static fn GetBytes(length: usize) -> u8[];
```

[Исходник](../../../stdlib/src/cryptorandom.cyber#L77)

### `GetUInt32`

```cyber
pub static fn GetUInt32() -> u32;
```

[Исходник](../../../stdlib/src/cryptorandom.cyber#L83)

### `GetUInt64`

```cyber
pub static fn GetUInt64() -> u64;
```

[Исходник](../../../stdlib/src/cryptorandom.cyber#L94)

### `GetInt32`

```cyber
pub static fn GetInt32(maxExclusive: i32) -> i32;
```

[Исходник](../../../stdlib/src/cryptorandom.cyber#L109)

### `GetInt32`

```cyber
pub static fn GetInt32(minInclusive: i32, maxExclusive: i32) -> i32;
```

[Исходник](../../../stdlib/src/cryptorandom.cyber#L124)
