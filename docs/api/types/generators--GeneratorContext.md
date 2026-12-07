# GeneratorContext

[Документация](../../README.md) · [Модули](../README.md) · [std/generators](../modules/generators.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/generators.cyber#L156)

```cyber
struct GeneratorContext
```

Strongly named source helpers over the raw host ABI. Generators can depend on this source API rather than spelling compiler intrinsic names directly.

## Члены типа

### `Source`

```cyber
pub static fn Source(index: i32) -> GeneratorSourceFile;
```

[Исходник](../../../stdlib/src/generators.cyber#L157)

### `AdditionalFile`

```cyber
pub static fn AdditionalFile(index: i32) -> GeneratorAdditionalFile;
```

[Исходник](../../../stdlib/src/generators.cyber#L161)

### `ProjectReference`

```cyber
pub static fn ProjectReference(index: i32) -> GeneratorProjectReference;
```

[Исходник](../../../stdlib/src/generators.cyber#L165)

### `Feature`

```cyber
pub static fn Feature(index: i32) -> GeneratorFeature;
```

[Исходник](../../../stdlib/src/generators.cyber#L172)

### `AddSource`

```cyber
pub static fn AddSource(hintName: string, source: string) -> void;
```

[Исходник](../../../stdlib/src/generators.cyber#L179)

### `Info`

```cyber
pub static fn Info(message: string) -> void;
```

[Исходник](../../../stdlib/src/generators.cyber#L183)

### `Warning`

```cyber
pub static fn Warning(message: string) -> void;
```

[Исходник](../../../stdlib/src/generators.cyber#L186)

### `Error`

```cyber
pub static fn Error(message: string) -> void;
```

[Исходник](../../../stdlib/src/generators.cyber#L189)
