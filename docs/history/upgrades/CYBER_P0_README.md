# Cyber — P0 language upgrade (source patch)

P0 изменения касаются только самого языка Cyber: глобальная составная память,
компоновка C ABI, изоляция модульных глобальных переменных, проверка записи
в readonly, Lumine v6 и регрессионные тесты. **Операционная система не изменялась.**

Подробный перечень возможностей и оставшегося технического долга:
`docs/P0_LANGUAGE_STATUS.md`.

Проверка локально (нужен .NET 10 SDK):

```sh
dotnet build LumineRuntime.slnx -c Release
dotnet run --project tests/Cyber.Compiler.Tests -c Release
```

**Статус:** исходный патч, *не подтверждённая сборка C#*. В среде подготовки
нет .NET 10 SDK; Clang 17 подтвердил только отдельный тестовый фрагмент LLVM IR.

При применении changes-only ZIP используйте архив на ту же базу
Cyber Language Upgrade Full, для которой этот патч подготовлен.
