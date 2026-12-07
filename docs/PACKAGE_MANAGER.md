# Cyber Package Manager — CYPKG v1 / lock v1

Версия реализации: CPM v1 в Cyber SDK 0.1.0; версии компилятора, CLI и stdlib задаются в `Directory.Build.props`. Расширение VS Code следует обновить для публичных версий бинарных форматов. Это новая система дистрибуции над существующим CYLIB v1, а не новый бинарный формат CYLIB.

## Установка

Из корня LumineRuntime:

```powershell
.\build-release.ps1 -VerifyOnly
```

Требуются .NET SDK 10.0 и Python 3. Скрипт автоматически пересобирает и проверяет CYLIB v1 stdlib из исходников после сборки компилятора; готовые CYLIB из допубличных сборок использовать нельзя. Для Git-источников нужен Git. Для native CYLIB — существующий LLVM toolchain. Установка SDK обычным `scripts/sdk/Install-CyberSdk.ps1` также устанавливает `cpm.cmd`. Без установки можно вызвать `dotnet src/Cyber.Compiler/bin/Release/net10.0/cyberc.dll package help`. Доступны `cyberc package`, `cyberc cpm`, `cyber cpm`, `cyber package` и SDK launchers `cpm.cmd` / `cpm` (один и тот же resolver). `cyber package PROJECT --target ...` остаётся платформенным packager.

Расширение: `npm ci`, `npm run check-types`, `npm run package` в cyber-language. Команда `Cyber: Manage Packages (CPM)` доступна через Command Palette. Использует CLI и доверенный workspace.

## Проект

```json
{
  "schemaVersion": 1,
  "name": "Example",
  "root": "main.cyber",
  "language": "script",
  "target": "lumine",
  "packages": {
    "Acme.Math": { "version": "^1.2.0", "source": "local" },
    "Acme.Graphics": "~2.1.0"
  },
  "features": { "svg": true }
}
```

Строка — сокращение для диапазона из `official`. `packages` — opt-in к новой системе, не смешивается со старым `dependencies`; новые проекты `cyber new` и VS Code используют `packages: {}`. Для перехода вручную удалить прежние `dependencies`/допубличный lock, задать требования по ID и выполнить restore. Старая ветка компилятора оставлена для старых тестов/проектов stdlib, не участвует в CPM-графе. ID пакетов приводятся к нижнему регистру; модули импорта регистрозависимы. В CPM-проекте импорт осуществляется по имени экспортируемого модуля; автоматического поиска в `lib`, `CYBER_LIBRARY_PATH` или другого источника для пакетов нет. `std/` остаётся встроенной библиотекой. Явные исходные `.cyber` imports по-прежнему поддерживаются.

## Формат пакета

```text
Acme.Math.1.2.0.cypkg (ZIP)
  package.json
  checksums.json
  lib/common/math.cylib
  README.md                 (опционально)
  LICENSE                   (опционально)
  docs/...                  (опционально)
  assets/...                (опционально, хранятся в архиве)
```

`package.json`:

```json
{
  "formatVersion": 1,
  "id": "Acme.Math",
  "version": "1.2.0",
  "type": "library",
  "description": "Math library",
  "license": "MIT",
  "authors": ["Acme"],
  "compatibility": { "cyber": ">=0.1.0 <1.0.0", "cylib": [1], "runtimes": ["lumine"] },
  "exports": {
    "acme/math": { "library": "lib/common/math.cylib" }
  },
  "dependencies": {},
  "targetDependencies": {},
  "featureDependencies": {}
}
```

`formatVersion`, `id`, `version`, `type`, `exports`, `dependencies` обязательны. Типы: library, native, mixed, framework, meta, assets. Для первых четырёх обязателен хотя бы один экспорт; meta/ assets могут быть без экспортов. `checksums.json` генерирует pack: словарь относительных путей и SHA-256 всех файлов, включая package.json, кроме самих checksums. ZIP содержит только обычные файлы (без явных записей каталогов, ссылок, traversal, дублирующихся имён). Не допускаются абсолютные пути, Windows device names, опасные символы. Ограничения: 512 МиБ сжатого архива/отдельного файла, 1 ГиБ суммарного несжатого содержимого, 8192 файлов, 4 МиБ для JSON метаданных. Pack/verify проверяют экспортированные CYLIB и portable IR/native payload; install проверяет SHA-256 и фактические выбранные CYLIB.

`exports` может указывать общую библиотеку `library` и словарь `targets` с платформенными библиотеками. Если `library` отсутствует, должен существовать подходящий `targets` export. Подбор: точный `CyberTargetOptions.NativePackageTargetKey`, затем RID (windows-x64, linux-arm64, android-arm64, macos-arm64, wasm32-browser и др.), затем общий export. Native-only CYLIB дополнительно должен иметь NATV payload с точным target key компилятора. `targets` и `runtimes` верхнего уровня ограничивают совместимость; `compatibility` дополнительно ограничивает версии Cyber, CYLIB, runtime. `targetDependencies` и `featureDependencies` — дополнительные словари требований, первый по target/RID, второй по включённым project.features. Это глобальные features проекта, не индивидуальные features пакета.

CYLIB версии и ABI остаются отдельными от SemVer пакетов. В текущем CYLIB v1 поле версии числовое; пакет с prerelease может содержать CYLIB с числовой версией. При `pack-project` она получается из major.minor.patch. `pack-project` использует существующий packer для Lumine или native LLVM. future CYLIB, Generic IR, новая поддержка глобального storage и source-only пакетов в этом изменении не реализованы.

## Практическое создание пакета

```powershell
cpm init .\stage Acme.Math 1.2.0
cyberc pack-source-library acme/math .\math.cyber .\stage\lib\common\math.cylib 1.2.0
# Изменить type в stage/package.json на library и добавить exports как выше.
cpm pack .\stage .\Acme.Math.1.2.0.cypkg
cpm verify .\Acme.Math.1.2.0.cypkg
cpm local add .\Acme.Math.1.2.0.cypkg
cpm add .\Example.cyberproj 'Acme.Math@^1.2.0' --local
```

Либо собрать готовый library project (с уже восстановленными зависимостями):

```powershell
cpm pack-project .\Math.cyberproj Acme.Math 1.2.0 acme/math .\Acme.Math.1.2.0.cypkg
```

`pack-project` не упаковывает составные project references: в этом случае использовать явный staging, собрать CYLIB самостоятельно и описать все зависимости. Никаких install hooks или автоматического запуска исходных Git-проектов. Код пользователя в pack-project компилируется по явной команде пользователя; правила генераторов остаются как в компиляторе.

## Команды CPM

| Команда | Назначение |
|---|---|
| `cpm home` | Путь к глобальному хранилищу |
| `cpm init STAGING ID VERSION` | Пустой валидный meta manifest |
| `cpm pack STAGING OUTPUT.cypkg` | Создать контейнер и проверить CYLIB |
| `cpm pack-project PROJECT ID VERSION MODULE OUTPUT.cypkg` | Собрать проект и контейнер |
| `cpm verify FILE.cypkg` | Проверить целостность/структуру и CYLIB (не подлинность издателя) |
| `cpm add PROJECT ID[@RANGE] --local` | Локальный источник |
| `cpm add PROJECT local:ID[@RANGE]` | То же |
| `cpm add PROJECT FILE.cypkg` | Импорт в local и подключение точной версии |
| `cpm add PROJECT --path STAGING` | Явно упаковать staging с package.json и добавить в local |
| `cpm add PROJECT ID[@RANGE] --source NAME` | Выбранный источник |
| `cpm add PROJECT ID[@RANGE]` | Только official |
| `cpm remove PROJECT ID` | Удалить прямое требование |
| `cpm restore PROJECT --locked --offline` | Точный граф, без сети |
| `cpm restore PROJECT` | Восстановить lock; при изменении требований пересчитать граф |
| `cpm update PROJECT --dry-run` | Рассчитать новый граф без записи проекта/lock (кеш может заполниться) |
| `cpm update PROJECT` | Явно обновить весь граф |
| `cpm list PROJECT` / `cpm tree PROJECT` | JSON lock-граф (не проверка наличия объектов) |
| `cpm info ID SOURCE` | Версии и SHA-256 из одного источника |
| `cpm local add FILE` / `list` / `remove ID@VERSION` | Управление local |
| `cpm source add NAME HTTPS_URL` | HTTPS registry |
| `cpm source add-git NAME HTTPS_GIT_URL REF FILE.cypkg` | Готовый CYPKG в Git |
| `cpm source list` / `enable NAME` / `disable NAME` / `remove NAME` | Источники |
| `cpm registry publish-local ROOT FILE.cypkg` | Опубликовать на локальном файловом дереве static registry |
| `cpm cache size` / `verify` / `clean` | Размер, проверка объектов, очистка metadata |

У add/remove/restore/update доступен `--offline`. Операции restore/update могут использовать `--dry-run`, update не допускает `--locked`. Команды `cyberc restore PROJECT` и `cyber restore PROJECT` направляют новые проекты в CPM. `--locked --offline` при build/check использует только существующие пакеты из cache; обычный build/check новых проектов также не скачивает пакеты. Пустой проект без зависимостей может собираться без lock; `--locked` требует lock.

## Версии и resolver

SemVer 2.0: MAJOR.MINOR.PATCH, prerelease и build metadata. Диапазоны: `*`, точное `1.2.0`, `^1.2.0`, `~1.2.0`, `>=1.0.0 <2.0.0`, `1.*`, `1.2.*`; пробел — AND. Для ^0.2.3 верхняя граница 0.3.0, для ^0.0.3 — 0.0.4. Точный диапазон учитывает build metadata как часть identity, неравенства сравнивают precedence. Prerelease разрешается, если диапазон явно указывает prerelease с той же базовой версией. По умолчанию выбираются максимальные совместимые стабильные версии, при restore приоритет предыдущему lock. Backtracking рассматривает ограничения всех родителей; одна версия на ID в графе. Диагностируются несовместимые диапазоны, конфликты источников, циклы, коллизии модулей, отсутствующие DEPS, runtime/target несовместимость. Общее ограничение 256 узлов и 20000 шагов поиска.

Lock v1 (`kind: "cpm-lock"`) содержит target key, runtime, features, SHA-256 входных требований и ABI-конфигурации, узлы ID/version/source/origin/SHA-256/download/gitCommit/dependencies/modules. Пути экспортов относительны; local source не записывает абсолютный путь в lock. Один lock содержит один целевой граф. При смене target/ABI/feature нужно сделать restore; для параллельных target-графов следует использовать разные project directories, мультицелевой lock пока отсутствует. `--locked` сверяет граф и fingerprint, не переписывает файл. Lock и проект записываются только после успешного решения; при обработанной ошибке записи lock откатывается, при аварии между двумя атомарными заменами fingerprint выявляет stale lock. Не редактируйте project/lock параллельно с CPM. Комментарии в .cyberproj при add/remove будут утрачены из-за JSON-сериализации.

## Хранилище

По умолчанию `$HOME/.cyber/packages` (`%USERPROFILE%\.cyber\packages`), переопределение `CYBER_PACKAGE_HOME`.

```text
local/                           # ручное размещение *.cypkg, ID из manifest
sources.json                     # явная конфигурация registry и Git
cache/metadata/                   # индексы и Git provenance
cache/objects/<sha256>/
  package.cypkg                   # неизменяемый объект
  files/lib/...                   # проверенные выбранные CYLIB
temp/                             # временные загрузки/распаковка
.cpm-write.lock                   # межпроцессная защита изменений
```

Обычная очистка cache сохраняет local и package objects, удаляет только metadata; `cache verify` проверяет контейнеры и извлечённые файлы. Для ручной очистки objects остановить сборки и удалить соответствующие каталоги, после чего сделать restore. Компилятор перепроверяет хеши и выбранные CYLIB при каждой загрузке графа; дедупликация по SHA-256. Нет автоматического prune/GC, cache objects не ограничены квотой.

## Static Registry

`official` — имя источника по умолчанию, но не URL: официальный сервер ещё не опубликован. Настройте реальный адрес самостоятельно. Имена `Cyber.*` допускаются из `official` или явно local, сторонние источники не могут транзитивно перенаправить защищённые имена. Неявного fallback нет. Идентификатор источника, origin и hash фиксируются в lock.

```powershell
cpm registry publish-local D:\CyberRegistry .\Acme.Math.1.2.0.cypkg
cpm source add Company https://your-existing-https-host.example/registry/
cpm add .\Example.cyberproj Acme.Math --source Company
```

`publish-local` генерирует дерево `v1/packages/<canonical-id>/versions.json` и `v1/artifacts/<sha256>.cypkg`. Разместите дерево на HTTPS-сервере, не публикуйте `.cpm-write.lock`. Адрес выше только иллюстрация, не действующий сервер. Registry index:

```json
{"formatVersion":1,"id":"acme.math","versions":[{"version":"1.2.0","sha256":"<64 lowercase hex characters>","download":"v1/artifacts/<sha256>.cypkg"}]}
```

URL download должен быть того же HTTPS host/port, без credentials/query/fragment и redirect. Публикация той же версии с другими байтами отклоняется. Это static protocol, не полноценный Registry REST API с аккаунтами. При `--offline` используются только local, объекты и ранее сохранённые индексы. HTTPS-клиент не следует перенаправлениям и ограничивает размер загрузок. Хеш из индекса подтверждает целостность полученного файла, но не подпись издателя. Не использовать непроверенные источники для публичного production registry.

GitHub/GitLab: использовать прямой HTTPS Git URL с `source add-git`, например `cpm source add-git TeamGit https://github.com/OWNER/REPO.git v1.2.0 dist/Acme.Math.cypkg`, затем `cpm add PROJECT Acme.Math --source TeamGit`. Один Git-source указывает один артефакт на branch/tag/commit. Сохраняется фактический commit SHA, не выполняется checkout, build, install scripts или hooks из репозитория. GitHub Releases API и автоматическое создание пакета из произвольного Git-репозитория не реализованы. При update используется текущий ref; версия пакета должна меняться при изменении байтов.

## Тестирование и ограничения этой поставки

`build-release.ps1 -VerifyOnly` выполняет rebuild компилятора/Cyber.Build, чистую сборку и проверку стандартной библиотеки CYLIB v1, Python integration suite и полную пересборку/запуск compiler tests. Python suite отдельно проверяет наличие и заголовки всех модулей stdlib перед запуском. `scripts/test-cpm.py` создаёт изолированное хранилище, строит настоящий CYLIB, проверяет backtracking, SemVer, source isolation, cycles, features, несовместимость, locked/offline, rollback, неизменяемость, traversal/duplicate/checksum, static registry и подключение к compiler. Для сетевых интеграционных тестов нужен отдельный HTTPS registry/Git сервер.

Не реализованы: подписи издателей, trust store, audit/advisory feed, auth/login/public publish API, registry web UI, мультицелевой lock, индивидуальные package features, отдельные ABI/SDK матрицы, tools/templates installation, автоматическая установка отдельных native/asset payload вне CYLIB.
