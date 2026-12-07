# Cyber.Compiler — исправление CS0136

Исправлена ошибка сборки `CyberLowCompilation.cs(10952,9): error CS0136` из патча `Cyber-RegressionFix-v3-ForcedRebuild-Changed-Files.zip`.

В `CompileAssignment` переменная `rhs` внутри ветки индексируемого присваивания переименована в `indexedRhs` (включая обращения к ней). Одноимённая локальная переменная для обычных присваиваний оставлена неизменной. Исполняемая логика не изменена.

## Применение

1. Используйте этот патч **поверх RegressionFix v3** (он содержит полную версию `CyberLowCompilation.cs`, а не только diff).
2. Распакуйте архив в `D:\Lumine\LumineRuntime`, сохраняя структуру каталогов и заменив файл.
3. Запустите в PowerShell:

```powershell
cd D:\Lumine\LumineRuntime
.\Verify-Cyber-RegressionFix.ps1 -Configuration Release -BuildStdlib
```

Скрипт заставляет .NET пересобрать компилятор и тесты и затем пересобрать CYLIB. Сам проект CyberVulkan не меняется.

**Проверка:** точечная статическая проверка изменения выполнена. Сборку .NET и прохождение тестов необходимо подтвердить на Windows, т. к. .NET SDK здесь недоступен.
