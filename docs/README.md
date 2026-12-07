# Cyber / Lumine — документация

[Главная](../README.md) · [Русская версия](../README_RU.md) · [Changelog](../CHANGELOG.md)

**Cyber SDK 0.1.0 · Language v1 · Lumine 0.1.0**

Документация размещена непосредственно в репозитории. GitHub отображает Markdown, навигацию и ссылки на объявления без отдельного сайта, GitHub Pages, CSS, JavaScript или локального сервера.

## Начало работы

| Раздел | Содержание |
| --- | --- |
| [Установка SDK](INSTALL.md) | Готовые SDK Windows/Linux, локальная сборка macOS |
| [Первый проект](guide/quickstart.md) | Создание, сборка и запуск |
| [Руководство по языку](guide/README.md) | Синтаксис, типы, память, generics и профили |
| [Стандартная библиотека](api/README.md) | Модули, типы и сигнатуры методов |
| [Индекс типов](api/types.md) | Алфавитный поиск по API |
| [Проекты](PROJECTS.md) | `.cyberproj`, targets, сборка |
| [CPM](PACKAGE_MANAGER.md) | Пакеты, registry, зависимости и lock |
| [Lumine](LUMINE.md) | Исполнение и embedding |

## Разработка SDK

[Архитектура](ARCHITECTURE.md) · [Backend и профили](BACKENDS_AND_PROFILES.md) · [Compiler reference](reference/README.md) · [Структура](PROJECT_LAYOUT.md) · [Платформы](PLATFORMS.md) · [Сборка релиза](RELEASING.md) · [Статус](STATUS.md).

[История разработки](history/README.md) — архивные заметки, не действующие спецификации.

## Обновление документации

Руководство `guide/` редактируется вручную. Справочники `api/` и `reference/` генерируются из исходников и хранятся в Git.

```sh
python scripts/docs/generate.py
python scripts/docs/generate.py --check
python scripts/docs/test-docs.py
```

Ссылки на исходники содержат номера строк. После изменения stdlib или форматирования кода перегенерируйте справочник и включите его в commit. CI проверяет актуальность Markdown.
