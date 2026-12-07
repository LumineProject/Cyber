# Stopwatch

[Документация](../../README.md) · [Модули](../README.md) · [std/time](../modules/time.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/time.cyber#L210)

```cyber
struct Stopwatch
```

## Члены типа

### `new`

```cyber
new();
```

[Исходник](../../../stdlib/src/time.cyber#L215)

### `StartNew`

```cyber
pub static fn StartNew()->Stopwatch;
```

[Исходник](../../../stdlib/src/time.cyber#L220)

### `Start`

```cyber
pub fn Start()->void;
```

[Исходник](../../../stdlib/src/time.cyber#L225)

### `Stop`

```cyber
pub fn Stop()->void;
```

[Исходник](../../../stdlib/src/time.cyber#L229)

### `Restart`

```cyber
pub fn Restart()->void;
```

[Исходник](../../../stdlib/src/time.cyber#L241)

### `Reset`

```cyber
pub fn Reset()->void;
```

[Исходник](../../../stdlib/src/time.cyber#L246)

### `IsRunning`

```cyber
pub prop IsRunning:bool;
```

[Исходник](../../../stdlib/src/time.cyber#L251)

### `ElapsedNanoseconds`

```cyber
pub prop ElapsedNanoseconds:u64;
```

[Исходник](../../../stdlib/src/time.cyber#L252)

### `ElapsedMilliseconds`

```cyber
pub prop ElapsedMilliseconds:u64;
```

[Исходник](../../../stdlib/src/time.cyber#L264)
