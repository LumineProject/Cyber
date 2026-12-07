# Быстрый старт

[Документация](../README.md) · [Руководство](README.md)

Создание, компиляция и проверка Cyber-приложения.

## Требования

- .NET SDK 10 — для сборки `cyberc` и LumineVM.
- Clang/LLVM — для native target.
- В исходном репозитории: `LumineRuntime.slnx`, `src/`, `stdlib/`, `tests/`.

## Сборка инструментов

```sh
python scripts/release.py verify
python scripts/release.py build
```

Сборка стандартной библиотеки создаёт `.cylib` из `stdlib/src/*.cyber`. Нативные targets требуют установленного LLVM/Clang toolchain.

## Пример программы

```cyber
pub fn Add(a: i32, b: i32) -> i32 {
    return a + b;
}

fn main() -> i32 {
    let samples: i32[3] = [2, 4, 6];
    return Add(samples[0], samples[1]);
}
```

## Создание проекта через CLI

```powershell
cyber new Hello
cyber check Hello/Hello.cyberproj
cyber run Hello/Hello.cyberproj
```

Если команды `cyber` и `cyberc` не находятся в PATH, запускайте собранные `.dll` через `dotnet` или настройте путь к опубликованным инструментам. Доступные параметры зависят от конкретной сборки: `cyberc --help`.

## Пример `.cyberproj`

```json
{
  "schemaVersion": 1,
  "name": "Hello",
  "root": "main.cyber",
  "outputType": "executable",
  "language": "script",
  "target": "lumine",
  "packages": {},
  "optimization": "debug"
}
```

## Регрессионные тесты

```powershell
dotnet run --project tests/Cyber.Compiler.Tests -c Release
dotnet run --project tests/Cyber.Build.Tests -c Release
```

Синтаксическая проверка и успешная сборка не гарантируют корректности native ABI или поведения на каждой платформе.
