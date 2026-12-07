# Desktop platforms

Windows и Linux сейчас собираются через native/LLVM backend и системный Clang/линкер без отдельного embedded launcher. Платформенная логика сборки находится в `src/Cyber.Build/Platforms/Desktop/Desktop.cs`. Специфичные UI/window backends размещайте на уровне приложения, не в `stdlib`.
