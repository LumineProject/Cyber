# Index

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L54)

```cyber
readonly struct Index
```

A lightweight index/range pair usable by stdlib containers without compiler support.

## Члены типа

### `new`

```cyber
new(value: usize);
```

[Исходник](../../../stdlib/src/system.cyber#L58)

### `new`

```cyber
new(value: usize, fromEnd: bool);
```

[Исходник](../../../stdlib/src/system.cyber#L63)

### `Value`

```cyber
pub prop Value: usize;
```

[Исходник](../../../stdlib/src/system.cyber#L68)

### `IsFromEnd`

```cyber
pub prop IsFromEnd: bool;
```

[Исходник](../../../stdlib/src/system.cyber#L69)

### `GetOffset`

```cyber
pub fn GetOffset(length: usize) -> usize;
```

[Исходник](../../../stdlib/src/system.cyber#L71)
