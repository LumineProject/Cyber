# Release engineering / выпуск Cyber SDK

## Версии и границы релиза

Единая точка задания версий — `Directory.Build.props`: `CyberVersion` относится к cyberc, Cyber.Build, CPM SDK и версии stdlib; `LumineVersion` относится к runtime/CLI/embedding. Версии форматов CYLIB, CYPKG, lock, LUMN и протокола backend не повышаются автоматически. Текущая версия Cyber — 0.1.0; Lumine — 0.1.0. Не переиспользуйте публично выпущенный номер для новых бинарников. Release tag должен точно совпадать с `v<CyberVersion>`.

Теги стабильного SDK содержат только три числовые компоненты; CYLIB v1 использует `System.Version`, поэтому prerelease-суффиксы для SDK пока не поддерживаются (SemVer prerelease сторонних CYPKG по-прежнему поддерживается). Если потребуется preview-канал, его формат версий нужно расширить отдельно.

## Переход с внутренних сборок

Первый публичный SDK использует новые заголовки форматов v1 с возможностями последней внутренней реализации. Не подменяйте номера версий в старых бинарниках вручную: пересоберите CYLIB, CYPKG с вложенными CYLIB, LUMN-приложения и нативные embedding-компоненты. Удалите прежний `cyber.lock` только в мигрируемом проекте и восстановите его. Для внутренних и публичных пакетов используйте отдельные каталоги `CYBER_PACKAGE_HOME`. Расширения редакторов, самостоятельно читающие CYLIB/IRBC, требуют обновления парсера.

## Локальный конвейер

Требуются .NET SDK 10 и Python 3.10+. На Windows: `build.cmd verify` / `build.cmd`. На Linux и macOS: `./build.sh verify` / `./build.sh`. Общий Python entrypoint: `python scripts/release.py verify` / `build`. PowerShell не требуется на Unix. Сборка stdlib отдельно: `python scripts/build-stdlib.py`.

```powershell
.\build-release.ps1 -VerifyOnly
.\build-release.ps1 -Tag v0.1.0
```

Без Git-репозитория локальный архив можно собрать командой `python scripts/release.py build` (без `--tag`). `python scripts/release.py build --output PATH` позволяет выбрать каталог результата. Не запускайте несколько сборок stdlib одновременно в одном checkout: промежуточные CYLIB изолированы, но каталоги конечной сборки общие.

Порядок:

1. Проверка структуры и версий, сборка compiler, project CLI и Lumine CLI.
2. Сборка stdlib во временном каталоге, семантическая проверка каждого CYLIB, аудит бинарного формата и коллизий типов.
3. Проверка всех модулей и их версии. CPM integration, compiler regressions (включая 13 изолированных групп), Cyber.Build regressions, тест handshake внешнего backend (native emission при наличии Clang).
4. `dotnet publish` в отдельную staging-структуру для текущей OS/architecture; включение проверенных CYLIB, ресурсов платформ и launcher-скриптов.
5. Упаковка ZIP, проверка CRC, распаковка во временный каталог вне репозитория, запуск `cyber new`, `cpm restore --offline`, `cyber check --locked --offline`, `cyber run` и `lumine --version`. На Windows smoke-test использует тот же PowerShell launcher, что и CMD shims.
6. Запись результата в `artifacts/release/`, SHA-256. Успешная сборка не является криптографическим аудитом или тестированием всех нативных/mobile backend.

## GitHub: автоматический выпуск по тегу

Автоматическая сборка macOS временно отключена (Intel и Apple Silicon). Cyber CI проверяет Windows x64, Linux x64 и Linux ARM64 на `cgexp` и в pull requests в эту ветку. Локальная сборка macOS из исходников сохранена, но не проверяется текущим CI. GitHub не публикует macOS ZIP.

1. Проверьте лицензию и права на исходный код, зависимости и ресурсы. Убедитесь, что `.github/workflows` присутствует в default branch `cgexp` и Actions разрешены.
2. Обновите `CyberVersion` и `CHANGELOG.md`; при необходимости независимо обновите `LumineVersion`. Закоммитьте изменения в `cgexp` и дождитесь зелёного Cyber CI.
3. Создайте новый тег на проверенном коммите. Тег должен совпадать с `CyberVersion` и указывать на коммит из истории `origin/cgexp`.

```sh
git switch cgexp
git pull --ff-only origin cgexp
git tag -a v0.1.0 -m "Cyber SDK 0.1.0"
git push origin v0.1.0
```

4. Push тега `v*` автоматически запускает `Cyber SDK Release`. Для каждой из трёх платформ workflow выполняет полный release gate, сборку SDK и smoke-test распакованного архива. `Cyber CI` сам по себе не публикует бинарники.
5. После успеха всех трёх сборок job публикации проверяет CRC, SHA-256, состав SDK, версию и commit. Если релиз ещё не существует, создаётся черновик с примечанием о временном отключении macOS. Затем загружаются три архива и файл контрольных сумм:

- `Cyber-SDK-0.1.0-win-x64.zip`
- `Cyber-SDK-0.1.0-linux-x64.zip`
- `Cyber-SDK-0.1.0-linux-arm64.zip`
- `SHA256SUMS.txt`

6. Черновик публикуется только после загрузки всех файлов. Пользователю не нужно вручную создавать GitHub Release. Сборка не создаёт веток, не записывает бинарники в Git и не меняет теги. У workflow нет зависимости от стороннего PAT; используется временный `GITHUB_TOKEN` и `contents: write` только в job публикации.

Если сборка не удалась, публичный релиз не создаётся. Если загрузка прервана, черновик остаётся доступен владельцу. Существующие assets не заменяются; повторный запуск сравнивает уже загруженные файлы побайтово по SHA-256 и добавляет только отсутствующие. При несовпадении нужен новый номер выпуска или ручное исправление **неопубликованного** черновика владельцем. Не перемещайте уже опубликованный релизный тег.

## Ручной запуск и восстановление

```sh
gh workflow run release.yml --ref v0.1.0 -f mode=auto
```

Режим `auto` создаёт черновик, если релиз отсутствует, загружает файлы и публикует черновик. Существующий mutable release проверяется и дополняется без замены файлов. `build-only` создаёт только Actions artifacts; `attach` дополняет существующий опубликованный mutable release; `publish-draft` требует существующий черновик. При immutable releases используйте `auto` либо `publish-draft` до публикации. При запрете `contents: write` настройте права организации или скачайте проверенные Actions artifacts и прикрепите вручную. Не выключайте immutable releases только ради автоматизации.

Важно: ручной запуск на старом теге использует старые исходники и старый workflow. Для нового конвейера нужен тег на коммите с этим обновлением. Если `v0.1.0` уже опубликован или распространялся, выпустите следующую версию. Если тег создан ошибочно и никогда не публиковался и не использовался потребителями, владелец может явно удалить его и создать заново после проверки `cgexp`.

Справка: [push event](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#push), [immutable releases](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository), [gh release create](https://cli.github.com/manual/gh_release_create).

## Состав бинарного SDK

```text
Cyber-SDK-<version>-<rid>.zip
  cyber.cmd / cyberc.cmd / cpm.cmd / lumine.cmd
  cyber / cyberc / cpm / lumine / invoke-cyber.sh
  Invoke-Cyber.ps1 / Set-CyberVersion.ps1
  current.txt
  INSTALL.md / CHANGELOG.md
  versions/<version>/
    sdk.json
    compiler/  (cyberc, DLLs, stdlib/)
    build/     (cyber, DLLs, mobile-support/)
    runtime/   (lumine, DLLs)
    include/   (C/C++ API headers)
    sdk/cmake/ (embedding integration helpers)
```

SDK framework-dependent: требуется установленный .NET Runtime 10.0 соответствующей архитектуры. Пакеты CI: Windows x64 и Linux x64/arm64. macOS x64/arm64 и другие поддерживаемые RID локально возможны при наличии соответствующего хоста и SDK, но CI их сейчас не сертифицирует. Нативные apphost исполняемые файлы присутствуют в архивах; launchers сохраняют возможность запуска DLL через dotnet. LLVM, Android/iOS SDK и NativeAOT bridge не включены. Отдельная сборка C ABI — `scripts/publish-native.ps1` или `.sh`, с необходимым нативным toolchain; не объявляется частью managed SDK gate.

## Before first public release

- Выбрать и добавить `LICENSE`, проверить права и notices сторонних компонентов.
- Защитить default branch и release tags, включить required CI checks; при необходимости ограничить release job через GitHub Environments.
- Проверить свежий checkout на Windows/Linux, скачать и распаковать SDK, проверить PATH и VS Code extension с новым релизом.
- SHA-256 проверяет целостность, не заменяет цифровую подпись. Package signing и независимый публичный registry не входят в этот выпуск.
