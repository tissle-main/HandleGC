# HandleGC — детальний план доробки

Цей документ — робоча інструкція для виконавця (людини або Claude Code). Кожен етап має:
**мету**, **конкретні зміни** (файли, функції), **критерії готовності**. Етапи виконуються по черзі;
після кожного — збірка, тести, окремий коміт. Прийняті архітектурні рішення описано в `CLAUDE.md`
і без обговорення з автором не змінюються.

---

## Загальні правила

- Стиль коду — як у репозиторії: дужки з нового рядка, `if(`/`while(` без пробілу, `#region Static` /
  `#region Instance`, XML-документація для `internal`-методів, коментарі в коді англійською.
- Кожна зміна протоколу синхронізації супроводжується коментарем «чому це коректно» (порядок операцій,
  бар'єри, що гарантує CAS).
- Жодних `lock`/`Monitor` у шляху доступу до об'єкта. Блокування допускаються лише там, де вони вже є
  (`allocationHeapLock`) або явно описані в цьому плані.
- Будь-яке читання поля, яке змінює інший потік, — через `Volatile.Read`, запис — через `Volatile.Write`
  або `Interlocked`. Код має бути коректним і на ARM64, а не лише на x86.
- Команди: `dotnet build -c Release`, `dotnet test`, запуск стрес-тесту — див. етап 6.

---

## Етап 0. Підготовка репозиторію

**Мета:** зробити код тестованим і кросплатформним, не змінюючи логіку.

### 0.1. Структура рішення

```
HandleGC.slnx
src/HandleGC/                 бібліотека (classlib), увесь нинішній код, крім Program.cs
samples/HandleGC.Stress/      консольна програма стрес-тесту (замість нинішнього Program.cs)
tests/HandleGC.Tests/         xUnit-тести
bench/HandleGC.Bench/         BenchmarkDotNet (етап 8)
bench/HandleBench/            наявний мікробенчмарк Direct/Handle/Inline (покласти як є)
docs/                         цей план, результати вимірювань
```

- `src/HandleGC`: `OutputType` = Library, зберегти `AllowUnsafeBlocks`, `Nullable`, `ImplicitUsings`.
  `PublishAot` перенести в `samples/HandleGC.Stress`.
- Додати `[assembly: InternalsVisibleTo("HandleGC.Tests")]` і `("HandleGC.Bench")`.

### 0.2. Кросплатформне виділення пам'яті

`Imports/WinImports.cs` працює лише на Windows. Додати абстракцію:

```csharp
internal static unsafe class VirtualMemory
{
    internal static byte* ReserveAndCommit(ulong size);   // Windows: VirtualAlloc; інші ОС: NativeMemory.AlignedAlloc(size, 2 МБ) + Clear
    internal static void Decommit(byte* address, ulong size); // Windows: VirtualFree(MEM_DECOMMIT); інші: no-op (поки що)
    internal static void Release(byte* address, ulong size);
}
```

Замінити виклики `WinImports.ReserveAndCommit` у `LowerAddressSpace.Init` і `UpperAddressSpace.Init`.

### 0.3. Конфігурація замість констант

Зараз розміри — `const` (`LowerAddressSpace.Size`, `UpperAddressSpace.Size`, `AllocationRegionSize`,
кількість апаратних потоків = 2). Ввести:

```csharp
internal sealed class GCConfig
{
    public ulong LowerSpaceSize = 4096UL * 25000;
    public ulong UpperSpaceSize = 4096UL * 25000;
    public ulong AllocationRegionSize = 4096UL * 250;
    public int MutatorThreadCount = 2;          // апаратні потоки-мутатори
    public int MarkBatchBytes = 64 * 1024;      // порція під одне очікування safepoint (етап 2)
    public ulong LargeObjectThreshold = 256 * 1024; // етап 3
}
```

`AllocationRegionSize` лишається ступенем зручності, але всі обчислення мають брати його з конфігу.

### 0.4. Ініціалізація й скидання рантайму

Ввести точку входу:

```csharp
internal static unsafe class Runtime
{
    internal static void Init(GCConfig config);     // LAS + UAS + Globals + апаратні потоки
    internal static void Shutdown();                // зупинити потоки, звільнити пам'ять
}
```

Тести викликатимуть `Init`/`Shutdown` для кожного тесту (тести рантайму — послідовні, без паралелізму
xUnit: `[assembly: CollectionBehavior(DisableTestParallelization = true)]`).

### 0.5. Апаратні потоки: масив замість двох полів

`Globals` має `hardwareThread1`/`hardwareThread2`. Замінити на масив `HardwareThread*` довжиною
`MutatorThreadCount`, розміщений у верхньому просторі після `Globals` (кожен елемент — 64 байти, вже так).
Відповідно переписати `Init`, `RunAll`, `ContainsHandleTableChunk`, `WaitForSafePoints`.

**GC-потік — окремий**, він не алокує (див. етап 4.3). `RunGCThread` у нинішньому вигляді (мутатор + GC
в одному потоці) прибрати.

### Критерії готовності

- `dotnet build` проходить для всіх проєктів на Windows і Linux.
- `samples/HandleGC.Stress` поводиться як нинішній `Program.cs` (навантаження + періодичні збирання).
- Порожній тестовий проєкт запускається через `dotnet test`.

---

## Етап 1. Протокол handle на CAS

**Мета:** прибрати всі неатомарні read-modify-write слова handle.

### 1.1. Що зламано зараз

| Місце | Проблема |
|---|---|
| `HandleTable.SetRSFlag/SetGCLocked/SetUsageCount/SetObjectAddress` | RMW без CAS: перезаписують чужі зміни |
| `GarbageCollector`: `*handle = Handle.SetGCLocked(*handle, true)` | губить інкремент `UsageCount` мутатора → GC переміщує об'єкт, яким користуються |
| `GarbageCollector`: `*handle = Handle.SetObjectAddress(0, newAddress)` | «воскрешає» handle, який мутатор обнулив у `DeleteObject` |
| `HandleTable.SetRSFlag` при паралельному `DeleteObject` | GC записує назад старе значення → handle назавжди ненульовий, вказує на мертвий об'єкт |
| `ObjectAccessor.AcquireObject` | після очікування `GCLocked` одразу викликає `action` з fast path, хоча GC міг уже знову поставити `RSFlag` |
| `ObjectAccessor.DeleteObject` (slow path) | `*handle = 0` звичайним записом поверх лічильника |
| ABA | між читанням `HandleIndex` із заголовка і CAS handle могли звільнити й видати іншому об'єкту |

### 1.2. Примітиви

У `Handle.cs` (або новий `HandleOps.cs`):

```csharp
/// Atomically sets RSFlag if the handle still points to expectedAddress.
/// Returns false if the handle was freed or reassigned (object deleted).
internal static bool TrySetRS(ulong* handle, byte* expectedAddress);

/// Atomically sets GCLocked (RSFlag must already be set). Returns false if the handle changed owner.
internal static bool TryLock(ulong* handle, byte* expectedAddress);

/// Publishes the new address and clears all flags. Expected value: locked handle with UsageCount == 0.
/// Returns false if the object was deleted meanwhile (the copy must be discarded).
internal static bool TryPublish(ulong* handle, byte* oldAddress, byte* newAddress);

/// Clears RSFlag without moving (used when the GC gives up on an object).
internal static void ClearRS(ulong* handle, byte* expectedAddress);
```

Кожен — CAS-цикл: прочитати `v`, перевірити `(v & AddressMask) == expectedAddress` (захист від ABA),
обчислити нове значення, `Interlocked.CompareExchange`, повторити при невдачі.

Методи `HandleTable.Set*` без CAS — видалити або залишити лише для ініціалізації свіжого слота
(`HandleTableChunk.Allocate`, де слот гарантовано нульовий і належить потоку).

### 1.3. Новий `AcquireObject`

```csharp
internal static void AcquireObject(ulong* handle, delegate*<byte*, void> action)
{
    while(true)
    {
        ulong v = Volatile.Read(ref *handle);
        if((v & RSFlag) == 0)
        {
            // Fast path. Safe until the next safepoint: the GC waits for an epoch after setting RSFlag.
            action(GetObjectAddress(v) + ObjectHeader.Size);
            return;
        }
        if((v & GCLockedFlag) != 0)
        {
            SpinUntil(() => (Volatile.Read(ref *handle) & GCLockedFlag) == 0);
            continue;                                    // re-read: RSFlag may be set again
        }
        if(UsageCount(v) == MaxUsageCount)
        {
            Thread.SpinWait(1);                          // overflow guard
            continue;
        }
        if(Interlocked.CompareExchange(ref *handle, v + UsageOne, v) != v)
        {
            continue;
        }
        action(GetObjectAddress(v) + ObjectHeader.Size);
        AtomicDecrementUsage(handle);
        return;
    }
}
```

### 1.4. Новий `DeleteObject`

Ownership гарантує, що в момент видалення інших користувачів об'єкта немає. Тому:

```csharp
internal static void DeleteObject(ulong* handle)
{
    while(true)
    {
        ulong v = Volatile.Read(ref *handle);
        if((v & GCLockedFlag) != 0) { SpinUntil(not locked); continue; }   // GC is copying it right now
        byte* address = GetObjectAddress(v);
        if(Interlocked.CompareExchange(ref *handle, 0, v) != v) continue;    // RSFlag may have changed: retry
        ((ObjectHeader*)address)->Alive = false;   // MUST be the last write of the mutator to object memory
        return;
    }
}
```

Порядок важливий: спершу handle → 0 (після цього GC не зможе заблокувати об'єкт: `TryLock` побачить
іншу адресу), потім `Alive = false`.

### 1.5. GC: переміщення одного об'єкта

```
1. header.Alive == false        → пропустити
2. TrySetRS(handle, addr)       → false: об'єкт видалено, пропустити
   ... (епоха — один раз на порцію, етап 2) ...
3. TryLock(handle, addr)        → false: видалено, пропустити
4. чекати UsageCount == 0
5. копіювати
6. TryPublish(handle, addr, newAddr) → false: видалено під час копіювання → копію вважати мертвою
                                       (Alive = false у новій копії, місце не рахувати живим)
```

### 1.6. UsageCount

`UsageCount` має 15 біт. Інкремент при значенні `0x7FFF` не робити (п. 1.3). Додати `Debug.Assert`
на декремент нуля.

### Критерії готовності

- У `src/` не лишилося записів у слово handle, крім CAS і ініціалізації свіжого слота
  (перевірити пошуком `*handle =` і `HandleTable.Set`).
- Юніт-тести на кожен примітив: успіх, ABA (handle перевидано), видалений handle, конкурентний CAS.

---

## Етап 2. Safepoint через епохи

**Мета:** надійне очікування всіх апаратних потоків замість `bool safePointReached`.

### 2.1. Дані

```csharp
// Globals: epoch на окремій кеш-лінії (поруч НЕ має бути allocationHeapLock та інших полів, які часто пишуть)
[StructLayout(LayoutKind.Explicit, Size = 64)]
internal struct EpochLine { [FieldOffset(0)] internal ulong value; }

// HardwareThread (Size = 64): замість safePointReached
internal ulong seenEpoch;
internal int parked;      // 1 = thread is idle and holds no raw object addresses
```

### 2.2. Мутатор

```csharp
[MethodImpl(MethodImplOptions.AggressiveInlining)]
internal static void SafePoint(HardwareThread* self)
{
    ulong global = Volatile.Read(ref Globals->epoch.value);
    if(global != self->seenEpoch)
    {
        Volatile.Write(ref self->seenEpoch, global);   // release: all earlier fast-path accesses are done
    }
}

internal static void Park(HardwareThread* self)   { SafePoint(self); Volatile.Write(ref self->parked, 1); }
internal static void Unpark(HardwareThread* self) { Interlocked.Exchange(ref self->parked, 0); SafePoint(self); }
```

Порядок у `Unpark` (повний бар'єр, потім читання епохи) — обов'язковий; див. коментар до 2.4.

### 2.3. GC

```csharp
internal static void WaitForSafePoints()
{
    ulong target = Interlocked.Increment(ref Globals->epoch.value);   // full fence: RSFlags set before are visible
    for(int i = 0; i < MutatorThreadCount; i++)
    {
        HardwareThread* t = Thread(i);
        var spin = new SpinWait();
        while(Volatile.Read(ref t->parked) == 0 && Volatile.Read(ref t->seenEpoch) < target)
        {
            spin.SpinOnce();
        }
    }
}
```

### 2.4. Обґрунтування (вписати в коментар у коді)

1. GC ставить RSFlag (CAS) → `Interlocked.Increment(epoch)` (повний бар'єр).
2. Мутатор на safepoint читає епоху (acquire) → усі його подальші читання handle бачать RSFlag.
3. Мутатор публікує `seenEpoch` (release) → усі fast-path доступи до цього safepoint завершені.
4. Якщо GC прочитав `parked == 1`, то `Interlocked.Exchange` у `Unpark` стався пізніше, і подальше читання
   епохи в мутатора побачить нову епоху разом з RSFlag.

### 2.5. Порції

`MarkObjectCount = 5` замінити на порцію за байтами (`GCConfig.MarkBatchBytes`): поставити RSFlag на живі
об'єкти, що вміщаються в порцію, одне `WaitForSafePoints`, потім переміщення. На багатьох ядрах кожне
очікування — це очікування найповільнішого потоку, тому порції мають бути великими.

### 2.6. Місця safepoint у прототипі

Поки немає компілятора, `SafePoint(self)` викликається явно: у кінці кожної ітерації циклу мутатора
(стрес-тест, бенчмарки) і перед блокуючими очікуваннями (`Park`).

### Критерії готовності

- `safePointReached` видалено.
- Тест: GC викликає `WaitForSafePoints`, поки мутатор у `Park` — GC не зависає.
- Тест: мутатор, що не доходить до safepoint, блокує GC (очікування з тайм-аутом у тесті фіксує це).

---

## Етап 3. AllocationHeap і регіони

### 3.1. Гонка при створенні нового регіону (`AllocationHeap.TakeFreeRegion`)

Зараз: під lock збільшується `allocationHeapSize`, lock знімається, **потім** записуються
`regionState = Active` і `allocatedSize`. Пам'ять нового регіону обнулена, тобто `regionState == Free (0)`.
Інший потік у цей момент може знайти регіон у циклі пошуку і захопити його через CAS `Free → Active`.
Два потоки отримують один регіон.

**Виправлення:** ініціалізувати заголовок (`allocatedSize`, потім `Volatile.Write(regionState, Active)`)
**до** публікації нового `allocationHeapSize`, усередині lock. Сам `allocationHeapSize` писати через
`Volatile.Write`, читати (`PageCount`) через `Volatile.Read`.

### 3.2. Порядок публікації станів

- Списання регіону (`ObjectAllocator.Allocate`): спершу всі записи об'єктів і `allocatedSize`, потім
  `Volatile.Write(ref regionState, Retired)`.
- Звільнення (`CollectAllocationRegion`): спершу `allocatedSize = AllocationRegionHeader.Size`,
  потім `Volatile.Write(ref regionState, Free)`.
- GC читає `regionState` через `Volatile.Read` і лише потім `allocatedSize`.

### 3.3. Повернення крайніх регіонів

Зараз повертається лише один крайній регіон. Після звільнення крайнього під lock повертати в циклі,
поки крайній регіон має стан `Free`. Регіони, що повертаються, можна decommit'ити (`VirtualMemory.Decommit`).

### 3.4. Великі об'єкти

`ObjectAllocator.Allocate`: якщо `ObjectHeader.Size + size > AllocationRegionSize - AllocationRegionHeader.Size`,
нинішній цикл безкінечно списує регіони. Додати перевірку на вході:

- поки немає UnmanagedHeap-алокатора — кидати `ArgumentOutOfRangeException` з чітким повідомленням;
- поріг `GCConfig.LargeObjectThreshold` — на майбутнє (великі об'єкти в UnmanagedHeap).

### 3.5. `out bool success` після `TakeFreeRegion`

У `Globals.Init` результат `TakeFreeRegion(out success)` ігнорується. Перевіряти.

### Критерії готовності

- Тест: N потоків одночасно беруть регіони, коли вільних немає (кожен змушений розширювати купу) —
  усі отримані регіони різні.
- Тест: алокація об'єкта, більшого за регіон, кидає виняток, а не зависає.

---

## Етап 4. GlobalHeap і єдиний GC-потік

### 4.1. Помилка в `CollectGlobalHeap`

Останній рядок `globalHeapSize = (ulong)(allocationAddress - startAddress)` — неправильний (на цей момент
`startAddress` уже дорівнює кінцю купи). Має бути
`Volatile.Write(ref globalHeapSize, (ulong)(allocationAddress - LowerAddressSpace.StartAddress))`.

### 4.2. Резервування місця в `CollectAllocationRegion`

Вільне місце між кучами ділять GC (росте GlobalHeap) і мутатори (`TakeFreeRegion`, росте AllocationHeap).
Перевірка й резервування мають бути однією операцією для обох:

```csharp
internal static void CollectAllocationRegion(AllocationRegionHeader* region)
{
    // 1. Count live bytes. The region is retired: no new objects; Alive only goes true -> false.
    ulong live = CountLiveBytes(region);

    // 2. Reserve under the same lock as TakeFreeRegion.
    AcquireAllocationHeapLock();
    if(LowerAddressSpace.FreeSpace < live)
    {
        ReleaseAllocationHeapLock();
        RequestGlobalCompaction();            // try CollectGlobalHeap first, then retry later
        return;
    }
    byte* top = GlobalHeap.TopAddress;
    Volatile.Write(ref Globals->globalHeapSize, Globals->globalHeapSize + live);
    ReleaseAllocationHeapLock();

    // 3. Move (protocol from stage 1, batches from stage 2).
    ulong moved = MoveLiveObjects(region, top);

    // 4. Give back the unused part of the reservation (objects deleted meanwhile).
    if(moved < live)
    {
        Volatile.Write(ref Globals->globalHeapSize, Globals->globalHeapSize - (live - moved));
    }
    // 5. Free the region (stage 3.2), return edge regions (stage 3.3).
}
```

Записувач `globalHeapSize` — лише GC-потік, тому `Volatile.Write` достатньо; мутатори в `FreeSpace`
читають через `Volatile.Read`. `FreeSpace` теж читає обидва розміри через `Volatile.Read`.

«Дірок» у GlobalHeap не виникає: об'єкти, видалені між кроками 1 і 3, просто не копіюються, а живі
копіюються підряд від `top`. Тому `moved` — це рівно зайняті байти від `top`, і крок 4 повертає
лише невикористаний хвіст резерву.

### 4.3. Єдиний GC-потік

- `GCThread` — окремий потік рантайму з циклом: `CollectAllocationHeap` → `CollectHandleTable` →
  (за умовою) `CollectGlobalHeap` → сон/очікування сигналу.
- Перевірка інваріанту: у `Debug`-збірці кожен метод `GarbageCollector` перевіряє
  `Environment.CurrentManagedThreadId == gcThreadId`.
- Сам GC-потік не алокує в керованій купі і не є мутатором (не входить у `WaitForSafePoints`).

### 4.4. Зворотний тиск

`TakeFreeRegion`: якщо вільного місця менше за поріг (наприклад, 2 регіони на мутатор) — розбудити GC
(`Globals->gcRequested`, `ManualResetEventSlim` у прототипі) і чекати, перебуваючи в `Park`.
`OutOfMemoryException` — лише якщо після повного циклу GC місця так і немає.

### 4.5. Тригер `CollectGlobalHeap`

Не за лічильником ітерацій, як зараз, а коли частка мертвих байтів у GlobalHeap перевищує поріг
або коли резервування в 4.2 не вдалося.

### Критерії готовності

- Тест на сценарій «GC і мутатори одночасно претендують на останні мегабайти»: сумарний розмір куч
  ніколи не перевищує `LowerSpaceSize`, жодного перекриття регіону з GlobalHeap (перевірка інваріантів, етап 6.3).
- Тест зворотного тиску: мутатори з високим темпом алокацій не отримують OOM, поки є що збирати.

---

## Етап 5. HandleTable і bitmap chunk'ів

### 5.1. `HandleTableBitmap.MarkFree`

`words[wordIndex] |= ...` без атомарності, а `MarkOccupied` в іншому потоці робить `Interlocked.And`
по тому самому слову → втрачені оновлення. Замінити на `Interlocked.Or`.

Нагадування про семантику: у bitmap **1 = chunk вільний**, `MarkOccupied` скидає біт.

### 5.2. `ReserveFreeChunk`

- Читати слово через `Volatile.Read`.
- `wordIndex -= 1; continue;` на `uint` при `wordIndex == 0` працює лише завдяки переповненню —
  переписати явним внутрішнім циклом по слову.

### 5.3. `CollectHandleTable` (зараз TODO)

Зараз у кожному слові перевіряється лише перший зайнятий chunk. Потрібно:

- пройти **всі** зайняті chunk'и (біти 0) у кожному слові;
- пропустити chunk'и, що належать апаратним потокам (`ContainsHandleTableChunk` для N потоків);
- `chunk.Scan()`: якщо є вільні handle — `MarkFree`.

Гонка «GC позначив chunk вільним, а потік саме з ним працює» неможлива лише якщо потік не може отримати
chunk, не позначивши його зайнятим. Перевірити це в коді `HandleAllocator`/`ReserveFreeChunk` і описати
в коментарі.

### Критерії готовності

- Тест: N потоків алокують і видаляють об'єкти; кількість зайнятих handle після завершення =
  кількість живих об'єктів; жоден handle не виданий двічі.

---

## Етап 6. Тести

### 6.1. Юніт-тести (`tests/HandleGC.Tests`)

- Бітові операції `Handle` (маски, межі `UsageCount`).
- Примітиви етапу 1 (у тому числі ABA).
- `HandleTableChunk.Allocate/Scan`, `HandleTableBitmap`.
- `ObjectAllocator` (розміри, списання регіону, великі об'єкти).
- Епохи: `Park`/`Unpark`, очікування.

### 6.2. Стрес-тест із перевіркою вмісту (`samples/HandleGC.Stress`)

Кожен об'єкт містить самоперевірний вміст:

```
[ObjectHeader][handleIndex: uint][version: uint][payloadLength: int][payload ...][checksum: ulong]
```

- Мутатори (N потоків): алокують об'єкти випадкового розміру, читають (перевіряють `handleIndex`
  і checksum), пишуть (збільшують `version`, перераховують checksum), видаляють. Читання й запис — через
  `AcquireObject`. Наприкінці кожної ітерації — `SafePoint`.
- GC-потік працює безперервно.
- Будь-яка невідповідність → негайне падіння з дампом: індекс handle, очікуване/фактичне значення,
  адреса, стан handle.
- Параметри командного рядка: кількість потоків, тривалість, частка живих об'єктів, seed.
- Цільовий прогін: 10 хвилин без помилок на кількості потоків = кількість ядер.

### 6.3. Перевірка інваріантів купи (`Invariants.Check()`)

Викликається GC-потоком між збираннями в Debug-режимі і наприкінці стрес-тесту:

1. Кожен живий об'єкт у GlobalHeap і в регіонах: `handle[header.HandleIndex] & AddressMask == адреса об'єкта`.
2. Кожен ненульовий handle вказує на живий об'єкт із тим самим `HandleIndex`.
3. Об'єкти в GlobalHeap щільні (сума `Length` = `globalHeapSize`).
4. `globalHeapSize + allocationHeapSize ≤ LowerSpaceSize`, вершина GlobalHeap не заходить на регіони.
5. Жоден handle не має `GCLocked` поза роботою GC; `UsageCount == 0` у стані спокою.

### 6.4. Систематичне тестування гонок (за бажанням)

Microsoft Coyote для .NET — для протоколу етапів 1–2 на малих сценаріях (2 мутатори, 1 GC, 3 об'єкти).
Альтернатива — модель протоколу в TLA+ (`docs/protocol.tla`).

**Зроблено (етап 9):** замість Coyote (не перехоплює `Interlocked`/`Volatile` над сирими вказівниками) і TLA+ (інша мова) —
вичерпна перевірка явної моделі протоколу на C#: `tests/HandleGC.Tests/Model`. Модель повторює кроки `Begin`/`BeginSlow`/`End`,
`DeleteObject`, `SafePoint`/`Park`/`Unpark`, `MarkBatch`/`TryMoveObject`, `WaitForSafePoints`; кожне звернення до спільної пам'яті —
окремий атомарний крок, перебираються всі переплетення (дедуплікація станів). Перевіряє: мутатор торкається лише пам'яті свого
об'єкта, записи не губляться, видалений handle не воскресає, немає deadlock'ів, наприкінці handle чисті й немає «осиротілих» живих копій.
Сім сценаріїв (запис, двоє читачів, припаркований потік, видалення, два переміщення, ущільнення з видаленням, повторне використання
handle — ABA) — від сотень до ~19 тис. станів, менше секунди. Кожна з шести навмисних поломок протоколу знаходиться.

Знайдено **deadlock**: `TryMoveObject` чекав safepoint для відкладених видалень, тримаючи `GCLocked`, а мутатор у `WaitForUnlock`
не доходить до safepoint. Виправлено: очікування — до `TryLock` (і лише якщо handle ще позначений, `HandleOps.IsMarked`).
Також модель показала, що повторне читання handle у `BeginSlow` після розблокування не потрібне для безпеки (знову захопити об'єкт
GC може лише після safepoint цього мутатора); його лишено — воно дешеве.

Обмеження: модель послідовно узгоджена (переупорядкування заліза не моделюються — там аргумент тримається на бар'єрах, п. 2.4)
і підтримується вручну: зміна протоколу в коді вимагає зміни моделі.

---

## Етап 7. Захист від Spectre v1

- Розмір HandleTable — ступінь двійки; при кожному доступі за індексом: `table[index & HandleTableMask]`.
- Те саме для bitmap chunk'ів.
- Записати модель загроз у README: програмна ізоляція гарантує цілісність і надійність, конфіденційність
  від недовіреного коду — лише апаратна межа (окремий адресний простір).

---

## Етап 8. Вимірювання

Проєкт `bench/HandleGC.Bench` на BenchmarkDotNet + окремі довгі прогони в `samples/HandleGC.Stress`
з ключем `--measure`. Результати — у `docs/results/YYYY-MM-DD-<машина>.md` з описом заліза
(процесор, кількість ядер, обсяг кешів, ОС, версія .NET).

| Метрика | Як міряти | Навіщо |
|---|---|---|
| Ціна доступу через handle | Direct vs Handle vs Handle+кешована адреса на списку, дереві, хеш-таблиці (див. `bench/HandleBench`) | базова ціна непрямості |
| Максимальний темп алокацій, з яким справляється один GC-потік | мутатори алокують з фіксованим темпом, частка живих 1% / 10% / 30%; збільшувати темп, поки вільне місце не почне падати | чи достатньо одного GC-потоку |
| Затримка доступу під час GC | гістограма часу `AcquireObject` (p50/p99/max) з GC і без; частка slow path | вплив GC на програми |
| Час `WaitForSafePoints` | від кількості мутаторів (1, 2, 4, …, усі ядра) і `MarkBatchBytes` | вибір розміру порції |
| Пам'ять | байт службових даних на об'єкт, заповненість HandleTable, фрагментація chunk'ів | ціна моделі в пам'яті |

---

## Етап 9. Покращення за результатами вимірювань

Робити лише те, що вимірювання показали потрібним:

- **Звільнення мертвих регіонів без сканування:** пакетний лічильник мертвих байтів на регіон
  (потік накопичує локально для «поточного» регіону, одне `Interlocked.Add` при зміні регіону або на
  safepoint). Лічильник — лише підказка: перед звільненням GC перевіряє.
- **Розмір порції** `MarkBatchBytes` — за результатами вимірювання очікування safepoint.
- **«Товстий» handle** (тип об'єкта в handle) — експеримент, якщо перевірки типу/віртуальні виклики
  помітні.
- **API кешування адреси** між safepoint'ами для гарячих циклів (у майбутньому — робота компілятора).
- Decommit сторінок звільнених регіонів і повністю порожніх сторінок усередині них.

---

## Порядок комітів

1. `stage0: solution layout, cross-platform memory, config, runtime init`
2. `stage1: CAS-based handle protocol`
3. `stage2: epoch-based safepoints`
4. `stage3: allocation region fixes`
5. `stage4: global heap reservation, single GC thread, backpressure`
6. `stage5: handle table bitmap fixes`
7. `stage6: unit tests, stress test, invariants`
8. `stage7: index masking`
9. `stage8: benchmarks and first results`

Етап 6 можна починати паралельно з етапом 1: стрес-тест на нинішньому коді має **падати** — це
підтвердить, що він здатен ловити гонки, а після етапів 1–5 він має проходити.
