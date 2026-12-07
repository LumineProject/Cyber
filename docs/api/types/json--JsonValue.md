# JsonValue

[Документация](../../README.md) · [Модули](../README.md) · [std/json](../modules/json.md)

class · SDK 0.1.0 · [Объявление](../../../stdlib/src/json.cyber#L11)

```cyber
class JsonValue
```

## Члены типа

### `new`

```cyber
new(kind:JsonKind,booleanValue:bool,textValue:string8);
```

[Исходник](../../../stdlib/src/json.cyber#L18)

### `Null`

```cyber
pub static fn Null()->JsonValue;
```

[Исходник](../../../stdlib/src/json.cyber#L69)

### `Boolean`

```cyber
pub static fn Boolean(value:bool)->JsonValue;
```

[Исходник](../../../stdlib/src/json.cyber#L72)

### `Number`

```cyber
pub static fn Number(raw:string8)->JsonValue;
```

[Исходник](../../../stdlib/src/json.cyber#L75)

### `String`

```cyber
pub static fn String(value:string8)->JsonValue;
```

[Исходник](../../../stdlib/src/json.cyber#L79)

### `Array`

```cyber
pub static fn Array()->JsonValue;
```

[Исходник](../../../stdlib/src/json.cyber#L82)

### `Object`

```cyber
pub static fn Object()->JsonValue;
```

[Исходник](../../../stdlib/src/json.cyber#L85)

### `Kind`

```cyber
pub prop Kind:JsonKind;
```

[Исходник](../../../stdlib/src/json.cyber#L89)

### `Count`

```cyber
pub prop Count:i32;
```

[Исходник](../../../stdlib/src/json.cyber#L90)

### `AsBoolean`

```cyber
pub fn AsBoolean()->bool;
```

[Исходник](../../../stdlib/src/json.cyber#L91)

### `AsString`

```cyber
pub fn AsString()->string8;
```

[Исходник](../../../stdlib/src/json.cyber#L94)

### `NumberText`

```cyber
pub fn NumberText()->string8;
```

[Исходник](../../../stdlib/src/json.cyber#L97)

### `Get`

```cyber
pub fn Get(index:i32)->JsonValue;
```

[Исходник](../../../stdlib/src/json.cyber#L100)

### `PropertyName`

```cyber
pub fn PropertyName(index:i32)->string8;
```

[Исходник](../../../stdlib/src/json.cyber#L103)

### `Add`

```cyber
pub fn Add(value:JsonValue)->void;
```

[Исходник](../../../stdlib/src/json.cyber#L107)

### `Add`

```cyber
pub fn Add(name:string8,value:JsonValue)->void;
```

[Исходник](../../../stdlib/src/json.cyber#L110)

### `TryGetProperty`

```cyber
pub fn TryGetProperty(name:string8,out value:JsonValue)->bool;
```

[Исходник](../../../stdlib/src/json.cyber#L115)
