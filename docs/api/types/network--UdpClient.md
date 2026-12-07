# UdpClient

[Документация](../../README.md) · [Модули](../README.md) · [std/network](../modules/network.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/network.cyber#L180)

```cyber
class UdpClient : IDisposable
```

## Члены типа

### `new`

```cyber
new();
```

[Исходник](../../../stdlib/src/network.cyber#L184)

### `Available`

```cyber
pub prop Available: i32;
```

[Исходник](../../../stdlib/src/network.cyber#L201)

### `Connect`

```cyber
pub fn Connect(host: string, port: i32) -> bool;
```

[Исходник](../../../stdlib/src/network.cyber#L210)

### `Send`

```cyber
pub fn Send(buffer: ReadOnlySpan<u8>) -> i32;
```

[Исходник](../../../stdlib/src/network.cyber#L215)

### `SendTo`

```cyber
pub fn SendTo(buffer: ReadOnlySpan<u8>, host: string, port: i32) -> i32;
```

[Исходник](../../../stdlib/src/network.cyber#L220)

### `Receive`

```cyber
pub fn Receive(buffer: Span<u8>) -> i32;
```

[Исходник](../../../stdlib/src/network.cyber#L225)

### `Close`

```cyber
pub fn Close() -> void;
```

[Исходник](../../../stdlib/src/network.cyber#L230)

### `Dispose`

```cyber
pub fn Dispose() -> void;
```

[Исходник](../../../stdlib/src/network.cyber#L234)
