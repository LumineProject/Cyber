# Math

[Документация](../../README.md) · [Модули](../README.md) · [std/math](../modules/math.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/math.cyber#L4)

```cyber
struct Math
```

Ordinary Cyber implementation. The compiler has no std.math dispatch table.

## Члены типа

### `Pi`

```cyber
pub static pure fn Pi() -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L5)

### `Tau`

```cyber
pub static pure fn Tau() -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L8)

### `E`

```cyber
pub static pure fn E() -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L11)

### `Abs`

```cyber
pub static pure fn Abs(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L15)

### `Abs`

```cyber
pub static pure fn Abs(value: f32) -> f32;
```

[Исходник](../../../stdlib/src/math.cyber#L21)

### `Abs`

```cyber
pub static pure fn Abs(value: i32) -> i32;
```

[Исходник](../../../stdlib/src/math.cyber#L24)

### `Abs`

```cyber
pub static pure fn Abs(value: i64) -> i64;
```

[Исходник](../../../stdlib/src/math.cyber#L30)

### `Min`

```cyber
pub static pure fn Min<T>(a: T, b: T) -> T;
```

[Исходник](../../../stdlib/src/math.cyber#L37)

### `Max`

```cyber
pub static pure fn Max<T>(a: T, b: T) -> T;
```

[Исходник](../../../stdlib/src/math.cyber#L40)

### `Clamp`

```cyber
pub static pure fn Clamp<T>(value: T, minimum: T, maximum: T) -> T;
```

[Исходник](../../../stdlib/src/math.cyber#L43)

### `Lerp`

```cyber
pub static pure fn Lerp(a: f64, b: f64, t: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L56)

### `Lerp`

```cyber
pub static pure fn Lerp(a: f32, b: f32, t: f32) -> f32;
```

[Исходник](../../../stdlib/src/math.cyber#L59)

### `Sqrt`

```cyber
pub static pure fn Sqrt(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L63)

### `Sin`

```cyber
pub static pure fn Sin(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L140)

### `Cos`

```cyber
pub static pure fn Cos(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L158)

### `Tan`

```cyber
pub static pure fn Tan(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L176)

### `PowI`

```cyber
pub static pure fn PowI(value: f64, exponent: i32) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L180)

### `Exp`

```cyber
pub static pure fn Exp(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L198)

### `IsNaN`

```cyber
pub static pure fn IsNaN(value: f64) -> bool;
```

[Исходник](../../../stdlib/src/math.cyber#L226)

### `IsFinite`

```cyber
pub static pure fn IsFinite(value: f64) -> bool;
```

[Исходник](../../../stdlib/src/math.cyber#L229)

### `Sign`

```cyber
pub static pure fn Sign(value: f64) -> i32;
```

[Исходник](../../../stdlib/src/math.cyber#L232)

### `Sign`

```cyber
pub static pure fn Sign(value: i64) -> i32;
```

[Исходник](../../../stdlib/src/math.cyber#L238)

### `DegreesToRadians`

```cyber
pub static pure fn DegreesToRadians(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L242)

### `RadiansToDegrees`

```cyber
pub static pure fn RadiansToDegrees(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L245)

### `Truncate`

```cyber
pub static pure fn Truncate(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L249)

### `Floor`

```cyber
pub static pure fn Floor(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L259)

### `Ceiling`

```cyber
pub static pure fn Ceiling(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L267)

### `Round`

```cyber
pub static pure fn Round(value: f64) -> f64;
```

Midpoint rounding away from zero, deterministic across runtimes.

[Исходник](../../../stdlib/src/math.cyber#L276)

### `Sqrt`

```cyber
pub static pure fn Sqrt(value: f32) -> f32;
```

[Исходник](../../../stdlib/src/math.cyber#L283)

### `Cbrt`

```cyber
pub static pure fn Cbrt(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L287)

### `Log`

```cyber
pub static pure fn Log(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L312)

### `Log2`

```cyber
pub static pure fn Log2(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L349)

### `Log10`

```cyber
pub static pure fn Log10(value: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L352)

### `Pow`

```cyber
pub static pure fn Pow(value: f64, exponent: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L356)

### `Hypot`

```cyber
pub static pure fn Hypot(x: f64, y: f64) -> f64;
```

[Исходник](../../../stdlib/src/math.cyber#L373)
