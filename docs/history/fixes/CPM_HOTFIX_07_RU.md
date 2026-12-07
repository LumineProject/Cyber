# CPM v1 — hotfix 07

Применить поверх CPM v1 и hotfix 01–06. Компилятор остаётся версии `0.13.0-cpm-v1-hotfix-05`.

## Причина

В hotfix 06 тест `static aliases: generic alias from CYLIB v3 and dependent package` создавал проект с `language=standard`, `target=lumine`. CyberProjectLoader отклоняет такое сочетание до компиляции. Пользовательский журнал подтверждает, что упаковка тестового поставщика и зависимой библиотеки, а также реальной цепочки std/environment уже проходит.

## Изменения

- Конечный потребитель использует `language=script`, `target=lumine`.
- Проверяются профиль, runtime и совпадение привязок массивов и строк с Standard.
- Сохранён режим `IsStandardLibraryBuild=true` после штатной загрузки проекта: он отключает неявные импорты и использует временный CYBER_STDLIB. Явный импорт зависимой библиотеки, её DEPS и IRBC, проверка out и выполнение VM сохраняются.
- При ненулевом результате VM выводится фактический код возврата.
- Новый скрипт проверки и SHA-256 исходников. Старые скрипты фиксируют предыдущие версии файлов и не предназначены для запуска после применения этого патча.

## Проверка

```powershell
.\Verify-Cyber-CPM-Hotfix07.ps1 -Configuration Release
.\Verify-Cyber-CPM-Hotfix07.ps1 -Configuration Release -Full
```

Сборка C# и выполнение тестов не проводились: в среде подготовки нет .NET SDK 10 и PowerShell. Выполнена статическая сверка с CyberProjectLoader, CyberLanguageBindings и CyberStandardLibrary, проверка хешей и целостности архива. Правила профилей, Low IR, CYLIB, CYPKG и lock-файл не изменены.
