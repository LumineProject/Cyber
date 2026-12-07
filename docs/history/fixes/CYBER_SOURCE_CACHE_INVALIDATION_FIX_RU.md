# Cyber.Compiler — инвалидация кеша исходников (исправление регрессионного теста Align)

## Причина

В `CyberSourceDocumentCache.Read` повторное использование готового `SyntaxTree` зависело только от размера файла и `LastWriteTimeUtc`. В `tests/Cyber.Compiler.Tests/Program.cs` два соседних негативных примера имеют строго одинаковую длину — 41 байт:

```cyber
[ThreadLocal] fn f() -> i32 { return 1; }
[Align(8)] [Align(16)] var g: i32 = 0i32;
```

Если две записи в `main.cyber` происходят в пределах одного разрешения времени файловой системы, кеш может вернуть старый AST для второго примера. Поэтому вместо ожидаемой диагностики `Duplicate native [Align]` печатается ошибка `[ThreadLocal]` от предыдущего примера.

## Исправление

- `src/Cyber.Compiler/Compilation/CyberSourceDocumentCache.cs`: при каждом чтении актуальный текст сравнивается с кешированным (`StringComparison.Ordinal`); повторно используется только синтаксическое дерево для **идентичного текста**. Сравнение метаданных размера/времени больше не служит единственным критерием актуальности.
- `tests/Cyber.Compiler.Tests/Program.cs`: добавлена детерминированная регрессия, подменяющая текст на другой текст точно той же длины с прежним `LastWriteTimeUtc`, и проверяющая новую диагностику.

Это исправление относится к компилятору и режиму анализа IDE, а не к синтаксису языка или политике атрибутов.

## Установка

Распакуйте ZIP **в корень** `D:\Lumine\LumineRuntime`, сохраняя структуру путей и заменяя два исходника. Файл `Verify-Cyber-RegressionFix.ps1` из предыдущего патча сохраняется.

```powershell
cd D:\Lumine\LumineRuntime
.\Verify-Cyber-RegressionFix.ps1 -Configuration Release -BuildStdlib
```

Для быстрой проверки без переупаковки всей стандартной библиотеки:

```powershell
dotnet build tests/Cyber.Compiler.Tests/Cyber.Compiler.Tests.csproj -c Release -t:Rebuild --no-incremental -p:UseSharedCompilation=false
dotnet tests/Cyber.Compiler.Tests/bin/Release/net10.0/Cyber.Compiler.Tests.dll
```

## Проверка / ограничения

Изменения проверены статически, архивация проверена. .NET SDK отсутствует в среде подготовки патча: фактическое прохождение тестов и сборка CYLIB v3 на Windows требуют проверки приведёнными командами.

Кеш синтаксических деревьев по-прежнему ускоряет повторный разбор **неизменённого** файла, но актуальный текст теперь считывается с диска при каждом обращении — это сознательный компромисс ради корректной инвалидации.
