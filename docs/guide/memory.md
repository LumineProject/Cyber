# Память и unsafe

[Документация](../README.md) · [Руководство](README.md)

Heap, Span, volatile/atomic, pointer lifetime.

## Модель владения

У Cyber есть unmanaged пути с указателями и нативным выделением памяти, а также managed-хранилище в LumineVM. `unsafe` снимает часть ограничений компилятора, но **не** гарантирует корректный lifetime, выравнивание или отсутствие data race.

## `Span<T>` и `ReadOnlySpan<T>`

Типы стандартной библиотеки представляют непрерывный участок памяти, но не владеют им. `Slice` и `CopyTo` существуют в библиотечных реализациях; при перекрывающихся областях используйте документированную семантику копирования и не оставляйте span после уничтожения памяти.

## Native volatile

```cyber
fn ReadStatus(reg: u32*) -> u32 {
    unsafe { return Volatile.loadU32(reg); }
}
```

`Volatile` доступен native LLVM backend-у и не заменяет межпоточную синхронизацию. Указатель должен быть допустим и правильно выровнен.

## Атомарные операции

```cyber
fn Increment(counter: u32*) -> u32 {
    unsafe { return Atomic.fetchAdd<u32>(counter, 1, 4); }
}
```

Порядки памяти задаются compile-time числами: `0` relaxed, `1` acquire, `2` release, `3` acq_rel, `4` seq_cst. У `compareExchange` порядки для успеха и неудачи различаются, а возвращаемое значение — **старое содержимое ячейки**, не флаг `bool`.

## Библиотечные представления

`std/atomic` содержит `AtomicRef<T>` и `VolatileRef<T>` — **не владеющие** адресом wrappers, а не самостоятельные owning atomic objects. Аппаратные атомарные операции не эмулируются в LumineVM.

## Ограничения

Native операции требуют backend LLVM, `unsafe` и настройки `sandbox.unsafeMemory=true`. Полная проверка заимствований и предотвращение use-after-free ещё не завершены.
