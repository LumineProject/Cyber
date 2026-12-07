# Environment

[Документация](../../README.md) · [Модули](../README.md) · [std/environment](../modules/environment.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/environment.cyber#L55)

```cyber
struct Environment
```

## Члены типа

### `TryGetVariable`

```cyber
pub static fn TryGetVariable(name:string8,out value:string8)->bool;
```

[Исходник](../../../stdlib/src/environment.cyber#L56)

### `GetVariable`

```cyber
pub static fn GetVariable(name:string8)->Option<string8>;
```

[Исходник](../../../stdlib/src/environment.cyber#L71)

### `SetVariable`

```cyber
pub static fn SetVariable(name:string8,value:string8)->void;
```

[Исходник](../../../stdlib/src/environment.cyber#L76)

### `CurrentDirectory`

```cyber
pub static fn CurrentDirectory()->string8;
```

[Исходник](../../../stdlib/src/environment.cyber#L80)

### `SetCurrentDirectory`

```cyber
pub static fn SetCurrentDirectory(path:string8)->void;
```

[Исходник](../../../stdlib/src/environment.cyber#L90)

### `ProcessorCount`

```cyber
pub static fn ProcessorCount()->i32;
```

[Исходник](../../../stdlib/src/environment.cyber#L93)
