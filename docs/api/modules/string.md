# std/string

[Документация](../../README.md) · [Модули](../README.md) · [Индекс типов](../types.md)

Строки · SDK 0.1.0 · [Исходный файл](../../../stdlib/src/string.cyber)

```cyber
import "std/string";
```

## Типы

- [`AsciiEncoding`](../types/string--AsciiEncoding.md) — struct
- [`Utf8Encoding`](../types/string--Utf8Encoding.md) — struct
- [`Utf16Encoding`](../types/string--Utf16Encoding.md) — struct
- [`Utf32Encoding`](../types/string--Utf32Encoding.md) — struct
- [`String`](../types/string--String.md) — class

## Псевдонимы типов

### `char8`

```cyber
type char8 = u8;
```

[Исходник](../../../stdlib/src/string.cyber#L344)

### `char16`

```cyber
type char16 = u16;
```

[Исходник](../../../stdlib/src/string.cyber#L345)

### `char32`

```cyber
type char32 = u32;
```

[Исходник](../../../stdlib/src/string.cyber#L346)

### `string8`

```cyber
type string8 = String<u8, Utf8Encoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L347)

### `string16`

```cyber
type string16 = String<u16, Utf16Encoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L348)

### `string32`

```cyber
type string32 = String<u32, Utf32Encoding>;
```

[Исходник](../../../stdlib/src/string.cyber#L349)
