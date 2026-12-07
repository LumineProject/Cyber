# Синтаксис и объявления

[Документация](../README.md) · [Руководство](README.md)

Переменные, импорты, модификаторы, атрибуты.

## Объявления

```cyber
const BufferSize: usize = 4096;
var counter: i32 = 0;
let limit: i32 = 20;

pub fn Calculate(value: i32) -> i32 {
    var total = value;
    total += 2;
    return total;
}
```

- `var` — изменяемое хранилище; `let` — неизменяемое после инициализации.
- `const` — значение времени компиляции, если его выражение допустимо в constant evaluator.
- `pub` — экспорт из исходного модуля; `pub export` — внешний native symbol. Это **разные** виды видимости.
- `priv`, `prot`, `intern` используются для видимости элементов (поддержка и интерпретация зависит от контекста).

## Модули и импорт

```cyber
import "std/console" as io;
import "./util" as util;
```

Alias помогает квалифицировать вызовы. Полная изоляция типов, констант и всех внешних объявлений между модулями ещё не завершена.

## Объявление типа

```cyber
struct Point {
    var x: f32;
    var y: f32;
}

class Counter {
    priv var value: i32;
    new() { this.value = 0; }
    pub fn Next() -> i32 {
        this.value += 1;
        return this.value;
    }
}
```

AST также содержит формы `class`, `struct`, `ref struct`, `interface`, `union`, `enum`, `impl`, `delegate`. Их lowering и ABI необходимо проверять в конкретном backend.

## Атрибуты

```cyber
[Layout(.C)] [Packed]
struct Header {
    var tag: u8;
    var value: u32;
}
```

Для native LLVM доступны `[Section("...")]`, `[Align(N)]`, `[ThreadLocal]`, а для C-агрегатов — `[Packed]` и `[Pack(N)]`. Неверное применение должно приводить к диагностике, а не к молчаливому игнорированию.

## Разделители и комментарии

Операторы обычно завершаются `;`; блоки заключаются в `{ ... }`. Однострочные комментарии начинаются с `//`. Для точного перечня токенов см. [лексическую таблицу](../reference/lexicon.md).
