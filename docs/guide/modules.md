# Модули и библиотеки

[Документация](../README.md) · [Руководство](README.md)

Импорты, CYLIB, Git-зависимости.

## Импорт

```cyber
import "std/math" as math;
import "./helpers" as helpers;
```

Alias сужает поиск функций до владельца исходного файла. Однако полная namespace-изоляция типов, констант, импортированных внешних функций и generic ABI ещё не завершена.

## Файлы проекта

- `.cyber` — исходный текст.
- `.cyberproj` — JSON-конфигурация компилятора/сборки.
- `.cylib` — библиотека Cyber с собственным бинарным форматом.
- `cyber.lock` — закреплённые зависимости.

## Восстановление зависимостей

```powershell
cyber restore App.cyberproj
cyberc check App.cyberproj --locked --offline
cyber build App.cyberproj --target linux-x64 --locked --offline
```

В проекте допускаются локальные CYLIB и Git-зависимости (фиксированный ref/tag/commit). Для воспроизводимых сборок храните `cyber.lock` под контролем версий.

## Ограничения CYLIB

Не следует считать переносимую CYLIB независимой от ABI каждой нативной платформы. Внешние backend-плагины, inline asm, TLS, секции и аппаратные атомики требуют платформенно-специфичного lowering.
