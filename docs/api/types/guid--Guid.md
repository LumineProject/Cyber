# Guid

[Документация](../../README.md) · [Модули](../README.md) · [std/guid](../modules/guid.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/guid.cyber#L8)

```cyber
readonly struct Guid : IEquatable<Guid>
```

The byte representation follows RFC 4122/network order; formatting is canonical lowercase.

## Члены типа

### `new`

```cyber
new(bytes: u8[]);
```

[Исходник](../../../stdlib/src/guid.cyber#L11)

### `Empty`

```cyber
pub static fn Empty() -> Guid;
```

[Исходник](../../../stdlib/src/guid.cyber#L20)

### `NewGuid`

```cyber
pub static fn NewGuid() -> Guid;
```

[Исходник](../../../stdlib/src/guid.cyber#L24)

### `TryParse`

```cyber
pub static fn TryParse(text: ReadOnlySpan<u8>, out result: Guid) -> bool;
```

[Исходник](../../../stdlib/src/guid.cyber#L47)

### `Parse`

```cyber
pub static fn Parse(text: ReadOnlySpan<u8>) -> Guid;
```

[Исходник](../../../stdlib/src/guid.cyber#L76)

### `ToByteArray`

```cyber
pub fn ToByteArray() -> u8[];
```

[Исходник](../../../stdlib/src/guid.cyber#L81)

### `ToString`

```cyber
pub fn ToString() -> string8;
```

[Исходник](../../../stdlib/src/guid.cyber#L87)

### `Equals`

```cyber
pub fn Equals(other: Guid) -> bool;
```

[Исходник](../../../stdlib/src/guid.cyber#L105)

### `GetHashCode`

```cyber
pub fn GetHashCode() -> i32;
```

[Исходник](../../../stdlib/src/guid.cyber#L110)
