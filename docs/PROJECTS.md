# Проекты Cyber, импорт модулей и C/C++ ABI

## Файлы и компилятор

- `.cyber` — исходный код.
- `.cyberproj` — JSON-проект с корнем, target, language profile и зависимостями.
- `.cylib` — упакованный модуль Cyber.

Нативная компиляция и синтаксическая проверка выполняются `cyberc` (`src/Cyber.Compiler`). CLI платформенной упаковки (`src/Cyber.Build`) является отдельным приложением. Доступные команды компилятора уточняются через `cyberc --help` после сборки.

Минимальный Lumine-проект (проектный синтаксис может быть расширен настройками `target`):

```json
{
  "schemaVersion": 1,
  "name": "Hello",
  "root": "main.cyber",
  "outputType": "exe",
  "language": "script",
  "packages": {},
  "target": "lumine",
  "optimization": "debug"
}
```

Нативный Android проект с `outputType: library`, `target: { runtime: native, backend: llvm, libraryKind: static }` и параметрами `mobile` см. `examples/android/ui-demo/Game.cyberproj`.

Новые проекты используют `packages` и CPM. См. [пакетный менеджер](PACKAGE_MANAGER.md).

## Imports

```cyber
import "std/console" as io;
import "./utilities" as utils;

fn main() -> i32 {
    io.Console.WriteLine("Cyber");
    return 0;
}
```

Квалификатор `as` привязывается к импортированному файлу/CYLIB. Поддерживаются обращения к экспортированным функциям и типам через alias. При этом полная namespace-изоляция двух модулей с совпадающими глобальными именами пока отсутствует: избегайте таких конфликтов в одном графе исходников.

Общая библиотека не должна содержать игровую логику, платформенные UI API или WinAPI по умолчанию. Их подключают как отдельные CYLIB или C ABI bindings.

## C ABI, native exports и headers

Cyber с LLVM backend может объявлять `extern fn` для вызова нативного символа. Для экспортов в C/C++ используется `pub export fn`, а компилятор выпускает фасад `<Project>.hpp` (и заголовок `.h`). В Android launcher вызываются `OnStart`, `OnTick(f32)`, `OnStop`.

Сложные C++ классы/шаблоны и несовпадающие calling conventions не обладают единым межкомпиляторным ABI. Создавайте `extern "C"` обёртки с явно определёнными размерами типов, владением памятью и ошибками; не предполагается универсальный прямой вызов произвольного C++ API.

## Профили языка и std

`language = "freestanding"` может работать без пользовательской стандартной библиотеки. Наборы implicit modules у standard/script профилей контролируются проектом; собственные привязки массивов и строк задаются внутри любого из трёх профилей. Исходники стандартной библиотеки: `stdlib/src`. Собранные пакеты: `stdlib/compiled`. Сборка: `build-stdlib.ps1`.

## SDK приложения и безопасный скриптинг

В доверенном приложении native Cyber/C++ вызывает ОС через ABI. В недоверенных скриптах Lumine разрешённый host API передаётся через callbacks и capability allowlist; `import "engine/api" as engine` — пример приложения, **не** часть `std`.

Для подробностей о VM см. [LUMINE.md](LUMINE.md), а о мобильных targets — [PLATFORMS.md](PLATFORMS.md).

## CLI `cyber` (инструменты разработчика)

```bash
cyber new Hello --runtime lumine
cyber new NativeMath --runtime native --kind library
cyber check Hello/Hello.cyberproj
cyber run Hello/Hello.cyberproj
cyber test
```

`cyber new` создаёт исходный файл и `.cyberproj`, ничего не скачивая. Команды `check/run` передают проект в собранный `cyberc` и требуют доступного `cyberc.dll` (или `CYBERC_DLL`). `cyber test` запускает два регрессионных C# проекта только из исходного репозитория. Это не отдельный язык unit-test framework. Зависимости Git и локальных CYLIB восстанавливаются через `cyber restore`; подробности ниже. Команды мобильной упаковки `cyber build/package` сохранены отдельно.

Версия CYLIB при сборке `build-stdlib.ps1` берётся по умолчанию из `<CyberVersion>` файла `Directory.Build.props`, при необходимости явно переопределяется через `-Version`.

## Изоляция функций модулей (этап 0.13)

При импорте исходного файла с псевдонимом вызов `alias.Function(...)`
разрешается не только по имени и параметрам, но и по исходному файлу,
которому принадлежит функция. Два файла могут объявлять одинаковую сигнатуру
обычной (`pub`, но не `export`) функции без конфликта Low IR:

```cyber
import "./physics/math" as physics;
import "./graphics/math" as graphics;

fn main() -> i32 {
    return physics.Clamp(5) + graphics.Clamp(5);
}
```

Вызовы без псевдонима предпочитают перегрузки из текущего исходного файла.
При этом несколько реализаций из иных модулей могут по-прежнему потребовать
явного уточнения имени.

**Граница этапа:** изоляция типов/структур/алиасов, `const`, внешних
`RuntimeImport`/`NativeImport` с одинаковыми именами, независимая компиляция
CYLIB и экспортированный C ABI пока не переведены на уникальные идентификаторы
модулей. Имена `pub export fn` в нативном ABI должны оставаться уникальными.
Это не полноценная реализация namespaces для всех видов объявлений.

Новая схема сторонних backend-ов, строго три профиля и расширенная freestanding-линковка описаны в [BACKENDS_AND_PROFILES.md](BACKENDS_AND_PROFILES.md).

## Git-зависимости и воспроизводимая сборка (P0)

Проект поддерживает `dependencies` с `git`/`ref`/`file`, разрешение GitHub/GitLab/локальных Git-репозиториев и зафиксированный `module-lock` v1. Для публикации фиксированной версии вызовите `cyberc restore <project>`, затем `cyberc build <project> --locked --offline`. Подробная конфигурация и ограничения: [DEPENDENCIES_GIT.md](DEPENDENCIES_GIT.md).
