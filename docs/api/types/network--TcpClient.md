# TcpClient

[Документация](../../README.md) · [Модули](../README.md) · [std/network](../modules/network.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/network.cyber#L107)

```cyber
class TcpClient : IDisposable
```

## Члены типа

### `new`

```cyber
new();
```

[Исходник](../../../stdlib/src/network.cyber#L111)

### `Connected`

```cyber
pub prop Connected: bool;
```

[Исходник](../../../stdlib/src/network.cyber#L128)

### `Available`

```cyber
pub prop Available: i32;
```

[Исходник](../../../stdlib/src/network.cyber#L137)

### `Connect`

```cyber
pub fn Connect(host: string, port: i32) -> bool;
```

[Исходник](../../../stdlib/src/network.cyber#L146)

### `Send`

```cyber
pub fn Send(buffer: ReadOnlySpan<u8>) -> i32;
```

[Исходник](../../../stdlib/src/network.cyber#L151)

### `SendString`

```cyber
pub fn SendString(text: string) -> i32;
```

[Исходник](../../../stdlib/src/network.cyber#L156)

### `Receive`

```cyber
pub fn Receive(buffer: Span<u8>) -> i32;
```

[Исходник](../../../stdlib/src/network.cyber#L161)

### `Close`

```cyber
pub fn Close() -> void;
```

[Исходник](../../../stdlib/src/network.cyber#L166)

### `Dispose`

```cyber
pub fn Dispose() -> void;
```

[Исходник](../../../stdlib/src/network.cyber#L170)
