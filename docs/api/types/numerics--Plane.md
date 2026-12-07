# Plane

[Документация](../../README.md) · [Модули](../README.md) · [std/numerics](../modules/numerics.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/numerics.cyber#L395)

```cyber
readonly struct Plane : IEquatable<Plane>
```

## Члены типа

### `new`

```cyber
new(normal: Vector3, d: f32);
```

[Исходник](../../../stdlib/src/numerics.cyber#L399)

### `Normal`

```cyber
pub prop Normal: Vector3;
```

[Исходник](../../../stdlib/src/numerics.cyber#L404)

### `D`

```cyber
pub prop D: f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L405)

### `Normalize`

```cyber
pub fn Normalize() -> Plane;
```

[Исходник](../../../stdlib/src/numerics.cyber#L407)

### `DotCoordinate`

```cyber
pub fn DotCoordinate(point: Vector3) -> f32;
```

[Исходник](../../../stdlib/src/numerics.cyber#L416)

### `Equals`

```cyber
pub fn Equals(other: Plane) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L419)

### `oper`

```cyber
pub oper ==(other: Plane) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L422)

### `!`

```cyber
pub oper !=(other: Plane) -> bool;
```

[Исходник](../../../stdlib/src/numerics.cyber#L423)
