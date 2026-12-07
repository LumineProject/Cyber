# Range

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L85)

```cyber
readonly struct Range
```

## Члены типа

### `new`

```cyber
new(start: Index, end: Index);
```

[Исходник](../../../stdlib/src/system.cyber#L89)

### `Start`

```cyber
pub prop Start: Index;
```

[Исходник](../../../stdlib/src/system.cyber#L94)

### `End`

```cyber
pub prop End: Index;
```

[Исходник](../../../stdlib/src/system.cyber#L95)

### `GetOffsetAndLength`

```cyber
pub fn GetOffsetAndLength(totalLength: usize) -> Pair<usize, usize>;
```

[Исходник](../../../stdlib/src/system.cyber#L97)
