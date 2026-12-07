# Вычисления при компиляции

[Документация](../README.md) · [Руководство](README.md)

const, pure fn, sizeof/alignof/offsetof.

## Layout queries

```cyber
[Layout(.C)] [Packed]
struct Packet {
    var tag: u8;
    var count: u32;
}

const size: usize = sizeof(Packet);          // 5
const alignment: usize = alignof(Packet);     // 1
const offset: usize = offsetof(Packet, "count"); // 1
```

Поддерживаются и формы `sizeof<T>()`, `alignof<T>()`, `offsetof<T>("member")`. Результаты имеют тип `usize` и вычисляются по ABI **целевой платформы**. Для обычных Cyber-объектов `sizeof` не обещает C-совместимое представление.

## Ограниченный CTFE

```cyber
pure fn SumTo(n: i32) -> i32 {
    var sum: i32 = 0;
    var i: i32 = 0;
    while (i < n) {
        sum += i;
        i += 1;
    }
    return sum;
}
const sum: i32 = SumTo(4); // 6
```

Интерпретатор компилятора поддерживает ограниченный набор локальных вычислений, арифметику, `if`, `for`, `while`, вложенные вызовы подходящих `pure fn`. Ограничение: **32 уровня вызовов** и **10 000 шагов** на внешний вызов. Запрещены побочные эффекты, запись в globals, native вызовы и `unsafe`.

## Что не является const generics

```cyber
var buffer: u8[size + offset];
```

Константные выражения в длинах фиксированных массивов работают, однако **параметры типов-констант** в произвольных generics ещё не реализованы. Это две разные возможности.
