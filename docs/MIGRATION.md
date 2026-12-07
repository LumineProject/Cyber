# Cyber 0.1.0: Module Scope Preview (частичный этап)

Основа: `LumineRuntime_Numeric_FixedPlatformBuild_20261025.zip`.
Этот патч не является релизом с полностью завершённой системой типов.

## Основное изменение

- `import "./a" as a` и `import "./b" as b`: одинаковые имена и сигнатуры обычных функций в разных исходных файлах не конфликтуют при регистрации.
- Разрешение `a.Function()` фильтрует overload set по *исходному файлу-владельцу*, а не просто по имени.
- Для внутренних совпадающих сигнатур генерируется уникальное физическое имя, в том числе для generic специализаций.
- `priv/prot/intern` overloads не открываются только из-за существования публичной перегрузки.
- Локальные функции при неквалифицированном вызове имеют приоритет перед функциями других файлов.
- Отдельный partial `CyberLowCompilation.Modules.cs` содержит разрешение псевдонимов.

## Не входит в этот этап

Полная изоляция одноимённых типов, alias type, constants и runtime globals; отдельные host/NativeImport overloads по модулю; стабильные идентификаторы типов и независимое CYLIB; native GC, Typed IR, lifetime/ownership и общая память для объектов. Публичные нативные `export` сохраняют ABI и не допускают конфликтующих имён.

## Установка

Для новой чистой папки предпочтителен полный архив. Для наложения патча распакуй этот архив в корень `D:\Lumine\LumineRuntime` и замени файлы. Удали устаревший корневой `PATCH_NUMERIC_LITERALS.md` (он не нужен и мешает `check-layout.py`).

## Проверка (нужен .NET SDK 10)

```powershell
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
dotnet run --project tests/Cyber.Build.Tests -c Release
python scripts/check-layout.py
```

**В этой среде .NET SDK 10 отсутствует.** Проверки компиляции и выполнения тестов добавлены, но не выполнены. Изменения не должны считаться production-ready до прохождения сборки на Windows/Linux и на целевых приложениях.
