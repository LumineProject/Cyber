# Generator

[Документация](../../README.md) · [Модули](../README.md) · [std/generators](../modules/generators.md)

struct · SDK 0.1.0 · [Объявление](../../../stdlib/src/generators.cyber#L6)

```cyber
struct Generator
```

Generator is ordinary Cyber source. The methods below are host calls exposed only while cyberc executes a generator project inside Lumine. Generator code can inspect the complete source graph, project/workspace metadata, target settings, additional files and Low IR.

## Члены типа

### `SourceCount`

```cyber
pub static fn SourceCount() -> i32;
```

[Исходник](../../../stdlib/src/generators.cyber#L8)

### `SourcePath`

```cyber
pub static fn SourcePath(index: i32) -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L10)

### `SourceText`

```cyber
pub static fn SourceText(index: i32) -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L12)

### `AdditionalFileCount`

```cyber
pub static fn AdditionalFileCount() -> i32;
```

[Исходник](../../../stdlib/src/generators.cyber#L15)

### `AdditionalFilePath`

```cyber
pub static fn AdditionalFilePath(index: i32) -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L17)

### `AdditionalFileText`

```cyber
pub static fn AdditionalFileText(index: i32) -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L19)

### `IrFunctionCount`

```cyber
pub static fn IrFunctionCount() -> i32;
```

[Исходник](../../../stdlib/src/generators.cyber#L22)

### `IrFunctionName`

```cyber
pub static fn IrFunctionName(index: i32) -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L24)

### `IrFunctionText`

```cyber
pub static fn IrFunctionText(index: i32) -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L26)

### `ProjectName`

```cyber
pub static fn ProjectName() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L29)

### `ProjectFile`

```cyber
pub static fn ProjectFile() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L31)

### `ProjectDirectory`

```cyber
pub static fn ProjectDirectory() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L33)

### `WorkspaceName`

```cyber
pub static fn WorkspaceName() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L35)

### `WorkspaceFile`

```cyber
pub static fn WorkspaceFile() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L37)

### `OutputType`

```cyber
pub static fn OutputType() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L39)

### `OutputPath`

```cyber
pub static fn OutputPath() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L41)

### `EntryPoint`

```cyber
pub static fn EntryPoint() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L43)

### `Optimization`

```cyber
pub static fn Optimization() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L45)

### `Phase`

```cyber
pub static fn Phase() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L47)

### `ProjectReferenceCount`

```cyber
pub static fn ProjectReferenceCount() -> i32;
```

[Исходник](../../../stdlib/src/generators.cyber#L50)

### `ProjectReferenceName`

```cyber
pub static fn ProjectReferenceName(index: i32) -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L52)

### `ProjectReferenceFile`

```cyber
pub static fn ProjectReferenceFile(index: i32) -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L54)

### `TargetRuntime`

```cyber
pub static fn TargetRuntime() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L57)

### `TargetBackend`

```cyber
pub static fn TargetBackend() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L59)

### `TargetTriple`

```cyber
pub static fn TargetTriple() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L61)

### `TargetCpu`

```cyber
pub static fn TargetCpu() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L63)

### `TargetFeatures`

```cyber
pub static fn TargetFeatures() -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L65)

### `IsFreestanding`

```cyber
pub static fn IsFreestanding() -> bool;
```

[Исходник](../../../stdlib/src/generators.cyber#L67)

### `FeatureEnabled`

```cyber
pub static fn FeatureEnabled(name: string) -> bool;
```

[Исходник](../../../stdlib/src/generators.cyber#L69)

### `FeatureCount`

```cyber
pub static fn FeatureCount() -> i32;
```

[Исходник](../../../stdlib/src/generators.cyber#L71)

### `FeatureName`

```cyber
pub static fn FeatureName(index: i32) -> string;
```

[Исходник](../../../stdlib/src/generators.cyber#L73)

### `FeatureValue`

```cyber
pub static fn FeatureValue(index: i32) -> bool;
```

[Исходник](../../../stdlib/src/generators.cyber#L75)

### `AddSource`

```cyber
pub static fn AddSource(hintName: string, source: string) -> void;
```

hintName can be a nested generated path such as "Serialization/User.g.cyber". Absolute paths and '.'/'..' path segments are rejected by the host.

[Исходник](../../../stdlib/src/generators.cyber#L80)

### `ReportInfo`

```cyber
pub static fn ReportInfo(message: string) -> void;
```

[Исходник](../../../stdlib/src/generators.cyber#L83)

### `ReportWarning`

```cyber
pub static fn ReportWarning(message: string) -> void;
```

[Исходник](../../../stdlib/src/generators.cyber#L85)

### `ReportError`

```cyber
pub static fn ReportError(message: string) -> void;
```

[Исходник](../../../stdlib/src/generators.cyber#L87)

### `ReportInfoAt`

```cyber
pub static fn ReportInfoAt(sourceIndex: i32, start: i32, length: i32, message: string) -> void;
```

[Исходник](../../../stdlib/src/generators.cyber#L90)

### `ReportWarningAt`

```cyber
pub static fn ReportWarningAt(sourceIndex: i32, start: i32, length: i32, message: string) -> void;
```

[Исходник](../../../stdlib/src/generators.cyber#L92)

### `ReportErrorAt`

```cyber
pub static fn ReportErrorAt(sourceIndex: i32, start: i32, length: i32, message: string) -> void;
```

[Исходник](../../../stdlib/src/generators.cyber#L94)
