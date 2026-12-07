# Сборка приложений: Windows, Linux, Android, iOS

## Требования

- Все платформы: .NET SDK 10 (`global.json`), Cyber Compiler, LLVM/Clang для native-сборки.
- Android ARM64: Android Studio SDK (platforms/build-tools), Android NDK с Clang, JDK 17–22 совместимая с Gradle Wrapper 8.9 (рекомендуется 17 или 21). Gradle Wrapper настраивается при первой сборке и скачивает дистрибутив с проверкой SHA-256.
- iOS ARM64 / simulator: Mac с установленным Xcode, xcrun, clang и соответствующим iOS SDK. Для установки на устройство/экспорта IPA нужна подпись.

`cyberc` принимает `--target-triple`, `--llvm-tool`, `--cxx-tool`, `--archiver-tool`, `--sysroot`, `--library-kind`, `--output`, `--intermediate`. Это низкоуровневый компилятор; упаковщик `cyber` задаёт эти опции автоматически.

## Команды

В Windows (CMD):

```bat
BUILD-MOBILE.cmd doctor examples\android\ui-demo\Game.cyberproj
BUILD-MOBILE.cmd android-arm64 examples\android\ui-demo\Game.cyberproj
BUILD-MOBILE.cmd android-arm64 examples\android\ui-demo\Game.cyberproj --verbose
```

Прямой запуск упаковщика:

```powershell
dotnet run --project src/Cyber.Build -c Release -- build examples/android/ui-demo/Game.cyberproj --target android-arm64 --format apk
dotnet run --project src/Cyber.Build -c Release -- build examples/android/ui-demo/Game.cyberproj --target android-arm64 --format aab --release
```

На macOS:

```bash
./build-mobile.sh ios-simulator-arm64 examples/android/ui-demo/Game.cyberproj
./build-mobile.sh ios-arm64 examples/android/ui-demo/Game.cyberproj
```

**Внимание:** в нынешнем Android UI Demo задан `androidBridge` на основе Android NDK. Для полноценного примера на iOS нужен отдельный UI/graphics bridge или переносимая реализация `CyberDemo*`; `--plan` пригоден для проверки конфигурации, но не гарантирует корректную линковку iOS. Для других приложений используйте собственный проект.

## Формирование APK

`cyberc` → `libGame.a` и `Game.hpp` → NDK NativeActivity glue + project/native launcher → `libcybergame.so` → Gradle `assembleDebug` → `Game-debug.apk`.

Артефакт примера при успешной сборке:

```text
examples/android/ui-demo/bin/mobile/android-arm64/Game-debug.apk
```

APK debug подписывается Android Gradle Plugin тестовым ключом. Release APK/AAB требует собственной подписи, прежде чем его можно публиковать.

## Проектные настройки Java и Android

```json
{
  "mobile": {
    "applicationId": "com.example.cybergame",
    "minSdk": 26,
    "targetSdk": 35,
    "assets": "assets",
    "java": { "version": 17, "home": null },
    "androidBridge": "native/android/bridge.cpp",
    "androidOrientation": "portrait",
    "iosMinimum": "16.0"
  }
}
```

Этот объект является **фрагментом** `.cyberproj`, не отдельным проектом. `java.home = null` включает автоматический поиск подходящей JDK. Для Windows можно указать `"home": "C:/Program Files/Java/jdk-17"` или установить `CYBER_JAVA_HOME`. Приоритет пути: CLI `--java-home` → `CYBER_JAVA_HOME` → проект → автообнаружение. Версия: CLI `--java-version` → `mobile.java.version` → автоматический выбор поддерживаемой JDK.

## Короткие и подробные логи

Без `--verbose` показываются этапы сборки; при ошибке выводится диагностический фрагмент. `--verbose` включает полный вызов Clang/Gradle. `doctor <project>` отображает найденные SDK/NDK/JDK и выбранный launcher. Если `bridge.cpp` вашего проекта не выбран, проверьте `mobile.androidBridge` и пересборку `Cyber.Build`.

## Архитектура платформенного кода

Реализации сборки: `src/Cyber.Build/Platforms/{Android,iOS,Desktop}`. Исходники, копируемые в output: `platforms/android` и `platforms/ios`. Базовый компилятор хранится отдельно в `src/Cyber.Compiler`.


## Upgrading from the old platform source layout

The active platform build sources are under `src/Cyber.Build/Platforms/`.
When extracting a newer ZIP over an older project, ZIP extraction does not remove
legacy files at the root of `src/Cyber.Build/`. They define the same C# types and
cause `CS0101`, `CS0111` and `CS8863` errors.

`Cyber.Build.csproj` excludes those five old root files as a compatibility guard.
To move them to a safe backup and confirm the platform builder compiles, run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\Fix-Duplicate-Platforms.ps1 -ProjectRoot 'D:\Lumine\LumineRuntime'
```

The script checks that the replacement implementations exist, moves any old files
to `backups/platform-sources-*`, and builds `Cyber.Build`. With `-NoBuild`, only
the cleanup is performed. It does not modify the Cyber compiler, Lumine VM, or stdlib.
