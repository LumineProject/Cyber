# Профили и backends

[Документация](../README.md) · [Руководство](README.md)

standard, freestanding, script и плагины.

## Поддерживаемые профили

| Профиль | Backend по умолчанию | Особенности |
|---|---|---|
| `standard` | `llvm` | Обычная нативная программа |
| `freestanding` | `llvm` или внешний | Без обязательного hosted runtime |
| `script` | `lumine` | Байткод Lumine VM |

`language.arrays`, `language.strings`, `language.implicitModules` настраиваются **внутри** каждого профиля. `sandbox.profile` задаёт отдельную политику capabilities.

## Стандартный native target

```json
{
  "schemaVersion": 1,
  "name": "NativeApp",
  "root": "main.cyber",
  "language": "standard",
  "target": {"runtime": "native", "backend": "llvm"}
}
```

## Freestanding с linker script

```json
{
  "language": "freestanding",
  "target": {"runtime": "native", "backend": "llvm", "freestanding": true},
  "link": {
    "driver": "direct", "tool": "ld.lld",
    "script": "linker/memory.ld", "entrySymbol": "Reset_Handler",
    "formats": ["elf", "bin", "hex"]
  }
}
```

Загрузчик, startup и платформенные драйверы должны быть предоставлены отдельно; это не образ ОС.

## Сторонние backend-плагины

Backend protocol v1 работает **как внешний процесс**. Сначала выполняется `--cyber-backend-info` для согласования capabilities, затем `--cyber-backend-compile <request.json>`. Плагин должен принимать сериализованный Low IR и подтверждать поддержку opcode/target. Плагины — исполняемые программы с полномочиями пользователя; их нельзя запускать из недоверенного источника.
