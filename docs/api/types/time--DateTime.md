# DateTime

[Документация](../../README.md) · [Модули](../README.md) · [std/time](../modules/time.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/time.cyber#L174)

```cyber
readonly struct DateTime
```

## Члены типа

### `new`

```cyber
new(unixMilliseconds:i64);
```

[Исходник](../../../stdlib/src/time.cyber#L176)

### `UtcNow`

```cyber
pub static fn UtcNow() -> DateTime;
```

[Исходник](../../../stdlib/src/time.cyber#L179)

### `FromUnixTimeMilliseconds`

```cyber
pub static fn FromUnixTimeMilliseconds(value:i64)->DateTime;
```

[Исходник](../../../stdlib/src/time.cyber#L182)

### `FromUnixTimeSeconds`

```cyber
pub static fn FromUnixTimeSeconds(value:i64)->DateTime;
```

[Исходник](../../../stdlib/src/time.cyber#L185)

### `UnixMilliseconds`

```cyber
pub prop UnixMilliseconds:i64;
```

[Исходник](../../../stdlib/src/time.cyber#L191)

### `UnixSeconds`

```cyber
pub prop UnixSeconds:i64;
```

[Исходник](../../../stdlib/src/time.cyber#L192)

### `Add`

```cyber
pub fn Add(value:TimeSpan)->DateTime;
```

[Исходник](../../../stdlib/src/time.cyber#L193)

### `Subtract`

```cyber
pub fn Subtract(other:DateTime)->TimeSpan;
```

[Исходник](../../../stdlib/src/time.cyber#L201)
