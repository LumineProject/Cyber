# Android platform assets

`native/bridge.cpp` — универсальный Android NativeActivity launcher. Собирается посредством Android NDK и копируется в выпуск `Cyber.Build` под именем `mobile-support/android/bridge.cpp`. Это платформенная реализация, **не** модуль `std`. Пример пользовательского рендеринга см. `../../examples/android/ui-demo/native/android/bridge.cpp`. Подробнее в `../../docs/PLATFORMS.md`.
