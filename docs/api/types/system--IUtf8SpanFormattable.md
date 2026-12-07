# IUtf8SpanFormattable

[Документация](../../README.md) · [Модули](../README.md) · [std/system](../modules/system.md)

interface · SDK 0.1.0 · [Объявление](../../../stdlib/src/system.cyber#L30)

```cyber
interface IUtf8SpanFormattable
```

## Члены типа

### `TryFormat`

```cyber
fn TryFormat(destination: Span<u8>, out bytesWritten: i32, format: ReadOnlySpan<char>) -> bool;
```

[Исходник](../../../stdlib/src/system.cyber#L31)
