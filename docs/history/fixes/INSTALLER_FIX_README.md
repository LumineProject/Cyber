# Исправление установщика Cyber Module Scope Preview

Исправлена ошибка PowerShell `Cannot overwrite ... with itself` при распаковке патча прямо в папку LumineRuntime.

- Если исходный и целевой пути совпадают, файл **не копируется на самого себя**.
- Если файлы разные по пути, но одинаковые по SHA-256, повторное копирование пропускается.
- Если файл нужно заменить, прежняя версия сохраняется в `backups/cyber-module-scope-*`.
- Перед изменениями проверяются все исходные файлы патча и наличие `LumineRuntime.slnx`.
- После копирования проверяется SHA-256 нового файла.

## Установка

Распакуйте архив поверх `D:\Lumine\LumineRuntime` (или отдельно) и выполните:

```powershell
cd D:\Lumine\LumineRuntime
powershell -NoProfile -ExecutionPolicy Bypass -File .\APPLY-CYBER-MODULES.ps1 -Target 'D:\Lumine\LumineRuntime'
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
```

Если архив с патчем **уже распакован прямо в папку проекта**, файлы исходников уже заменены и повторная установка не требуется. Достаточно заменить неисправный `APPLY-CYBER-MODULES.ps1` или сразу выполнить сборку. Исправление не гарантирует успешную компиляцию C#: её необходимо проверить на машине с .NET 10.
