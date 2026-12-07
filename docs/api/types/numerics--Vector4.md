# Vector4

[Документация](../../README.md) · [Модули](../README.md) · [std/numerics](../modules/numerics.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/numerics.cyber#L194)

```cyber
readonly struct Vector4 : IEquatable<Vector4>
```

## Члены типа

### `new`

```cyber
new(x: f32, y: f32, z: f32, w: f32);
```

[Исходник](../../../stdlib/src/numerics.cyber#L200)

### `X`

```cyber
pub prop X: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L207)

### `Y`

```cyber
pub prop Y: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L208)

### `Z`

```cyber
pub prop Z: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L209)

### `W`

```cyber
pub prop W: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L210)

### `Zero`

```cyber
pub static fn Zero() -> Vector4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L212)

### `One`

```cyber
pub static fn One() -> Vector4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L215)

### `LengthSquared`

```cyber
pub fn LengthSquared() -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L219)

### `Length`

```cyber
pub fn Length() -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L222)

### `Normalize`

```cyber
pub fn Normalize() -> Vector4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L225)

### `Add`

```cyber
pub fn Add(other: Vector4) -> Vector4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L232)

### `Subtract`

```cyber
pub fn Subtract(other: Vector4) -> Vector4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L235)

### `Scale`

```cyber
pub fn Scale(value: f32) -> Vector4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L238)

### `Dot`

```cyber
pub fn Dot(other: Vector4) -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L241)

### `Equals`

```cyber
pub fn Equals(other: Vector4) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L244)

### `+`

```cyber
pub oper +(other: Vector4) -> Vector4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L247)

### `-`

```cyber
pub oper -(other: Vector4) -> Vector4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L248)

### `*`

```cyber
pub oper *(value: f32) -> Vector4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L249)

### `oper`

```cyber
pub oper ==(other: Vector4) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L250)

### `!`

```cyber
pub oper !=(other: Vector4) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L251)
