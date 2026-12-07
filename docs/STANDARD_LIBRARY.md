# Стандартная библиотека Cyber

## Принцип

Стандартная библиотека предоставляет общие возможности языка и приложений, а не движок/игру/платформу. Алгоритмы и публичные типы по возможности реализуются на `.cyber` без скрытой магии компилятора. `std/game`, `std/ui`, Android launcher и игровой ECS в этот дистрибутив не входят.

Источники: `stdlib/src/<module>.cyber`.
Результат упаковки: `stdlib/compiled/<module>.cylib`.
Импорт: `import "std/<module>" as alias;`.

## Области

| Раздел | Модули |
|---|---|
| Базовые типы, generics, память | `core`, `system`, `memory`, `collections`, `algorithm`, `bits`, `numerics` |
| Строки, представление данных | `string`, `text`, `encoding`, `json`, `serialization`, `uri` |
| Вычисления | `math`, `random`, `hashing`, `crypto`, `cryptorandom`, `guid` |
| Ввод-вывод | `console`, `io`, `filesystem`, `path`, `environment`, `network` |
| Системные утилиты | `time`, `compression`, `generators` |

Наличие модуля **не** означает, что все его функции можно вызвать в любом sandbox/target; операции с файловой системой, сетью и энтропией ограничиваются средой выполнения и capability model. Профиль `freestanding` исключает `std` по умолчанию. В любом из трёх профилей можно настроить собственные привязки типов и набор неявных модулей; для низкоуровневого ABI доступны pointer/C-string bindings.

## Пересборка

```powershell
.\build-stdlib.ps1 -Configuration Release -Clean
```

Скрипт вызывает `cyberc pack-source-library` для всех `stdlib/src/*.cyber`, затем `library-verify` и проверку CYLIB. Собранные бинарные файлы не хранятся в исходном ZIP: их нужно получить один раз на машине с .NET SDK 10. При обычной сборке `.csproj` упаковывает уже созданные `stdlib/compiled/*.cylib` в каталог `stdlib/` рядом с `cyberc.dll`.

Новые универсальные модули добавляются в `stdlib/src`; Android/iOS API и движок подключаются отдельно через собственный пакет или bridge.
