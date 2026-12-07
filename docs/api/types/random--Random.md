# Random

[Документация](../../README.md) · [Модули](../README.md) · [std/random](../modules/random.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/random.cyber#L9)

```cyber
struct Random
```

Random is a seedable xoshiro256** PRNG. It never accesses operating-system entropy, making it suitable for simulations, tests and deterministic sandbox profiles. Security-sensitive random values are provided separately by std/cryptorandom.

## Члены типа

### `new`

```cyber
new(seed: u64);
```

[Исходник](../../../stdlib/src/random.cyber#L25)

### `NextU64`

```cyber
pub fn NextU64() -> u64;
```

[Исходник](../../../stdlib/src/random.cyber#L36)

### `NextU32`

```cyber
pub fn NextU32() -> u32;
```

[Исходник](../../../stdlib/src/random.cyber#L48)

### `NextBool`

```cyber
pub fn NextBool() -> bool;
```

[Исходник](../../../stdlib/src/random.cyber#L52)

### `NextInt`

```cyber
pub fn NextInt(maxExclusive: i32) -> i32;
```

[Исходник](../../../stdlib/src/random.cyber#L56)

### `NextInt`

```cyber
pub fn NextInt(minInclusive: i32, maxExclusive: i32) -> i32;
```

[Исходник](../../../stdlib/src/random.cyber#L71)

### `NextDouble`

```cyber
pub fn NextDouble() -> f64;
```

[Исходник](../../../stdlib/src/random.cyber#L90)

### `NextFloat`

```cyber
pub fn NextFloat() -> f32;
```

[Исходник](../../../stdlib/src/random.cyber#L95)

### `Fill`

```cyber
pub fn Fill(destination: Span<u8>) -> void;
```

[Исходник](../../../stdlib/src/random.cyber#L100)

### `Shuffle`

```cyber
pub fn Shuffle<T>(values: Span<T>) -> void;
```

[Исходник](../../../stdlib/src/random.cyber#L122)
