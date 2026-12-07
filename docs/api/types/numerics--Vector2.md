# Vector2

[Документация](../../README.md) · [Модули](../README.md) · [std/numerics](../modules/numerics.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/numerics.cyber#L44)

```cyber
readonly struct Vector2 : IEquatable<Vector2>
```

## Члены типа

### `new`

```cyber
new(x: f32, y: f32);
```

[Исходник](../../../stdlib/src/numerics.cyber#L48)

### `X`

```cyber
pub prop X: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L53)

### `Y`

```cyber
pub prop Y: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L54)

### `Zero`

```cyber
pub static fn Zero() -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L56)

### `One`

```cyber
pub static fn One() -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L59)

### `UnitX`

```cyber
pub static fn UnitX() -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L62)

### `UnitY`

```cyber
pub static fn UnitY() -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L65)

### `LengthSquared`

```cyber
pub fn LengthSquared() -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L69)

### `Length`

```cyber
pub fn Length() -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L72)

### `Normalize`

```cyber
pub fn Normalize() -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L75)

### `Add`

```cyber
pub fn Add(other: Vector2) -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L82)

### `Subtract`

```cyber
pub fn Subtract(other: Vector2) -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L85)

### `Scale`

```cyber
pub fn Scale(value: f32) -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L88)

### `Dot`

```cyber
pub fn Dot(other: Vector2) -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L91)

### `DistanceSquared`

```cyber
pub fn DistanceSquared(other: Vector2) -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L94)

### `Distance`

```cyber
pub fn Distance(other: Vector2) -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L97)

### `Equals`

```cyber
pub fn Equals(other: Vector2) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L100)

### `+`

```cyber
pub oper +(other: Vector2) -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L103)

### `-`

```cyber
pub oper -(other: Vector2) -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L104)

### `*`

```cyber
pub oper *(value: f32) -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L105)

### `oper`

```cyber
pub oper ==(other: Vector2) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L106)

### `!`

```cyber
pub oper !=(other: Vector2) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L107)

### `Lerp`

```cyber
pub static fn Lerp(a: Vector2, b: Vector2, t: f32) -> Vector2;
```

[Исходник](../../../stdlib/src/numerics.cyber#L108)
