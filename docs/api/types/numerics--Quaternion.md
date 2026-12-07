# Quaternion

[Документация](../../README.md) · [Модули](../README.md) · [std/numerics](../modules/numerics.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/numerics.cyber#L254)

```cyber
readonly struct Quaternion : IEquatable<Quaternion>
```

## Члены типа

### `new`

```cyber
new(x: f32, y: f32, z: f32, w: f32);
```

[Исходник](../../../stdlib/src/numerics.cyber#L260)

### `X`

```cyber
pub prop X: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L267)

### `Y`

```cyber
pub prop Y: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L268)

### `Z`

```cyber
pub prop Z: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L269)

### `W`

```cyber
pub prop W: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L270)

### `Identity`

```cyber
pub static fn Identity() -> Quaternion;
```

[Исходник](../../../stdlib/src/numerics.cyber#L272)

### `LengthSquared`

```cyber
pub fn LengthSquared() -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L275)

### `Length`

```cyber
pub fn Length() -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L278)

### `Normalize`

```cyber
pub fn Normalize() -> Quaternion;
```

[Исходник](../../../stdlib/src/numerics.cyber#L281)

### `Conjugate`

```cyber
pub fn Conjugate() -> Quaternion;
```

[Исходник](../../../stdlib/src/numerics.cyber#L289)

### `Multiply`

```cyber
pub fn Multiply(other: Quaternion) -> Quaternion;
```

[Исходник](../../../stdlib/src/numerics.cyber#L292)

### `Equals`

```cyber
pub fn Equals(other: Quaternion) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L299)

### `*`

```cyber
pub oper *(other: Quaternion) -> Quaternion;
```

[Исходник](../../../stdlib/src/numerics.cyber#L302)

### `oper`

```cyber
pub oper ==(other: Quaternion) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L303)

### `!`

```cyber
pub oper !=(other: Quaternion) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L304)
