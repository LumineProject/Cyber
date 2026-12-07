# Cyber / Lumine Runtime

[Полная документация на GitHub](docs/README.md)

[English README](README.md) · [Документация](docs/README.md) · [Процесс релиза](docs/RELEASING.md)

Cyber — язык для нативных приложений, системного кода и встраиваемых скриптов. В репозитории находятся компилятор `cyberc`, сборщик `cyber`, менеджер пакетов CPM, виртуальная машина Lumine, исходники stdlib и тесты. Поддерживаются профили `freestanding`, `standard` и `script`.

## Готовые SDK

[GitHub Releases](https://github.com/LumineProject/Cyber/releases): Windows x64, Linux x64 и Linux ARM64. Публикация происходит автоматически после успешной сборки тега. Автоматическая сборка macOS временно отключена; для Intel и Apple Silicon сохраняется локальная сборка из исходников, но готовые macOS-архивы пока не публикуются.

## Сборка

Windows: `build.cmd verify` или `build.cmd`. Linux/macOS: `./build.sh verify` или `./build.sh`.

Требуются .NET SDK 10, Python 3.10+ (PowerShell необязателен для сборки). Для нативных целей дополнительно установите LLVM/Clang, а для Android/iOS — соответствующие SDK.

```powershell
.\build-release.ps1 -VerifyOnly
.\build-release.ps1
```

Кроссплатформенные эквиваленты: `python scripts/release.py verify` и `python scripts/release.py build`. SDK-архив и его SHA-256 создаются в `artifacts/release/` только после прохождения проверок.

Установка из исходников на Windows: `install.cmd --user`. Для бинарного релиза достаточно .NET Runtime 10 и распаковки архива по [инструкции](docs/INSTALL.md).

## Пакеты и разработка

Новые проекты используют `packages`, CYPKG v1, CYLIB v1 и `cyber.lock` v1. Официальный registry пока не развёрнут; источники настраиваются отдельно.

```powershell
cyber new Hello
cd Hello
cyber run
cpm help
```

- [CPM и форматы пакетов](docs/PACKAGE_MANAGER.md)
- [Архитектура](docs/ARCHITECTURE.md), [структура](docs/PROJECT_LAYOUT.md), [статус](docs/STATUS.md)
- [Язык](docs/LANGUAGE.md), [профили](docs/BACKENDS_AND_PROFILES.md), [stdlib](docs/STANDARD_LIBRARY.md)
- [GitHub Releases](docs/RELEASING.md), [история изменений](CHANGELOG.md)

Лицензия должна быть выбрана владельцем перед открытой публикацией; в исходном архиве файла лицензии не было.
