# Uri

[Документация](../../README.md) · [Модули](../README.md) · [std/uri](../modules/uri.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/uri.cyber#L7)

```cyber
class Uri
```

Parsing is deliberately syntax-focused: DNS resolution and network policy stay in std/network.

## Члены типа

### `new`

```cyber
new(original:string8,scheme:string8,authority:string8,path:string8,query:string8,fragment:string8,absolute:bool);
```

[Исходник](../../../stdlib/src/uri.cyber#L16)

### `OriginalString`

```cyber
pub prop OriginalString:string8;
```

[Исходник](../../../stdlib/src/uri.cyber#L26)

### `Scheme`

```cyber
pub prop Scheme:string8;
```

[Исходник](../../../stdlib/src/uri.cyber#L27)

### `Authority`

```cyber
pub prop Authority:string8;
```

[Исходник](../../../stdlib/src/uri.cyber#L28)

### `Path`

```cyber
pub prop Path:string8;
```

[Исходник](../../../stdlib/src/uri.cyber#L29)

### `Query`

```cyber
pub prop Query:string8;
```

[Исходник](../../../stdlib/src/uri.cyber#L30)

### `Fragment`

```cyber
pub prop Fragment:string8;
```

[Исходник](../../../stdlib/src/uri.cyber#L31)

### `IsAbsolute`

```cyber
pub prop IsAbsolute:bool;
```

[Исходник](../../../stdlib/src/uri.cyber#L32)

### `TryParse`

```cyber
pub static fn TryParse(text:string8,out result:Uri)->bool;
```

[Исходник](../../../stdlib/src/uri.cyber#L70)

### `Parse`

```cyber
pub static fn Parse(text:string8)->Uri;
```

[Исходник](../../../stdlib/src/uri.cyber#L121)
