// Сценарії передачі володіння і переміщення об'єктів GC
//
// Варіанти:
//   Direct  – прямі вказівники без жодної службової роботи (нижня межа; переміщувати об'єкти так не можна)
//   BackPtr – прямі вказівники + зворотний вказівник у заголовку: при кожній передачі володіння
//             компілятор записує в заголовок об'єкта адресу нового слота-власника (з перевіркою стану регіону)
//   Handle  – посилання через HandleTable, як у HandleGC
//   Inline  – слово handle лежить у полі-власнику (адреса + RSFlag/GCLocked/UsageCount), об'єкт має back-pointer на це поле
//
// Сценарії:
//   Move   – переносимо вузли між 1024 однозв'язними списками (pop з одного, push в інший)
//   Vec    – додаємо всі об'єкти у вектор, що росте вдвічі (переалокація переносить володіння всіма елементами)
//   Sort   – quicksort вектора володіючих посилань за полем Value
//   Evac   – GC переносить 1/8 об'єктів (один «регіон») у нове місце і виправляє посилання.
//            Тут Direct = класичне компактування: копіювання + прохід усієї купи для виправлення посилань

using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

static unsafe class Own
{
    // Вузол: [Type 8][Owner або Length|HandleIndex 8][Value 8][Left 8][Right 8] = 40 Б
    const int Size = 40;
    const int OwnerOff = 8;
    const int V = 16, L = 24, R = 32;
    const int RegionShift = 21;

    public static long Sink;
    public static List<long> Checks = new();

    // ---------- Пул об'єктів ----------

    sealed class Pool : IDisposable
    {
        public readonly int N;
        public readonly byte* Base;
        public readonly ulong* Table;
        public readonly ulong Mask;
        public readonly byte* RegionState;     // 0 = звичайний, 1 = Collecting

        public Pool(int n, long[] values)
        {
            N = n;
            Base = (byte*)NativeMemory.AlignedAlloc((nuint)n * Size, 64);
            ulong capacity = BitOperations.RoundUpToPowerOf2((ulong)n);
            Mask = capacity - 1;
            Table = (ulong*)NativeMemory.AlignedAlloc((nuint)(capacity * 8), 64);
            NativeMemory.Clear(Table, (nuint)(capacity * 8));
            long regions = ((long)n * Size >> RegionShift) + 1;
            RegionState = (byte*)NativeMemory.AllocZeroed((nuint)regions);
            for(int i = 0; i < n; i++)
            {
                byte* p = Addr(i);
                *(ulong*)p = (1UL << 63) | 0x1000;
                *(ulong*)(p + OwnerOff) = 0;
                *(long*)(p + V) = values[i];
                *(ulong*)(p + L) = 0;
                *(ulong*)(p + R) = 0;
                Table[i] = (ulong)p;
            }
        }

        public byte* Addr(int i) => Base + (long)i * Size;

        public void Dispose()
        {
            NativeMemory.AlignedFree(Base);
            NativeMemory.AlignedFree(Table);
            NativeMemory.Free(RegionState);
        }
    }

    // Бар'єр передачі володіння: компілятор вставляв би його після кожного запису володіючого посилання
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void SetOwner(byte* regionState, byte* heapBase, byte* obj, ulong* slot)
    {
        if(regionState[(obj - heapBase) >> RegionShift] != 0)
        {
            SetOwnerSlow(obj, slot);
            return;
        }
        *(ulong**)(obj + OwnerOff) = slot;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void SetOwnerSlow(byte* obj, ulong* slot)
    {
        // У реальному GC тут чекали б завершення евакуації об'єкта; у бенчмарку сюди не потрапляємо
        Volatile.Write(ref *(ulong*)(obj + OwnerOff), (ulong)slot);
    }

    // Передача володіння в InlineHandle: якщо GC позначив об'єкт (RSFlag), чекаємо завершення переміщення
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong TakeWord(ulong* slot)
    {
        ulong v = Volatile.Read(ref *slot);
        if((v & Layout.RSFlag) != 0) v = TakeWordSlow(slot);
        return v;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static ulong TakeWordSlow(ulong* slot)
    {
        ulong v;
        while(((v = Volatile.Read(ref *slot)) & Layout.RSFlag) != 0) Thread.SpinWait(1);
        return v;
    }

    // ================= Move: перенесення вузлів між списками =================

    const int Lists = 1024;

    static long MoveDirect(ulong* heads, int[] from, int[] to)
    {
        long moved = 0;
        for(int k = 0; k < from.Length; k++)
        {
            byte* x = (byte*)heads[from[k]];
            if(x == null) continue;
            heads[from[k]] = *(ulong*)(x + L);
            *(ulong*)(x + L) = heads[to[k]];
            heads[to[k]] = (ulong)x;
            moved++;
        }
        return moved;
    }

    static long MoveBackPtr(byte* rs, byte* hb, ulong* heads, int[] from, int[] to)
    {
        long moved = 0;
        for(int k = 0; k < from.Length; k++)
        {
            ulong* fromSlot = heads + from[k];
            ulong* toSlot = heads + to[k];
            byte* x = (byte*)*fromSlot;
            if(x == null) continue;

            byte* next = (byte*)*(ulong*)(x + L);
            *fromSlot = (ulong)next;                                     // володіння next → голова списку from
            if(next != null) SetOwner(rs, hb, next, fromSlot);

            byte* oldHead = (byte*)*toSlot;
            *(ulong*)(x + L) = (ulong)oldHead;                           // володіння oldHead → x.Left
            if(oldHead != null) SetOwner(rs, hb, oldHead, (ulong*)(x + L));

            *toSlot = (ulong)x;                                          // володіння x → голова списку to
            SetOwner(rs, hb, x, toSlot);
            moved++;
        }
        return moved;
    }

    static long MoveInline(byte* rs, byte* hb, ulong* heads, int[] from, int[] to)
    {
        long moved = 0;
        for(int k = 0; k < from.Length; k++)
        {
            ulong* fromSlot = heads + from[k];
            ulong* toSlot = heads + to[k];
            ulong xv = TakeWord(fromSlot);
            if(xv == 0) continue;
            byte* x = (byte*)(xv & Layout.AddressMask);
            ulong* xl = (ulong*)(x + L);

            ulong nextV = TakeWord(xl);
            *fromSlot = nextV;
            if(nextV != 0) SetOwner(rs, hb, (byte*)(nextV & Layout.AddressMask), fromSlot);

            ulong oldV = TakeWord(toSlot);
            *xl = oldV;
            if(oldV != 0) SetOwner(rs, hb, (byte*)(oldV & Layout.AddressMask), xl);

            *toSlot = xv;
            SetOwner(rs, hb, x, toSlot);
            moved++;
        }
        return moved;
    }

    static long MoveHandle(ulong* table, ulong mask, ulong* heads, int[] from, int[] to)
    {
        long moved = 0;
        for(int k = 0; k < from.Length; k++)
        {
            ulong x = heads[from[k]];
            if(x == Layout.NullHandle) continue;
            byte* p = Layout.Resolve(table, mask, x);
            heads[from[k]] = *(ulong*)(p + L);
            *(ulong*)(p + L) = heads[to[k]];
            heads[to[k]] = x;
            moved++;
        }
        return moved;
    }

    // ================= Vec: вектор, що росте =================

    struct Vec
    {
        public ulong* Data;
        public int Length;
        public int Capacity;
    }

    static void VecFree(ref Vec v)
    {
        if(v.Data != null) NativeMemory.Free(v.Data);
        v = default;
    }

    static void VecPushDirect(ref Vec v, ulong item)
    {
        if(v.Length == v.Capacity)
        {
            int cap = Math.Max(16, v.Capacity * 2);
            ulong* data = (ulong*)NativeMemory.Alloc((nuint)cap * 8);
            if(v.Data != null)
            {
                Buffer.MemoryCopy(v.Data, data, (long)cap * 8, (long)v.Length * 8);
                NativeMemory.Free(v.Data);
            }
            v.Data = data;
            v.Capacity = cap;
        }
        v.Data[v.Length++] = item;
    }

    static void VecPushBackPtr(byte* rs, byte* hb, ref Vec v, byte* item)
    {
        if(v.Length == v.Capacity)
        {
            int cap = Math.Max(16, v.Capacity * 2);
            ulong* data = (ulong*)NativeMemory.Alloc((nuint)cap * 8);
            if(v.Data != null)
            {
                Buffer.MemoryCopy(v.Data, data, (long)cap * 8, (long)v.Length * 8);
                NativeMemory.Free(v.Data);
                // Переалокація переносить володіння всіма елементами в новий буфер
                for(int i = 0; i < v.Length; i++)
                {
                    SetOwner(rs, hb, (byte*)data[i], data + i);
                }
            }
            v.Data = data;
            v.Capacity = cap;
        }
        v.Data[v.Length] = (ulong)item;
        SetOwner(rs, hb, item, v.Data + v.Length);
        v.Length++;
    }

    // ================= Sort: quicksort вектора володіючих посилань =================

    static void SortDirect(ulong* a, int lo, int hi)
    {
        while(lo < hi)
        {
            long pivot = *(long*)((byte*)a[(lo + hi) >>> 1] + V);
            int i = lo, j = hi;
            while(i <= j)
            {
                while(*(long*)((byte*)a[i] + V) < pivot) i++;
                while(*(long*)((byte*)a[j] + V) > pivot) j--;
                if(i <= j)
                {
                    (a[i], a[j]) = (a[j], a[i]);
                    i++;
                    j--;
                }
            }
            if(j - lo < hi - i) { SortDirect(a, lo, j); lo = i; }
            else { SortDirect(a, i, hi); hi = j; }
        }
    }

    static void SortBackPtr(byte* rs, byte* hb, ulong* a, int lo, int hi)
    {
        while(lo < hi)
        {
            long pivot = *(long*)((byte*)a[(lo + hi) >>> 1] + V);
            int i = lo, j = hi;
            while(i <= j)
            {
                while(*(long*)((byte*)a[i] + V) < pivot) i++;
                while(*(long*)((byte*)a[j] + V) > pivot) j--;
                if(i <= j)
                {
                    (a[i], a[j]) = (a[j], a[i]);
                    SetOwner(rs, hb, (byte*)a[i], a + i);
                    SetOwner(rs, hb, (byte*)a[j], a + j);
                    i++;
                    j--;
                }
            }
            if(j - lo < hi - i) { SortBackPtr(rs, hb, a, lo, j); lo = i; }
            else { SortBackPtr(rs, hb, a, i, hi); hi = j; }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static long ValIn(ulong* slot) => *(long*)(Layout.Unwrap(slot) + V);

    static void SortInline(byte* rs, byte* hb, ulong* a, int lo, int hi)
    {
        while(lo < hi)
        {
            long pivot = ValIn(a + ((lo + hi) >>> 1));
            int i = lo, j = hi;
            while(i <= j)
            {
                while(ValIn(a + i) < pivot) i++;
                while(ValIn(a + j) > pivot) j--;
                if(i <= j)
                {
                    ulong vi = TakeWord(a + i), vj = TakeWord(a + j);
                    a[i] = vj;
                    a[j] = vi;
                    SetOwner(rs, hb, (byte*)(vj & Layout.AddressMask), a + i);
                    SetOwner(rs, hb, (byte*)(vi & Layout.AddressMask), a + j);
                    i++;
                    j--;
                }
            }
            if(j - lo < hi - i) { SortInline(rs, hb, a, lo, j); lo = i; }
            else { SortInline(rs, hb, a, i, hi); hi = j; }
        }
    }

    static void SortHandle(ulong* table, ulong mask, ulong* a, int lo, int hi)
    {
        while(lo < hi)
        {
            long pivot = *(long*)(Layout.Resolve(table, mask, a[(lo + hi) >>> 1]) + V);
            int i = lo, j = hi;
            while(i <= j)
            {
                while(*(long*)(Layout.Resolve(table, mask, a[i]) + V) < pivot) i++;
                while(*(long*)(Layout.Resolve(table, mask, a[j]) + V) > pivot) j--;
                if(i <= j)
                {
                    (a[i], a[j]) = (a[j], a[i]);
                    i++;
                    j--;
                }
            }
            if(j - lo < hi - i) { SortHandle(table, mask, a, lo, j); lo = i; }
            else { SortHandle(table, mask, a, i, hi); hi = j; }
        }
    }

    // ================= Evac: GC переносить один «регіон» =================
    //
    // Дерево у формі купи над перемішаним порядком; переносимо об'єкти з першої 1/8 адресного діапазону

    static void EvacClassic(Pool p, byte* dst, int count, ulong* rootSlot)
    {
        byte* lo = p.Base;
        byte* hi = p.Base + (long)count * Size;
        // 1. Копіювання, у старому заголовку лишаємо адресу нової копії (forwarding)
        for(int i = 0; i < count; i++)
        {
            byte* src = p.Addr(i);
            byte* nw = dst + (long)i * Size;
            Buffer.MemoryCopy(src, nw, Size, Size);
            *(ulong*)src = (ulong)nw;
        }
        // 2. Прохід усієї купи: невідомо, хто посилається на перенесені об'єкти, тож перевіряємо кожне поле
        static void Fix(ulong* field, byte* lo, byte* hi)
        {
            byte* t = (byte*)*field;
            if(t >= lo && t < hi) *field = *(ulong*)t;
        }
        Fix(rootSlot, lo, hi);
        for(int i = count; i < p.N; i++)
        {
            byte* o = p.Addr(i);
            Fix((ulong*)(o + L), lo, hi);
            Fix((ulong*)(o + R), lo, hi);
        }
        for(int i = 0; i < count; i++)
        {
            byte* o = dst + (long)i * Size;
            Fix((ulong*)(o + L), lo, hi);
            Fix((ulong*)(o + R), lo, hi);
        }
    }

    static void EvacBackPtr(Pool p, byte* dst, int count)
    {
        for(int i = 0; i < count; i++)
        {
            byte* src = p.Addr(i);
            byte* nw = dst + (long)i * Size;
            Buffer.MemoryCopy(src, nw, Size, Size);
            // 1. Оновити єдиного власника
            *(ulong*)*(ulong*)(nw + OwnerOff) = (ulong)nw;
            // 2. Діти тепер належать полям нової копії
            byte* l = (byte*)*(ulong*)(nw + L);
            byte* r = (byte*)*(ulong*)(nw + R);
            if(l != null) *(ulong*)(l + OwnerOff) = (ulong)(nw + L);
            if(r != null) *(ulong*)(r + OwnerOff) = (ulong)(nw + R);
        }
    }

    // Протокол HandleGC над одним словом handle: RSFlag → (очікування epoch, один раз на регіон, тут не моделюється)
    // → GCLocked → очікування UsageCount == 0 → копія → нова адреса з чистими прапорцями
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void MoveUnderProtocol(ulong* handle, byte* src, byte* nw)
    {
        ulong v;
        do { v = Volatile.Read(ref *handle); }
        while(Interlocked.CompareExchange(ref *handle, v | Layout.RSFlag, v) != v);
        do { v = Volatile.Read(ref *handle); }
        while(Interlocked.CompareExchange(ref *handle, v | Layout.GCLockedFlag, v) != v);
        while((Volatile.Read(ref *handle) & Layout.UsageMask) != 0) Thread.SpinWait(1);
        Buffer.MemoryCopy(src, nw, Size, Size);
        Volatile.Write(ref *handle, (ulong)nw);
    }

    static void EvacHandle(Pool p, byte* dst, int count)
    {
        for(int i = 0; i < count; i++)
        {
            // handle i = об'єкт i (видавалися в порядку алокації)
            MoveUnderProtocol(p.Table + i, p.Addr(i), dst + (long)i * Size);
        }
    }

    static void EvacInline(Pool p, byte* dst, int count)
    {
        for(int i = 0; i < count; i++)
        {
            byte* src = p.Addr(i);
            byte* nw = dst + (long)i * Size;
            ulong* slot = (ulong*)*(ulong*)(src + OwnerOff);      // handle лежить у полі власника
            MoveUnderProtocol(slot, src, nw);
            // Діти тепер належать полям нової копії
            ulong l = *(ulong*)(nw + L) & Layout.AddressMask;
            ulong r = *(ulong*)(nw + R) & Layout.AddressMask;
            if(l != 0) *(ulong*)((byte*)l + OwnerOff) = (ulong)(nw + L);
            if(r != 0) *(ulong*)((byte*)r + OwnerOff) = (ulong)(nw + R);
        }
    }

    // ================= Побудова і перевірка =================

    enum Mode { Direct, BackPtr, Handle, Inline }

    static bool HasOwner(Mode m) => m == Mode.BackPtr || m == Mode.Inline;

    static ulong Ref(Pool p, int i, Mode m) => m == Mode.Handle ? (ulong)i : (ulong)p.Addr(i);
    static ulong Null(Mode m) => m == Mode.Handle ? Layout.NullHandle : 0UL;

    static byte* Deref(Pool p, ulong r, Mode m) => m switch
    {
        Mode.Handle => (byte*)p.Table[r & p.Mask],
        Mode.Inline => (byte*)(r & Layout.AddressMask),
        _ => (byte*)r,
    };

    static ulong* BuildLists(Pool p, Mode m, int seed)
    {
        ulong* heads = (ulong*)NativeMemory.Alloc(Lists * 8);
        for(int i = 0; i < Lists; i++) heads[i] = Null(m);
        var rnd = new Random(seed);
        for(int i = 0; i < p.N; i++)
        {
            int b = rnd.Next(Lists);
            byte* x = p.Addr(i);
            ulong old = heads[b];
            *(ulong*)(x + L) = old;
            if(HasOwner(m) && old != 0) *(ulong*)((byte*)old + OwnerOff) = (ulong)(x + L);
            heads[b] = Ref(p, i, m);
            if(HasOwner(m)) *(ulong*)(x + OwnerOff) = (ulong)(heads + b);
        }
        return heads;
    }

    static long ListsChecksum(Pool p, ulong* heads, Mode m, out bool ownersOk)
    {
        long sum = 0;
        ownersOk = true;
        for(int b = 0; b < Lists; b++)
        {
            ulong* slot = heads + b;
            long pos = 0;
            for(ulong r = *slot; r != Null(m); )
            {
                byte* x = Deref(p, r, m);
                sum += *(long*)(x + V) * (b + 1) + pos++;
                if(HasOwner(m) && *(ulong*)(x + OwnerOff) != (ulong)slot) ownersOk = false;
                slot = (ulong*)(x + L);
                r = *slot;
            }
        }
        return sum;
    }

    // Дерево: вузол perm[i] володіє perm[2i+1] (Left) і perm[2i+2] (Right)
    static void BuildTree(Pool p, int[] perm, ulong* rootSlot, bool backPtr)
    {
        int n = perm.Length;
        *rootSlot = (ulong)p.Addr(perm[0]);
        if(backPtr) *(ulong*)(p.Addr(perm[0]) + OwnerOff) = (ulong)rootSlot;
        for(int i = 0; i < n; i++)
        {
            byte* x = p.Addr(perm[i]);
            long li = 2L * i + 1, ri = 2L * i + 2;
            *(ulong*)(x + L) = li < n ? (ulong)p.Addr(perm[li]) : 0;
            *(ulong*)(x + R) = ri < n ? (ulong)p.Addr(perm[ri]) : 0;
            if(backPtr)
            {
                if(li < n) *(ulong*)(p.Addr(perm[li]) + OwnerOff) = (ulong)(x + L);
                if(ri < n) *(ulong*)(p.Addr(perm[ri]) + OwnerOff) = (ulong)(x + R);
            }
            if(!backPtr) *(uint*)(x + 12) = (uint)perm[i];   // для Handle: індекс handle у заголовку (у BackPtr тут owner)
        }
    }

    static void ResetPool(Pool p, long[] values)
    {
        for(int i = 0; i < p.N; i++)
        {
            byte* x = p.Addr(i);
            *(ulong*)x = (1UL << 63) | 0x1000;
            *(ulong*)(x + OwnerOff) = 0;
            *(long*)(x + V) = values[i];
            *(ulong*)(x + L) = 0;
            *(ulong*)(x + R) = 0;
            p.Table[i] = (ulong)x;
        }
    }

    static long TreeChecksum(ulong* rootSlot, bool viaHandles, Pool p, bool checkOwners, out bool ownersOk)
    {
        ownersOk = true;
        long sum = 0;
        var stack = new Stack<(nint obj, nint slot)>();
        byte* root = (byte*)*rootSlot;
        stack.Push(((nint)root, (nint)rootSlot));
        while(stack.Count > 0)
        {
            var (o, s) = stack.Pop();
            byte* x = (byte*)o;
            if(viaHandles) x = (byte*)p.Table[*(uint*)(x + 12)];   // для Handle беремо актуальну адресу з таблиці
            sum += *(long*)(x + V);
            if(checkOwners && *(ulong*)(x + OwnerOff) != (ulong)s) ownersOk = false;
            ulong l = *(ulong*)(x + L), r = *(ulong*)(x + R);
            if(viaHandles)
            {
                // у Handle-варіанті поля містять старі адреси; дітей знаходимо через їхні handle
                if(l != 0) stack.Push(((nint)l, (nint)(x + L)));
                if(r != 0) stack.Push(((nint)r, (nint)(x + R)));
            }
            else
            {
                if(l != 0) stack.Push(((nint)l, (nint)(x + L)));
                if(r != 0) stack.Push(((nint)r, (nint)(x + R)));
            }
        }
        return sum;
    }

    // ================= Вимірювання =================

    static int Runs = 5;

    static double Time(Action setup, Action run, Action teardown, long ops)
    {
        double[] samples = new double[Runs];
        setup(); run(); teardown();                       // прогрів
        var sw = new Stopwatch();
        for(int i = 0; i < Runs; i++)
        {
            setup();
            sw.Restart();
            run();
            sw.Stop();
            teardown();
            samples[i] = sw.Elapsed.TotalNanoseconds / ops;
        }
        Array.Sort(samples);
        return samples[Runs / 2];
    }

    record ORow(string Name, double Direct, double BackPtr, double Handle, double Inline, string Unit);

    public static void RunSize(int n, bool check, Func<string, bool> on)
    {
        var rnd = new Random(5);
        long[] values = new long[n];
        for(int i = 0; i < n; i++) values[i] = rnd.Next();
        using var p = new Pool(n, values);
        byte* rs = p.RegionState;
        byte* hb = p.Base;
        var rows = new List<ORow>();

        int[] shuffled = new int[n];
        for(int i = 0; i < n; i++) shuffled[i] = i;
        for(int i = n - 1; i > 0; i--) { int j = rnd.Next(i + 1); (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]); }

        Console.WriteLine();
        Console.WriteLine($"=== Володіння і переміщення: {n:N0} об'єктів ({(double)n * Size / (1 << 20):F1} МБ) ===");

        // ---------- Move ----------
        if(on("move"))
        {
            int ops = Math.Max(n, 1 << 20);
            int[] from = new int[ops], to = new int[ops];
            for(int k = 0; k < ops; k++) { from[k] = rnd.Next(Lists); to[k] = rnd.Next(Lists); }
            double[] res = new double[4];
            foreach(Mode m in Enum.GetValues<Mode>())
            {
                ulong* heads = null;
                long moved = 0;
                res[(int)m] = Time(
                    () => { ResetPool(p, values); heads = BuildLists(p, m, 9); },
                    () =>
                    {
                        moved = m switch
                        {
                            Mode.Direct => MoveDirect(heads, from, to),
                            Mode.BackPtr => MoveBackPtr(rs, hb, heads, from, to),
                            Mode.Inline => MoveInline(rs, hb, heads, from, to),
                            _ => MoveHandle(p.Table, p.Mask, heads, from, to),
                        };
                    },
                    () =>
                    {
                        if(check)
                        {
                            Checks.Add(ListsChecksum(p, heads, m, out bool ok));
                            if(!ok) Console.WriteLine("!!! Move/BackPtr: порушено інваріант owner");
                        }
                        Sink += moved;
                        NativeMemory.Free(heads);
                    },
                    ops);
            }
            rows.Add(new ORow("Move", res[0], res[1], res[2], res[3], "нс/перенесення"));
        }

        // ---------- Vec ----------
        if(on("vec"))
        {
            double[] res = new double[4];
            foreach(Mode m in Enum.GetValues<Mode>())
            {
                Vec v = default;
                res[(int)m] = Time(
                    () => { v = default; },
                    () =>
                    {
                        for(int k = 0; k < n; k++)
                        {
                            int i = shuffled[k];
                            if(HasOwner(m)) VecPushBackPtr(rs, hb, ref v, p.Addr(i));   // для Inline слово handle = адреса з нульовими прапорцями
                            else VecPushDirect(ref v, Ref(p, i, m));
                        }
                    },
                    () =>
                    {
                        if(check)
                        {
                            long s = 0;
                            bool ok = true;
                            for(int k = 0; k < v.Length; k++)
                            {
                                byte* x = Deref(p, v.Data[k], m);
                                s += *(long*)(x + V) * (k % 7 + 1);
                                if(HasOwner(m) && *(ulong*)(x + OwnerOff) != (ulong)(v.Data + k)) ok = false;
                            }
                            Checks.Add(s);
                            if(!ok) Console.WriteLine("!!! Vec/BackPtr: порушено інваріант owner");
                        }
                        VecFree(ref v);
                    },
                    n);
            }
            rows.Add(new ORow("Vec push", res[0], res[1], res[2], res[3], "нс/елемент"));
        }

        // ---------- Sort ----------
        if(on("sort"))
        {
            double[] res = new double[4];
            ulong* a = (ulong*)NativeMemory.Alloc((nuint)n * 8);
            foreach(Mode m in Enum.GetValues<Mode>())
            {
                res[(int)m] = Time(
                    () =>
                    {
                        for(int k = 0; k < n; k++)
                        {
                            a[k] = Ref(p, shuffled[k], m);
                            if(HasOwner(m)) *(ulong*)(p.Addr(shuffled[k]) + OwnerOff) = (ulong)(a + k);
                        }
                    },
                    () =>
                    {
                        if(m == Mode.Direct) SortDirect(a, 0, n - 1);
                        else if(m == Mode.BackPtr) SortBackPtr(rs, hb, a, 0, n - 1);
                        else if(m == Mode.Inline) SortInline(rs, hb, a, 0, n - 1);
                        else SortHandle(p.Table, p.Mask, a, 0, n - 1);
                    },
                    () =>
                    {
                        if(check)
                        {
                            long s = 0;
                            bool ok = true;
                            long prev = long.MinValue;
                            for(int k = 0; k < n; k++)
                            {
                                byte* x = Deref(p, a[k], m);
                                long v = *(long*)(x + V);
                                if(v < prev) ok = false;
                                prev = v;
                                s += v * (k % 7 + 1);
                                if(HasOwner(m) && *(ulong*)(x + OwnerOff) != (ulong)(a + k)) ok = false;
                            }
                            Checks.Add(s);
                            if(!ok) Console.WriteLine($"!!! Sort/{m}: результат невпорядкований або порушено owner");
                        }
                    },
                    n);
            }
            NativeMemory.Free(a);
            rows.Add(new ORow("Sort", res[0], res[1], res[2], res[3], "нс/елемент"));
        }

        // ---------- Evac ----------
        if(on("evac"))
        {
            int count = n / 8;
            byte* dst = (byte*)NativeMemory.AlignedAlloc((nuint)count * Size, 64);
            ulong* rootSlot = (ulong*)NativeMemory.Alloc(8);
            double[] res = new double[4];
            foreach(Mode m in Enum.GetValues<Mode>())
            {
                res[(int)m] = Time(
                    () => { ResetPool(p, values); BuildTree(p, shuffled, rootSlot, HasOwner(m)); },
                    () =>
                    {
                        if(m == Mode.Direct) EvacClassic(p, dst, count, rootSlot);
                        else if(m == Mode.BackPtr) EvacBackPtr(p, dst, count);
                        else if(m == Mode.Inline) EvacInline(p, dst, count);
                        else EvacHandle(p, dst, count);
                    },
                    () =>
                    {
                        if(check)
                        {
                            Checks.Add(TreeChecksum(rootSlot, m == Mode.Handle, p, HasOwner(m), out bool ok));
                            if(!ok) Console.WriteLine("!!! Evac/BackPtr: порушено інваріант owner");
                        }
                    },
                    count);
            }
            NativeMemory.AlignedFree(dst);
            NativeMemory.Free(rootSlot);
            rows.Add(new ORow("Evac 1/8", res[0], res[1], res[2], res[3], "нс/перенесений об'єкт"));
        }

        Console.WriteLine($"{"Сценарій",-11}{"Direct",9}{"BackPtr",9}{"Inline",9}{"Handle",9}{"BackPtr/D",10}{"Inline/D",10}{"Handle/D",10}  одиниця");
        foreach(var r in rows)
        {
            Console.WriteLine($"{r.Name,-11}{r.Direct,9:F2}{r.BackPtr,9:F2}{r.Inline,9:F2}{r.Handle,9:F2}{(r.BackPtr / r.Direct).ToString("F2") + "x",10}{(r.Inline / r.Direct).ToString("F2") + "x",10}{(r.Handle / r.Direct).ToString("F2") + "x",10}  {r.Unit}");
        }
        Console.WriteLine("(Evac 1/8: Direct = класичне компактування з проходом усієї купи; BackPtr без протоколу синхронізації;");
        Console.WriteLine(" Inline і Handle — з протоколом HandleGC: CAS RSFlag, CAS GCLocked, перевірка UsageCount)");
    }
}
