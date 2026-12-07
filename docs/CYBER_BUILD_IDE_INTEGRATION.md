# Cyber.Build + Cyber.Compiler: CLI и IDE-протокол Cyber 1

## Команды

| Команда | Исполнение |
|---|---|
| `cyber build [project.cyberproj] [-c Debug\|Release]` | Через cyberc и параметры `.cyberproj`, без implicit Android target |
| `cyber check [project.cyberproj]` | Анализ и проверка Low IR |
| `cyber run [project.cyberproj]` | Сборка и запуск |
| `cyber restore [project.cyberproj]` | Dependency restore |
| `cyber build project.cyberproj --target android-arm64` | Специальная платформенная упаковка |
| `cyber ide-analyze project.cyberproj --overlay overlay.json` | Исходный JSON компилятора, без обёртки |
| `cyber ide-project project.cyberproj` | Информация об активном профиле/целевом backend |
| `cyber ide-capabilities` | Версия контракта и доступные IDE-команды |

Можно указать `--compiler /path/to/cyberc.dll` для единой CLI (Build). При отсутствии проекта CLI ищет ровно один `.cyberproj` от текущего каталога вверх. При нескольких проектах в одной папке необходимо указать путь явно. Логическое имя проекта без `.cyberproj` разрешает компилятор.

## Протокол

`ide-capabilities`: JSON с `protocolVersion: 1`, `compilerVersion`, `commands`, `supportsOverlay`, `supportsProjectProfiles`. `ide-project`: JSON с `schemaVersion: 1`, `project`, `name`, `root`, `output`, `outputType`, `language`, `runtime`, `backend`, `targetTriple`, `optimization`, `dependencyCount`, `projectReferences`.

`Cyber.Build` наследует stdout/stderr дочернего компилятора, сохраняя JSON и коды завершения. IDE-операции не запускают LLVM codegen. В VS Code режим `auto` выбирает прямой `cyberc` для горячего пути IntelliSense и `Cyber.Build` для пользовательских действий сборки.

## Проверка Windows

```powershell
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Build.Tests -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
dotnet run --project src/Cyber.Build -c Release -- ide-capabilities
dotnet run --project src/Cyber.Build -c Release -- build examples/native-placement/Placement.cyberproj -c Debug
```

**Ограничение:** реализация опирается на доступный снимок Fix11. Полная .NET 10 сборка этого обновления в среде подготовки не проводилась.
