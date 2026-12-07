# Архитектура Cyber

## Слои и ответственность

```text
Исходные файлы *.cyber / *.cyberproj
                 │
                 ▼
        src/Cyber.Compiler
       lexer / parser / types
          │          │
       Low IR   project/module loader
          │
       ┌──┴────────────┐
       ▼               ▼
   LLVM native      Lumine VM
       │               │
  .o / .a / .dll    байткод, VM, embedding
       │               │
       └──────┬────────┘
              ▼
    src/Cyber.Build (CLI)
              │
   ┌──────────┼──────────┐
   ▼          ▼          ▼
 Android     iOS     Windows/Linux
 NDK/Gradle  Xcode   LLVM linker
   │          │          │
 APK/AAB   app/IPA   EXE/Shared
```

`cyberc` реализует семантику языка, AST, Low IR, LLVM/Lumine code generation, ABI и CYLIB. Он **не** отвечает за AndroidManifest, Xcode project, цифровые подписи или UI-компоненты операционной системы.

`cyber` (`src/Cyber.Build`) загружает настройки `.cyberproj`, выбирает toolchain, вызывает `cyberc`, компилирует launcher и упаковывает артефакты. Внутри `Platforms/Android`, `Platforms/iOS`, `Platforms/Desktop` находятся зависимости от конкретных систем, но не новая грамматика языка.

`platforms/android/native/bridge.cpp` — универсальный NativeActivity launcher для Android. `platforms/ios/native/main.mm` и `platforms/ios/resources/LaunchScreen.storyboard` — минимальные артефакты UIKit. Они **копируются** в output `Cyber.Build` как `mobile-support/...`: `Exec.Support(...)` продолжает использовать старый runtime-путь, чтобы сборка не зависела от местоположения репозитория. Объектный код Cyber сам по себе не является APK/IPA.

## Пользовательский Android bridge

Приложение вправе иметь собственный `native/android/bridge.cpp`. В проекте он задаётся через `mobile.androidBridge`. Этот исходник должен определять все используемые Cyber `extern fn` хоста и соглашения C ABI, иначе `ld.lld` вернёт `undefined symbol`. UI demo использует собственный OpenGL ES bridge; `std` не содержит игровых/GUI компонентов.

## Стандартная библиотека

`stdlib/src` содержит только общие библиотеки: базовые типы, коллекции, строки, IO, математику и пр. Они собираются в `stdlib/compiled/*.cylib`, откуда MSBuild упаковывает их в `cyberc/stdlib`. Скрипт сборки стандартной библиотеки не зависит от наличия платформенных SDK.

Модули платформенного SDK, движка или приложения распространяются отдельно — например `import "engine/api" as engine;`. Никакого `std/game` нет.

## Lumine embedding

`src/Lumine.Runtime` исполняет байткод. `src/Lumine.Runtime.Native` предоставляет C ABI (`include/lumine_embed.h`). Хост регистрирует разрешённые callback-функции и лимиты VM. Это отдельный безопасностный контур по отношению к доверенному нативному коду Cyber/C++.

## Порядок зависимостей

1. `Cyber.Compiler` зависит от `Lumine.Runtime` для VM backend.
2. `Cyber.Build` **запускает** `cyberc` как отдельный процесс и не требует его сборки как project reference.
3. Платформенные launchers компилируются NDK/Clang или Apple Clang вместе с результатом `cyberc`.
4. Тесты ссылаются на соответствующие проекты, но не включаются в мобильный пакет.

Не переносите платформенные заголовки в `stdlib`, парсер или Low IR. Новую платформу добавляют под `src/Cyber.Build/Platforms/` и `platforms/`.

## Package and release layers

CPM (`Cyber.Compiler/Packages`) resolves package IDs, SemVer and source constraints, validates CYPKG archives and persists a lock v1. The compiler consumes module exports from the resolved lock; a package ID is not a module name. Standard library CYLIBs are built from source, independently of CPM sources.

The managed SDK release pipeline (`scripts/release.py`) orchestrates the independent compiler, CLI and runtime projects without introducing runtime dependencies between the packaging and semantic layers. `Directory.Build.props` defines product versions; native/mobile artifacts remain optional separate outputs. See [releasing](RELEASING.md).
