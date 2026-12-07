# Array

[Документация](../../README.md) · [Модули](../README.md) · [std/core](../modules/core.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/core.cyber#L4)

```cyber
class Array<T>
```

Source-owned standard array. `T[]` in the standard language profile is syntax sugar for Array<T>; the compiler only performs the syntactic binding and knows nothing about this layout. This keeps array policy in std, like a C/C++ library abstraction.

## Члены типа

### `new`

```cyber
new(length: usize);
```

[Исходник](../../../stdlib/src/core.cyber#L8)

### `Length`

```cyber
pub prop Length: usize;
```

[Исходник](../../../stdlib/src/core.cyber#L25)

### `IsEmpty`

```cyber
pub prop IsEmpty: bool;
```

[Исходник](../../../stdlib/src/core.cyber#L26)

### `GetPtr`

```cyber
pub fn GetPtr() -> T*;
```

[Исходник](../../../stdlib/src/core.cyber#L28)

### `getPtr`

```cyber
pub fn getPtr() -> T*;
```

[Исходник](../../../stdlib/src/core.cyber#L32)

### `Get`

```cyber
pub fn Get(index: usize) -> T;
```

[Исходник](../../../stdlib/src/core.cyber#L36)

### `Set`

```cyber
pub fn Set(index: usize, value: T) -> void;
```

[Исходник](../../../stdlib/src/core.cyber#L40)

### `TryGet`

```cyber
pub fn TryGet(index: usize) -> Option<T>;
```

[Исходник](../../../stdlib/src/core.cyber#L44)

### `First`

```cyber
pub fn First() -> T;
```

[Исходник](../../../stdlib/src/core.cyber#L51)

### `Last`

```cyber
pub fn Last() -> T;
```

[Исходник](../../../stdlib/src/core.cyber#L58)

### `IndexOf`

```cyber
pub fn IndexOf(value: T) -> isize;
```

[Исходник](../../../stdlib/src/core.cyber#L65)

### `Contains`

```cyber
pub fn Contains(value: T) -> bool;
```

[Исходник](../../../stdlib/src/core.cyber#L79)

### `Fill`

```cyber
pub fn Fill(value: T) -> void;
```

[Исходник](../../../stdlib/src/core.cyber#L83)

### `Swap`

```cyber
pub fn Swap(left: usize, right: usize) -> void;
```

[Исходник](../../../stdlib/src/core.cyber#L94)

### `Reverse`

```cyber
pub fn Reverse() -> void;
```

[Исходник](../../../stdlib/src/core.cyber#L109)

### `CopyTo`

```cyber
pub fn CopyTo(destination: T[]) -> void;
```

[Исходник](../../../stdlib/src/core.cyber#L122)

### `CopyTo`

```cyber
pub fn CopyTo(destination: T[], destinationIndex: usize) -> void;
```

[Исходник](../../../stdlib/src/core.cyber#L126)

### `Clone`

```cyber
pub fn Clone() -> T[];
```

[Исходник](../../../stdlib/src/core.cyber#L140)

### `SliceCopy`

```cyber
pub fn SliceCopy(start: usize, length: usize) -> T[];
```

[Исходник](../../../stdlib/src/core.cyber#L146)

### `[]`

```cyber
pub oper [](index: usize) -> T&;
```

[Исходник](../../../stdlib/src/core.cyber#L162)
