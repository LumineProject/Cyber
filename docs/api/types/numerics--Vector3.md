# Vector3

[Документация](../../README.md) · [Модули](../README.md) · [std/numerics](../modules/numerics.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/numerics.cyber#L113)

```cyber
readonly struct Vector3 : IEquatable<Vector3>
```

## Члены типа

### `new`

```cyber
new(x: f32, y: f32, z: f32);
```

[Исходник](../../../stdlib/src/numerics.cyber#L118)

### `X`

```cyber
pub prop X: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L124)

### `Y`

```cyber
pub prop Y: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L125)

### `Z`

```cyber
pub prop Z: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L126)

### `Zero`

```cyber
pub static fn Zero() -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L128)

### `One`

```cyber
pub static fn One() -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L131)

### `UnitX`

```cyber
pub static fn UnitX() -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L134)

### `UnitY`

```cyber
pub static fn UnitY() -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L137)

### `UnitZ`

```cyber
pub static fn UnitZ() -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L140)

### `LengthSquared`

```cyber
pub fn LengthSquared() -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L144)

### `Length`

```cyber
pub fn Length() -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L147)

### `Normalize`

```cyber
pub fn Normalize() -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L150)

### `Add`

```cyber
pub fn Add(other: Vector3) -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L157)

### `Subtract`

```cyber
pub fn Subtract(other: Vector3) -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L160)

### `Scale`

```cyber
pub fn Scale(value: f32) -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L163)

### `Dot`

```cyber
pub fn Dot(other: Vector3) -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L166)

### `Cross`

```cyber
pub fn Cross(other: Vector3) -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L169)

### `DistanceSquared`

```cyber
pub fn DistanceSquared(other: Vector3) -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L175)

### `Distance`

```cyber
pub fn Distance(other: Vector3) -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L178)

### `Equals`

```cyber
pub fn Equals(other: Vector3) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L181)

### `+`

```cyber
pub oper +(other: Vector3) -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L184)

### `-`

```cyber
pub oper -(other: Vector3) -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L185)

### `*`

```cyber
pub oper *(value: f32) -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L186)

### `oper`

```cyber
pub oper ==(other: Vector3) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L187)

### `!`

```cyber
pub oper !=(other: Vector3) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L188)

### `Lerp`

```cyber
pub static fn Lerp(a: Vector3, b: Vector3, t: f32) -> Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L189)
