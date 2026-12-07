# ISpanFormattable

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L26)

```cyber
interface ISpanFormattable
```

## Члены типа

### `TryFormat`

```cyber
fn TryFormat(destination: Span<char>, out charsWritten: i32, format: ReadOnlySpan<char>) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L27)
