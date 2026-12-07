# Matrix4x4

[Документация](../../README.md) · [Модули](../README.md) · [std/numerics](../modules/numerics.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/numerics.cyber#L307)

```cyber
readonly struct Matrix4x4 : IEquatable<Matrix4x4>
```

## Члены типа

### `new`

```cyber
new( m11: f32, m12: f32, m13: f32, m14: f32, m21: f32, m22: f32, m23: f32, m24: f32, m31: f32, m32: f32, m33: f32, m34: f32, m41: f32, m42: f32, m43: f32, m44: f32);
```

[Исходник](../../../stdlib/src/numerics.cyber#L325)

### `Identity`

```cyber
pub static fn Identity() -> Matrix4x4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L348)

### `CreateTranslation`

```cyber
pub static fn CreateTranslation(x: f32, y: f32, z: f32) -> Matrix4x4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L356)

### `Multiply`

```cyber
pub fn Multiply(b: Matrix4x4) -> Matrix4x4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L364)

### `Equals`

```cyber
pub fn Equals(other: Matrix4x4) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L384)

### `*`

```cyber
pub oper *(other: Matrix4x4) -> Matrix4x4;
```

[Исходник](../../../stdlib/src/numerics.cyber#L390)

### `oper`

```cyber
pub oper ==(other: Matrix4x4) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L391)

### `!`

```cyber
pub oper !=(other: Matrix4x4) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L392)
