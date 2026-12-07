# TimeSpan

[Документация](../../README.md) · [Модули](../README.md) · [std/time](../modules/time.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/time.cyber#L7)

```cyber
readonly struct TimeSpan : IComparable<TimeSpan>, IEquatable<TimeSpan>
```

TimeSpan is deterministic pure data. UtcNow/Stopwatch cross the OS/VM boundary and are capability-gated because wall/monotonic clocks are observable nondeterministic state.

## Члены типа

### `new`

```cyber
new(ticks: i64);
```

[Исходник](../../../stdlib/src/time.cyber#L10)

### `Zero`

```cyber
pub static fn Zero() -> TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L14)

### `FromTicks`

```cyber
pub static fn FromTicks(value: i64) -> TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L17)

### `FromMilliseconds`

```cyber
pub static fn FromMilliseconds(value: i64) -> TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L20)

### `FromSeconds`

```cyber
pub static fn FromSeconds(value: i64) -> TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L26)

### `FromMinutes`

```cyber
pub static fn FromMinutes(value: i64) -> TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L32)

### `FromHours`

```cyber
pub static fn FromHours(value: i64) -> TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L38)

### `FromDays`

```cyber
pub static fn FromDays(value: i64) -> TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L44)

### `Ticks`

```cyber
pub prop Ticks: i64;
```

[Исходник](../../../stdlib/src/time.cyber#L51)

### `TotalMilliseconds`

```cyber
pub prop TotalMilliseconds: f64;
```

[Исходник](../../../stdlib/src/time.cyber#L52)

### `TotalSeconds`

```cyber
pub prop TotalSeconds: f64;
```

[Исходник](../../../stdlib/src/time.cyber#L53)

### `TotalMinutes`

```cyber
pub prop TotalMinutes: f64;
```

[Исходник](../../../stdlib/src/time.cyber#L54)

### `TotalHours`

```cyber
pub prop TotalHours: f64;
```

[Исходник](../../../stdlib/src/time.cyber#L55)

### `TotalDays`

```cyber
pub prop TotalDays: f64;
```

[Исходник](../../../stdlib/src/time.cyber#L56)

### `Add`

```cyber
pub fn Add(other: TimeSpan) -> TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L58)

### `Subtract`

```cyber
pub fn Subtract(other: TimeSpan) -> TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L65)

### `Negate`

```cyber
pub fn Negate() -> TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L71)

### `CompareTo`

```cyber
pub fn CompareTo(other: TimeSpan) -> i32;
```

[Исходник](../../../stdlib/src/time.cyber#L77)

### `Equals`

```cyber
pub fn Equals(other: TimeSpan) -> bool;
```

[Исходник](../../../stdlib/src/time.cyber#L80)
