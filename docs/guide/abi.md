# ABI и размещение

[Документация](../README.md) · [Руководство](README.md)

C-совместимые структуры, секции, TLS и вызовы C.

## C layout

```cyber
[Layout(.C)] [Packed]
struct Header {
    var tag: u8;
    var length: u32;
}
```

`[Packed]`, `[Pack(N)]`, `[Align(N)]` управляют упаковкой и выравниванием C-агрегатов. `offsetof` требует совместимого layout. Bitfields, широкий набор calling conventions и произвольные C++ классы ещё не покрыты универсальным ABI.

## Секции и thread-local storage

```cyber
[Section(".data.fast")]
[Align(64)]
var shared: u32 = 0;

[ThreadLocal]
var perThreadCounter: u32 = 0;
```

Такие атрибуты относятся к native LLVM, а не LumineVM. `[Section]` выбирает секцию отдельного глобального символа или функции; итоговое размещение зависит от linker script и object format. Для TLS нужен подходящий системный runtime/toolchain.

## Внешние функции

```cyber
pub export fn OnStart() -> void { }
```

`extern fn` и функции, экспортируемые через `pub export`, требуют согласованного ABI. Для сложного C++ интерфейса рекомендована внешняя обёртка `extern "C"`.

## Настройка памяти при freestanding

```json
{
  "language": "freestanding",
  "target": {"runtime": "native", "backend": "llvm", "freestanding": true},
  "link": {
    "memory": {
      "alloc": "cyber_alloc", "free": "cyber_free",
      "copy": "cyber_memcpy", "set": "cyber_memset"
    }
  }
}
```

Имена символов переопределяют вызовы системных процедур памяти; реализации обязано предоставить приложение или используемая платформа.
