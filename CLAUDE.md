# HandleGC — контекст для Claude Code

Дослідницький прототип GC для ОС із програмною ізоляцією процесів (SIP OS, ідея з Microsoft Singularity).
C# / .NET (`net11.0`, `AllowUnsafeBlocks`). Автор працює лише з .NET.
Спілкування — українською. Коментарі й XML-документація в коді — англійською, як у наявному коді.

**Детальний покроковий план робіт: `docs/PLAN.md`.** Працювати по етапах, по черзі, з окремим комітом
на етап. Перед початком етапу перечитати його в плані.
Специфікація (інваріанти, структури, протоколи покроково) — `docs/DESIGN.md`; змінюючи протокол чи структуру, оновити її.

## Ідея

- Усі процеси в одному адресному просторі; ізоляцію дає мова без операцій з адресами.
- Фази mark немає: часом життя об'єктів керує ownership-система мови (як у Rust).
- Фази оновлення посилань немає: усі посилання — стабільні handle у глобальній `HandleTable`.
- GC має лише конкурентну фазу переміщення.

## Прийняті рішення (не змінювати без обговорення з автором)

1. **Модель із таблицею handle.** Альтернативи (зворотні вказівники, handle у полі-власнику) розглянуто
   й відкинуто: таблиця не переміщується, тому позики на handle завжди валідні.
2. **Дві кучі в нижньому адресному просторі:** `GlobalHeap` (росте вгору від початку) і `AllocationHeap`
   (регіони апаратних потоків, росте вниз від кінця). Перехід на рівні регіони відкладено.
3. **Головний інваріант: GC-потік завжди один.** Він окремий, сам не алокує, межу GlobalHeap змінює лише він.
4. **Протокол handle:** `[RSFlag | GCLocked | UsageCount(15) | Address(47)]`. Fast path без атомарних
   операцій при `RSFlag = 0`; slow path через атомарний `UsageCount`; `GCLocked` на час копіювання;
   після встановлення `RSFlag` GC чекає safepoint усіх мутаторів (епохи, див. план, етап 2).
   Усі зміни слова handle — лише через CAS.
5. Затримки важливіші за пропускну здатність: довга робота GC допустима, бо через `RSFlag` вона впливає
   лише на об'єкти, що саме переміщуються.

## Корисно знати про код

- `LAS/` — нижній адресний простір (купи, алокатор, GC); `UAS/` — верхній (`Globals`, апаратні потоки,
  HandleTable, bitmap chunk'ів).
- `HandleTableBitmap`: **біт 1 = chunk вільний**; `MarkOccupied` скидає біт.
- Spectre v1: розміри HandleTable і bitmap — ступені двійки (compile-time перевірка); доступ за індексом лише через
  `HandleTable.GetHandle(index)` / `HandleTableBitmap.GetChunk`/`GetWordByIndex` — вони маскують індекс. Не писати
  `UpperAddressSpace.HandleTable + index` напряму. Модель загроз — у README.
- Верхній простір лише резервується: комітяться `Globals`, апаратні потоки й bitmap, таблиця handle — префіксом кроками
  `HandleTable.CommitStep` (64 КіБ), коли потік бере chunk за межею (`HandleTable.EnsureCommitted` у `ReserveFreeChunk`; не decommit'иться).
  Обходи всієї таблиці — лише до `HandleTable.CommittedHandleCount`; тест, що вручну позначає chunk'и зайнятими й запускає GC, мусить
  їх закомітити. Некерована купа не комітиться.
- `AllocationRegionHeader` (8 Б) на початку кожного регіону; `allocatedSize` включає заголовок.
- `ObjectHeader` (16 Б): `Alive | TypeAddress`, `Length` (разом із заголовком), `HandleIndex`.
- Мертві байти глобальної купи рахують мутатори: `DeleteObject(self, handle)` додає довжину до `HardwareThread.globalHeapDeadBytes`
  (без атомарних операцій), `CollectGlobalHeap` — до вилучених; `GarbageCollector.GlobalHeapDeadBytes` — різниця. Обходу купи немає.
- Пам'ять виділяється через `Imports/VirtualMemory` (Windows: `VirtualAlloc`; інші ОС: `NativeMemory.AlignedAlloc`).
- Нижній простір лише резервується; commit — при рості купи в проміжок, і лише в межах інтервалу «можливо незакомічено»
  (`LowerAddressSpace.TakeUncommitted`/`MarkUncommitted`, під lock'ом купи алокацій): commit на кожному рості коштував 15–20% темпу.
  GC знімає commit з тіл регіонів, вільних довше за `GCConfig.DecommitDelayMilliseconds` (стан `Decommitted`, заголовок лишається),
  і з частини проміжку, що пробула вільною всю затримку (`DecommitFreeSpace`). Режим `--measure decommit`.
- Розміри й кількість мутаторів — у `GCConfig`; запуск/зупинка — `Runtime.Init(config)` / `Runtime.Shutdown()`.
  GC-потік — `GCThread` (`Runtime.StartGCThread()`); у Debug методи `GarbageCollector` перевіряють, що їх
  викликає лише один потік (перший, що викликав GC після `Init`).
  Апаратні потоки — масив у верхньому просторі після `Globals` (`Globals->GetHardwareThread(i)`).
- Структура: `src/HandleGC` (бібліотека), `samples/HandleGC.Stress` (стрес і `--measure`), `tests/HandleGC.Tests` (xUnit,
  без паралелізму), `bench/HandleGC.Bench` (BenchmarkDotNet на реальній бібліотеці), `bench/HandleBench` (стара модель без бібліотеки).
- Модель протоколу: `tests/HandleGC.Tests/Model` — вичерпний перебір переплетень на малих сценаріях (етап 6.4) і навмисні
  поломки, які вона мусить знаходити. Зміна протоколу handle/safepoint у коді — змінити модель. GC ніколи не чекає safepoint,
  тримаючи `GCLocked` (мутатор у `WaitForUnlock` не доходить до safepoint — deadlock, знайдений моделлю).
- Доступ до об'єкта: `ObjectAccessor.Begin(handle)` → `ObjectAccess` (`Data`, `End`/`using`); fast path вбудовується, адреса дійсна
  до `End`. Між `Begin` і `End` — жодного safepoint (у Debug перевіряє `SafePoint`). `AcquireObject` — обгортка над ним.
- `GCConfig.MarkBatchBytes` = 256 KiB (етап 9): GC удвічі менше часу чекає safepoint, ніж із 64 KiB; slow path ~0,05% звернень.
- Лічильники для вимірювань — `GCStatistics` (завжди ввімкнені, лише на шляхах очікування/копіювання та зміни chunk'а handle, не на доступі до об'єкта).

## Вимірювання

- `bench/HandleGC.Bench` — ціна доступу (Direct / Handle / HandleCached / Acquire) на списку, дереві, хеш-таблиці.
  BenchmarkDotNet — `0.16.0-preview`: 0.15.x не знає net11.0.
- `HandleGC.Stress --measure alloc-rate|latency|safepoint|memory|overload|chunks|decommit|all [--threads N] [--step-seconds S]` — довгі прогони,
  друкують Markdown-таблиці. Мутаторів за замовчуванням — половина логічних процесорів: інакше ОС витісняє мутатори
  й safepoint'и чекають цілий квант.
- Результати — у `docs/results/YYYY-MM-DD-<машина>.md`, з описом заліза. Перші (`2026-12-06-aspire-a515-57.md`): handle коштує
  1,6–2,9×; один GC-потік встигав за ~650–1 450 МіБ/с;
  після порядку евакуації від краю й лічильника мертвих байтів — ~2,2 ГіБ/с. Міряти лише на вільній машині: стороннє навантаження
  витісняє мутатори й GC, і safepoint'и чекають квантів ОС.
- Порівняння з .NET GC, `malloc` і mimalloc — `--measure compare [--backends ...]` (кожен варіант в окремому процесі; mimalloc
  збирає `bench/mimalloc/build.ps1`). Результати — `docs/results/2026-12-17-aspire-a515-57-compare.md`: mimalloc швидший у 2,8–3,8 раза,
  хвіст затримок HandleGC 0,7 мс проти 18–40 мс пауз .NET GC (на охолодженій машині `malloc`/mimalloc теж 0,7 мс — межа ОС);
  під сплеском купа HandleGC ~310 МіБ (ліміт черги); у спокої після поступового commit таблиці handle — 35 МіБ, як `malloc`/mimalloc.
- Фрагментація нерухомих алокаторів — `--measure fragmentation [--backends ...]` (також остання таблиця `compare`): раунди «наповнити
  192 МіБ одного класу розміру → лишити випадкову 1/10 → спокій 16 МіБ/с»; класи (144–208, 400–560, 1200–1700 Б) чергуються. Наповнення
  обмежене таблицею handle (2M). Результати (розділ 6 того самого файлу): після проріджування HandleGC 63–66 МіБ при 21,4 МіБ живих
  (3,1×; з них 16 МіБ — закомічена таблиця handle), `malloc`/mimalloc 410–660 МіБ (28–30×), .NET GC 19–24×. Міряти з `--step-seconds 5`:
  з кроком 1 с HandleGC не встигає ущільнити купу до кінця спокою.
- З чого складається ціна — `--measure breakdown` (розділ 8; варіанти навантаження — `Comparison.SkipRead/DelayFree/SafePointEvery`).
  Один потік, 10% живих: ітерація 248 нс проти 95 у mimalloc; ~80% розриву — випадкове читання через handle (184 проти 64 нс: залежний
  промах у таблиці й TLB), ~20% — алокація з видаленням (64 нс, як `malloc`); safepoint на кожній ітерації — ~0. За 6 потоків додається
  стеля GC-потоку: обхід регіонів ~2,4 ГіБ/с (~60 нс на об'єкт), GC зайнятий 85–100%. Очікування safepoint — ~2% часу GC.
  Мутатори без GC-потоку виміряти не можна: порожні chunk'и handle звільняє лише GC.
- Фрагментація chunk'ів handle після зворотного тиску коштує 0,05–0,7% часу мутатора (`--measure chunks`): політику вибору
  chunk'а свідомо не змінювали; потік спершу пересканує власний chunk, тож бере новий рідко.
- Зворотний тиск є і для регіонів, і для таблиці handle: без вільного chunk'а мутатор чекає цикл GC (`GCThread.WaitForCycle`),
  OOM — лише коли повний цикл нічого не звільнив або GC-потік не працює.
- Ліміт черги `Retired`-регіонів (`Globals.retiredRegionCount` — підказка, тести, що ставлять `Retired` вручну, її не рахують): без
  вільного регіону мутатор не росте купу, доки черга ≥ max(`RetiredBacklogRegionsPerMutator` × мутатори,
  `RetiredBacklogLiveRatio` × живі дані глобальної купи), а чекає (`GCThread.WaitForRetiredRegions`, не довше циклу, без `Sleep(1)`).
  Ліміт відносний, бо мала черга евакуюється молодою й GC копіює більше: фіксовані 24 МіБ коштували ~50% темпу, відношення 4 — 4–8%,
  а сплеск обмежило до ~310 МіБ. Тест нестачі місця вимикає ліміт (`RetiredBacklogRegionsPerMutator = 0`).
- `CollectAllocationHeap` евакуює регіони **від краю** (`PageCount` → 1): інакше внутрішні регіони витрачають проміжок між
  купами, крайові не звільняються, і під перевантаженням виникає livelock (`EvacuationOrderTests`, режим `--measure overload`).
