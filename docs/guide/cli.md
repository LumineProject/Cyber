# CLI и диагностика

[Документация](../README.md) · [Руководство](README.md)

cyberc, проверка синтаксиса, LLVM IR, тестирование.

## Компилятор `cyberc`

В исходном `src/Cyber.Compiler/Program.cs` объявлены команды:

| Команда | Назначение |
|---|---|
| `check` | Анализ проекта |
| `build` | Сборка проекта |
| `run` | Сборка и запуск проекта |
| `parse` | Вывод синтаксического дерева; `--tokens` выводит токены |
| `emit-llvm` | Генерация LLVM IR |
| `layout` | Сведения о layout типов; поддерживает `--json` |
| `restore` | Зависимости |
| `library-view`, `library-inspect`, `library-verify` | Инспекция пакетов |
| `ide-*` | Служебные API редактора |

```powershell
cyberc parse src/main.cyber --tokens
cyberc check App.cyberproj
cyberc emit-llvm App.cyberproj -o build/App.ll
```

Флаги могут различаться между версиями. Для реальных аргументов уточняйте `cyberc --help` и исходник `Program.cs`.

## Путь исходного файла → данные компилятора

1. Lexer создаёт `SyntaxToken` с `SyntaxKind` и диапазоном текста.
2. Parser создаёт `CompilationUnitSyntax` и вложенные AST nodes.
3. Семантика и CTFE производят diagnostics и Low IR.
4. LLVM backend выводит `.ll`, компилируемый Clang.
5. Lumine backend создаёт `.lumexe` или `.lumlib`.

## Тесты

```powershell
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
dotnet run --project tests/Cyber.Build.Tests -c Release
```

Глубокий диагностический комплекс сохраняет AST, Low IR, LLVM IR и журналы отдельных сценариев; его результаты могут иметь `PASS`, `FAIL`, `OBSERVE`. `OBSERVE` означает отсутствие автоматического вердикта, не успех.
