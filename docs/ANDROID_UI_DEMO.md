# Android UI Demo (Cyber)

Сохранён единственный пример приложения, используемый для проверки native Cyber на Android ARM64.

## Расположение

```text
examples/android/ui-demo/
  Game.cyberproj
  src/main.cyber                  # логика Cyber
  native/android/bridge.cpp      # NativeActivity, EGL, OpenGL ES, touch
  native/android/demo_font.h     # шрифт отрисовки
  assets/README.txt
```

## Сборка

```bat
BUILD-MOBILE.cmd doctor examples\android\ui-demo\Game.cyberproj
BUILD-MOBILE.cmd android-arm64 examples\android\ui-demo\Game.cyberproj
```

Установка на подключённый телефон:

```bat
"%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe" install -r "examples\android\ui-demo\bin\mobile\android-arm64\Game-debug.apk"
```

## Что проверяет

- Кнопки `ADD`, `RESET`, `DARK/LIGHT`, `PAUSE/RESUME`, увеличение и сброс счётчика.
- Рендеринг UI через OpenGL ES 2.0, перетаскивание круга через Android touch, частоту кадров.
- Вызовы экспортируемых Cyber `OnStart`, `OnTick`, `OnTouch`, `OnRender`, `OnStop`.
- Native callback-функции `CyberDemoSetI32`, `CyberDemoGetI32`, `CyberDemoSetF32`, `CyberDemoGetF32`, `CyberDemoRect`, `CyberDemoText`, `CyberDemoNumber`, `CyberDemoCircle`.

Это **демонстрационный интерфейс**, а не `std/ui` и не универсальный компонент движка. C++ слой отвечает за EGL/GLES и хранение состояния, Cyber — за обработку UI.

## Если линковщик сообщает undefined CyberDemo*

Проверяйте `BUILD-MOBILE.cmd doctor examples\android\ui-demo\Game.cyberproj`: в выводе должен быть launcher `native/android/bridge.cpp`, а не `built-in NativeActivity`. Ошибка обычно означает сборку стандартного bridge вместо проектного. `src/Cyber.Build/Cyber.Build.csproj` поставляет только базовый launcher; проектный файл выбирается из `mobile.androidBridge`.

Реальная совместимость GPU, шрифтов, DPI и жизненного цикла должна проверяться на устройстве. Сборка APK сама по себе этого не подтверждает.
