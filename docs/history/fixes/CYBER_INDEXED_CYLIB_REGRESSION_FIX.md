# Cyber: восстановление компиляции индексируемых присваиваний и тестов CYLIB v3

## Причины сбоев

В архиве `LumineRuntime.zip`, на котором основан патч, файл
`tests/Cyber.Compiler.Tests/Program.cs` уже содержит три новых теста
составных индексируемых присваиваний. При этом файл
`src/Cyber.Compiler/Compilation/CyberLowCompilation.cs` **по-прежнему**
содержит `Compound indexed assignment is not lowered yet`.
Значит, предыдущий патч был применён не полностью: тесты обновлены, код
компилятора — нет.

Тестовые модули `std/verified_probe` и `std/overload_probe` упаковывались с
версией по умолчанию `0.1.0`, хотя загрузчик `std/...` требует версию
не ниже `0.9.0`. Эти фикстуры теперь получают минимально допустимую версию
через `CyberStandardLibrary.MinimumCompatibleModuleVersion`.
Само ограничение загрузчика **не ослаблено**.

## Исправленные файлы

- `src/Cyber.Compiler/Compilation/CyberLowCompilation.cs`: реализовано
  `+=`, `-=`, `*=`, `/=`, `%=`, `&=`, `|=`, `^=`, `<<=`, `>>=` для индексируемого
  адресуемого хранилища. Receiver/индекс оцениваются один раз; чтение и запись
  используют единый адрес; проверки типов, `unsafe`, readonly и checked
  арифметики сохраняются.
- `src/Cyber.Compiler/Compilation/CyberStandardLibrary.cs`: открыто свойство
  минимальной версии стандартной библиотеки для тестов и исправлена строка
  диагностического пути `'.\\build-stdlib.ps1 -Clean'` (вместо C# escape `\b`).
- `tests/Cyber.Compiler.Tests/Program.cs`: три тестовых CYLIB создаются с
  совместимой версией.
- `Verify-Cyber-RegressionFix.ps1`: проверяет, что установлены **обе** части
  патча, перед запуском регрессионных тестов или сборкой stdlib.

## Установка и запуск (Windows, .NET 10 SDK)

Распаковать ZIP в корень `D:\Lumine\LumineRuntime`, **сохраняя пути** и
разрешая замену файлов. Не распаковывать в отдельный вложенный каталог.

```powershell
cd D:\Lumine\LumineRuntime
.\Verify-Cyber-RegressionFix.ps1 -Configuration Release -RunTests
.\Verify-Cyber-RegressionFix.ps1 -Configuration Release -BuildStdlib
```

Флаг `-BuildStdlib` сначала запускает тесты, а затем `build-stdlib.ps1 -Clean`;
не нужно запускать обе команды, если требуется сразу полная проверка.

## Статус

Проверена структура патча, удаление старой диагностической строки,
наличие генерации IR и совместимых версий тестовых фикстур. 
В среде подготовки отсутствует .NET 10 SDK, поэтому **реальный результат
компиляции, тестов и упаковки 29 модулей не подтверждён**.

Изменения пользовательских проектов, в том числе CyberVulkan, не требуются.
