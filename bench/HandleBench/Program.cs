// HandleBench: ціна доступу через handle (у стилі HandleGC) порівняно з прямими вказівниками
//
// Варіанти доступу:
//   Direct        – посилання зберігають сиру адресу об'єкта
//   Handle        – посилання зберігають індекс handle; КОЖНЕ звернення до поля читає handle заново
//                   (так мусить робити компілятор, який нічого не знає про safepoint'и)
//   HandleCached  – handle читається один раз на об'єкт, далі використовується адреса
//                   (так може робити компілятор, якщо позика не переживає safepoint)
//   Managed       – звичайні класи .NET як орієнтир
//
// Сценарії:
//   List/seq      – обхід списку, вузли пов'язані в порядку алокації (найкраща локальність)
//   List/shuffled – обхід списку, вузли пов'язані у випадковому порядку (pointer chasing)
//   Tree          – обхід у глибину бінарного дерева з випадковим розташуванням вузлів (3 поля на вузол)
//   Random        – випадковий доступ до одного поля об'єкта (кешувати адресу нема чого)
//
// Запуск: dotnet run -c Release              (розміри 16K, 1M, 16M об'єктів)
//         dotnet run -c Release -- --quick   (16K, 1M)
//         dotnet run -c Release -- --sizes 16384,4194304
//         dotnet run -c Release -- --only move,vec,sort,evac   (лише сценарії з Ownership.cs)
//         dotnet run -c Release -- --check                     (перевірка коректності замість вимірювань)

using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

unsafe static class Layout
{
    // Об'єкт: [ObjectHeader 16 Б: Alive|Type (8), Length (4), HandleIndex (4)] [Value 8] [Left 8] [Right 8]
    public const int NodeSize = 40;
    public const int ValueOff = 16;
    public const int LeftOff = 24;
    public const int RightOff = 32;

    // Формат handle як у HandleGC: [RSFlag | GCLocked | UsageCount | Address (47 біт)]
    public const ulong AddressMask = (1UL << 47) - 1;
    public const ulong RSFlag = 1UL << 63;
    public const ulong NullHandle = ulong.MaxValue;
    public const ulong GCLockedFlag = 1UL << 62;
    public const ulong UsageMask = ((1UL << 15) - 1) << 47;

    // InlineHandle: слово handle лежить прямо в полі-власнику; позика = адреса цього поля
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Unwrap(ulong* slot)
    {
        ulong value = Volatile.Read(ref *slot);
        if((value & RSFlag) != 0)
        {
            return UnwrapSlow(slot);
        }
        return (byte*)(value & AddressMask);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static byte* UnwrapSlow(ulong* slot)
    {
        ulong value;
        while(((value = Volatile.Read(ref *slot)) & RSFlag) != 0)
        {
            Thread.SpinWait(1);
        }
        return (byte*)(value & AddressMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Resolve(ulong* table, ulong mask, ulong handle)
    {
        // Маскування індексу (захист від Spectre v1) + volatile-читання, бо GC може змінити handle
        ulong value = Volatile.Read(ref table[handle & mask]);
        if((value & RSFlag) != 0)
        {
            return ResolveSlow(table, mask, handle);
        }
        return (byte*)(value & AddressMask);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static byte* ResolveSlow(ulong* table, ulong mask, ulong handle)
    {
        // У бенчмарку GC не працює, тож сюди ніколи не потрапляємо; гілка лише відтворює реальний fast path
        ulong value;
        while(((value = Volatile.Read(ref table[handle & mask])) & RSFlag) != 0)
        {
            Thread.SpinWait(1);
        }
        return (byte*)(value & AddressMask);
    }
}

sealed class MNode
{
    public long Value;
    public MNode? Left;
    public MNode? Right;
}

unsafe sealed class World : IDisposable
{
    public readonly int N;
    public readonly byte* Heap;
    public readonly ulong* Table;
    public readonly ulong Mask;

    public World(int n)
    {
        N = n;
        Heap = (byte*)NativeMemory.AlignedAlloc((nuint)n * Layout.NodeSize, 64);
        ulong capacity = BitOperations.RoundUpToPowerOf2((ulong)n);
        Mask = capacity - 1;
        Table = (ulong*)NativeMemory.AlignedAlloc((nuint)(capacity * 8), 64);
        NativeMemory.Clear(Table, (nuint)(capacity * 8));

        // Handle виділяються в порядку алокації об'єктів, як з chunk'а потоку в HandleGC
        for(int i = 0; i < n; i++)
        {
            byte* p = Addr(i);
            *(ulong*)p = (1UL << 63) | 0x1000;          // Alive + умовна адреса типу
            *(uint*)(p + 8) = Layout.NodeSize;
            *(uint*)(p + 12) = (uint)i;
            *(long*)(p + Layout.ValueOff) = i;
            Table[i] = (ulong)p;
        }
    }

    public byte* Addr(int i) => Heap + (long)i * Layout.NodeSize;

    public void Dispose()
    {
        NativeMemory.AlignedFree(Heap);
        NativeMemory.AlignedFree(Table);
    }
}

static unsafe class Bench
{
    public static long Sink;

    // ---------- Список ----------

    static long ListDirect(byte* head)
    {
        long sum = 0;
        for(byte* p = head; p != null; p = *(byte**)(p + Layout.LeftOff))
        {
            sum += *(long*)(p + Layout.ValueOff);
        }
        return sum;
    }

    static long ListHandle(ulong* table, ulong mask, ulong head)
    {
        long sum = 0;
        ulong h = head;
        while(h != Layout.NullHandle)
        {
            sum += *(long*)(Layout.Resolve(table, mask, h) + Layout.ValueOff);
            h = *(ulong*)(Layout.Resolve(table, mask, h) + Layout.LeftOff);
        }
        return sum;
    }

    static long ListHandleCached(ulong* table, ulong mask, ulong head)
    {
        long sum = 0;
        ulong h = head;
        while(h != Layout.NullHandle)
        {
            byte* p = Layout.Resolve(table, mask, h);
            sum += *(long*)(p + Layout.ValueOff);
            h = *(ulong*)(p + Layout.LeftOff);
        }
        return sum;
    }

    static long ListManaged(MNode? head)
    {
        long sum = 0;
        for(MNode? p = head; p != null; p = p.Left)
        {
            sum += p.Value;
        }
        return sum;
    }

    // ---------- Дерево (обхід у глибину) ----------

    static long TreeDirect(byte* root)
    {
        byte** stack = stackalloc byte*[128];
        int sp = 0;
        long sum = 0;
        stack[sp++] = root;
        while(sp > 0)
        {
            byte* p = stack[--sp];
            sum += *(long*)(p + Layout.ValueOff);
            byte* l = *(byte**)(p + Layout.LeftOff);
            byte* r = *(byte**)(p + Layout.RightOff);
            if(r != null) stack[sp++] = r;
            if(l != null) stack[sp++] = l;
        }
        return sum;
    }

    static long TreeHandle(ulong* table, ulong mask, ulong root)
    {
        ulong* stack = stackalloc ulong[128];
        int sp = 0;
        long sum = 0;
        stack[sp++] = root;
        while(sp > 0)
        {
            ulong h = stack[--sp];
            sum += *(long*)(Layout.Resolve(table, mask, h) + Layout.ValueOff);
            ulong l = *(ulong*)(Layout.Resolve(table, mask, h) + Layout.LeftOff);
            ulong r = *(ulong*)(Layout.Resolve(table, mask, h) + Layout.RightOff);
            if(r != Layout.NullHandle) stack[sp++] = r;
            if(l != Layout.NullHandle) stack[sp++] = l;
        }
        return sum;
    }

    static long TreeHandleCached(ulong* table, ulong mask, ulong root)
    {
        ulong* stack = stackalloc ulong[128];
        int sp = 0;
        long sum = 0;
        stack[sp++] = root;
        while(sp > 0)
        {
            byte* p = Layout.Resolve(table, mask, stack[--sp]);
            sum += *(long*)(p + Layout.ValueOff);
            ulong l = *(ulong*)(p + Layout.LeftOff);
            ulong r = *(ulong*)(p + Layout.RightOff);
            if(r != Layout.NullHandle) stack[sp++] = r;
            if(l != Layout.NullHandle) stack[sp++] = l;
        }
        return sum;
    }

    static long TreeManaged(MNode root)
    {
        MNode?[] stack = new MNode?[128];
        int sp = 0;
        long sum = 0;
        stack[sp++] = root;
        while(sp > 0)
        {
            MNode p = stack[--sp]!;
            sum += p.Value;
            if(p.Right != null) stack[sp++] = p.Right;
            if(p.Left != null) stack[sp++] = p.Left;
        }
        return sum;
    }

    // ---------- Випадковий доступ ----------

    static long RandomDirect(ulong[] roots, int[] order)
    {
        long sum = 0;
        for(int k = 0; k < order.Length; k++)
        {
            sum += *(long*)((byte*)roots[order[k]] + Layout.ValueOff);
        }
        return sum;
    }

    static long RandomHandle(ulong* table, ulong mask, ulong[] roots, int[] order)
    {
        long sum = 0;
        for(int k = 0; k < order.Length; k++)
        {
            sum += *(long*)(Layout.Resolve(table, mask, roots[order[k]]) + Layout.ValueOff);
        }
        return sum;
    }

    static long RandomManaged(MNode[] roots, int[] order)
    {
        long sum = 0;
        for(int k = 0; k < order.Length; k++)
        {
            sum += roots[order[k]].Value;
        }
        return sum;
    }


    // ---------- Дерево з обчисленням на кожному вузлі ----------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static long Work(long v)
    {
        // ~100 тактів «корисної роботи» на вузол (xorshift), не залежить від пам'яті
        ulong x = (ulong)v | 1;
        for(int i = 0; i < 16; i++)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
        }
        return (long)(x & 0xFFFF);
    }

    static long TreeWorkDirect(byte* root)
    {
        byte** stack = stackalloc byte*[128];
        int sp = 0;
        long sum = 0;
        stack[sp++] = root;
        while(sp > 0)
        {
            byte* p = stack[--sp];
            sum += Work(*(long*)(p + Layout.ValueOff));
            byte* l = *(byte**)(p + Layout.LeftOff);
            byte* r = *(byte**)(p + Layout.RightOff);
            if(r != null) stack[sp++] = r;
            if(l != null) stack[sp++] = l;
        }
        return sum;
    }

    static long TreeWorkHandle(ulong* table, ulong mask, ulong root)
    {
        ulong* stack = stackalloc ulong[128];
        int sp = 0;
        long sum = 0;
        stack[sp++] = root;
        while(sp > 0)
        {
            ulong h = stack[--sp];
            sum += Work(*(long*)(Layout.Resolve(table, mask, h) + Layout.ValueOff));
            ulong l = *(ulong*)(Layout.Resolve(table, mask, h) + Layout.LeftOff);
            ulong r = *(ulong*)(Layout.Resolve(table, mask, h) + Layout.RightOff);
            if(r != Layout.NullHandle) stack[sp++] = r;
            if(l != Layout.NullHandle) stack[sp++] = l;
        }
        return sum;
    }

    static long TreeWorkHandleCached(ulong* table, ulong mask, ulong root)
    {
        ulong* stack = stackalloc ulong[128];
        int sp = 0;
        long sum = 0;
        stack[sp++] = root;
        while(sp > 0)
        {
            byte* p = Layout.Resolve(table, mask, stack[--sp]);
            sum += Work(*(long*)(p + Layout.ValueOff));
            ulong l = *(ulong*)(p + Layout.LeftOff);
            ulong r = *(ulong*)(p + Layout.RightOff);
            if(r != Layout.NullHandle) stack[sp++] = r;
            if(l != Layout.NullHandle) stack[sp++] = l;
        }
        return sum;
    }

    static long TreeWorkManaged(MNode root)
    {
        MNode?[] stack = new MNode?[128];
        int sp = 0;
        long sum = 0;
        stack[sp++] = root;
        while(sp > 0)
        {
            MNode p = stack[--sp]!;
            sum += Work(p.Value);
            if(p.Right != null) stack[sp++] = p.Right;
            if(p.Left != null) stack[sp++] = p.Left;
        }
        return sum;
    }

    // ---------- Хеш-таблиця з рядковими ключами ----------
    //
    // Рядок:   [ObjectHeader 16][Length 4][pad 4][24 символи-байти]       = 48 Б
    // Запис:   [ObjectHeader 16][Value 8][Key ref 8][Next ref 8]           = 40 Б (Left = Key, Right = Next)
    // Бакети:  [ObjectHeader 16][refs...]
    // Пошук:   хеш ключа (FNV-1a по 24 символах) → бакет → прохід ланцюжка з порівнянням ключів

    public const int KeyLen = 24;
    public const int StrData = 24;
    public const int StrSize = StrData + KeyLen;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Fnv(byte* data)
    {
        ulong h = 14695981039346656037UL;
        for(int i = 0; i < KeyLen; i++)
        {
            h = (h ^ data[i]) * 1099511628211UL;
        }
        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Fnv(string s)
    {
        ulong h = 14695981039346656037UL;
        for(int i = 0; i < s.Length; i++)
        {
            h = (h ^ s[i]) * 1099511628211UL;
        }
        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool KeyEq(byte* a, byte* b)
        => *(ulong*)a == *(ulong*)b && *(ulong*)(a + 8) == *(ulong*)(b + 8) && *(ulong*)(a + 16) == *(ulong*)(b + 16);

    static long HashDirect(byte* bucketsObj, ulong bmask, ulong[] queries)
    {
        long sum = 0;
        ulong* buckets = (ulong*)(bucketsObj + 16);
        for(int i = 0; i < queries.Length; i++)
        {
            byte* key = (byte*)queries[i];
            ulong h = Fnv(key + StrData);
            byte* e = (byte*)buckets[h & bmask];
            while(e != null)
            {
                byte* k = *(byte**)(e + Layout.LeftOff);
                if(KeyEq(k + StrData, key + StrData))
                {
                    sum += *(long*)(e + Layout.ValueOff);
                    break;
                }
                e = *(byte**)(e + Layout.RightOff);
            }
        }
        return sum;
    }

    static long HashHandle(ulong* table, ulong mask, ulong bucketsH, ulong bmask, ulong[] queries)
    {
        long sum = 0;
        for(int i = 0; i < queries.Length; i++)
        {
            ulong q = queries[i];
            ulong h = Fnv(Layout.Resolve(table, mask, q) + StrData);
            ulong e = *(ulong*)(Layout.Resolve(table, mask, bucketsH) + 16 + (long)(h & bmask) * 8);
            while(e != Layout.NullHandle)
            {
                ulong k = *(ulong*)(Layout.Resolve(table, mask, e) + Layout.LeftOff);
                if(KeyEq(Layout.Resolve(table, mask, k) + StrData, Layout.Resolve(table, mask, q) + StrData))
                {
                    sum += *(long*)(Layout.Resolve(table, mask, e) + Layout.ValueOff);
                    break;
                }
                e = *(ulong*)(Layout.Resolve(table, mask, e) + Layout.RightOff);
            }
        }
        return sum;
    }

    static long HashHandleCached(ulong* table, ulong mask, ulong bucketsH, ulong bmask, ulong[] queries)
    {
        long sum = 0;
        for(int i = 0; i < queries.Length; i++)
        {
            // Між пошуками може бути safepoint, тому адреси оновлюємо на кожній ітерації зовнішнього циклу
            ulong* buckets = (ulong*)(Layout.Resolve(table, mask, bucketsH) + 16);
            byte* key = Layout.Resolve(table, mask, queries[i]);
            ulong h = Fnv(key + StrData);
            ulong e = buckets[h & bmask];
            while(e != Layout.NullHandle)
            {
                byte* ep = Layout.Resolve(table, mask, e);
                byte* kp = Layout.Resolve(table, mask, *(ulong*)(ep + Layout.LeftOff));
                if(KeyEq(kp + StrData, key + StrData))
                {
                    sum += *(long*)(ep + Layout.ValueOff);
                    break;
                }
                e = *(ulong*)(ep + Layout.RightOff);
            }
        }
        return sum;
    }

    sealed class MEntry
    {
        public string Key = "";
        public long Value;
        public MEntry? Next;
    }

    static long HashManaged(MEntry?[] buckets, ulong bmask, string[] queries)
    {
        long sum = 0;
        for(int i = 0; i < queries.Length; i++)
        {
            string key = queries[i];
            ulong h = Fnv(key);
            MEntry? e = buckets[h & bmask];
            while(e != null)
            {
                if(string.Equals(e.Key, key))
                {
                    sum += e.Value;
                    break;
                }
                e = e.Next;
            }
        }
        return sum;
    }

    // Проста арена: об'єкти змінного розміру, handle видаються в порядку алокації
    sealed class Arena : IDisposable
    {
        public readonly byte* Base;
        public readonly ulong* Table;
        public readonly ulong Mask;
        long used;
        int count;

        public Arena(long bytes, int objects)
        {
            Base = (byte*)NativeMemory.AlignedAlloc((nuint)bytes, 64);
            NativeMemory.Clear(Base, (nuint)bytes);
            ulong capacity = BitOperations.RoundUpToPowerOf2((ulong)objects);
            Mask = capacity - 1;
            Table = (ulong*)NativeMemory.AlignedAlloc((nuint)(capacity * 8), 64);
            NativeMemory.Clear(Table, (nuint)(capacity * 8));
        }

        public int Alloc(int size)
        {
            byte* p = Base + used;
            used += (size + 7) & ~7;
            *(ulong*)p = (1UL << 63) | 0x2000;
            *(uint*)(p + 8) = (uint)size;
            *(uint*)(p + 12) = (uint)count;
            Table[count] = (ulong)p;
            return count++;
        }

        public byte* Addr(int handle) => (byte*)Table[handle];

        // Зворотний вказівник у заголовку дає handle об'єкта за його адресою
        public ulong HandleOf(ulong address) => address == 0 ? Layout.NullHandle : *(uint*)((byte*)address + 12);

        public void Dispose()
        {
            NativeMemory.AlignedFree(Base);
            NativeMemory.AlignedFree(Table);
        }
    }


    // ---------- InlineHandle: читання ----------
    // Структури ті самі, що для Direct: слово handle з нульовими прапорцями чисельно дорівнює адресі.
    // Різниця лише в коді доступу: читання слота → перевірка RSFlag → маска адреси.
    // Між ітераціями циклів є safepoint, тому сирі адреси через ітерації не переносимо: на стеку лежать позики (адреси слотів).

    static long ListInline(ulong* headSlot)
    {
        long sum = 0;
        ulong* slot = headSlot;
        while(*slot != 0)
        {
            byte* p = Layout.Unwrap(slot);
            sum += *(long*)(p + Layout.ValueOff);
            slot = (ulong*)(p + Layout.LeftOff);
        }
        return sum;
    }

    static long TreeInline(ulong* rootSlot)
    {
        ulong** stack = stackalloc ulong*[128];
        int sp = 0;
        long sum = 0;
        stack[sp++] = rootSlot;
        while(sp > 0)
        {
            byte* p = Layout.Unwrap(stack[--sp]);
            sum += *(long*)(p + Layout.ValueOff);
            ulong* l = (ulong*)(p + Layout.LeftOff);
            ulong* r = (ulong*)(p + Layout.RightOff);
            if(*r != 0) stack[sp++] = r;
            if(*l != 0) stack[sp++] = l;
        }
        return sum;
    }

    static long TreeWorkInline(ulong* rootSlot)
    {
        ulong** stack = stackalloc ulong*[128];
        int sp = 0;
        long sum = 0;
        stack[sp++] = rootSlot;
        while(sp > 0)
        {
            byte* p = Layout.Unwrap(stack[--sp]);
            sum += Work(*(long*)(p + Layout.ValueOff));
            ulong* l = (ulong*)(p + Layout.LeftOff);
            ulong* r = (ulong*)(p + Layout.RightOff);
            if(*r != 0) stack[sp++] = r;
            if(*l != 0) stack[sp++] = l;
        }
        return sum;
    }

    // Випадковий доступ через власників, що лежать у масиві (аналог масиву посилань у Direct)
    static long RandomInline(ulong* owners, int[] order)
    {
        long sum = 0;
        for(int k = 0; k < order.Length; k++)
        {
            sum += *(long*)(Layout.Unwrap(owners + order[k]) + Layout.ValueOff);
        }
        return sum;
    }

    // Випадковий доступ через позики: кожна позика вказує на слот у батьківському вузлі дерева (найгірший випадок)
    static long RandomBorrowInline(nint[] borrows, int[] order)
    {
        long sum = 0;
        for(int k = 0; k < order.Length; k++)
        {
            sum += *(long*)(Layout.Unwrap((ulong*)borrows[order[k]]) + Layout.ValueOff);
        }
        return sum;
    }

    static long HashInline(byte* bucketsObj, ulong bmask, ulong* queries, int count)
    {
        long sum = 0;
        ulong* buckets = (ulong*)(bucketsObj + 16);
        for(int i = 0; i < count; i++)
        {
            byte* key = Layout.Unwrap(queries + i);
            ulong h = Fnv(key + StrData);
            ulong* slot = buckets + (h & bmask);
            while(*slot != 0)
            {
                byte* e = Layout.Unwrap(slot);
                byte* k = Layout.Unwrap((ulong*)(e + Layout.LeftOff));
                if(KeyEq(k + StrData, key + StrData))
                {
                    sum += *(long*)(e + Layout.ValueOff);
                    break;
                }
                slot = (ulong*)(e + Layout.RightOff);
            }
        }
        return sum;
    }

    // ---------- Побудова структур ----------

    static void LinkListNative(World w, int[] perm, bool handles)
    {
        for(int k = 0; k < perm.Length; k++)
        {
            byte* p = w.Addr(perm[k]);
            bool last = k + 1 == perm.Length;
            *(ulong*)(p + Layout.LeftOff) = handles
                ? (last ? Layout.NullHandle : (ulong)perm[k + 1])
                : (last ? 0UL : (ulong)w.Addr(perm[k + 1]));
            *(ulong*)(p + Layout.RightOff) = handles ? Layout.NullHandle : 0UL;
        }
    }

    static void LinkTreeNative(World w, int[] perm, bool handles)
    {
        int n = perm.Length;
        for(int i = 0; i < n; i++)
        {
            byte* p = w.Addr(perm[i]);
            long li = 2L * i + 1, ri = 2L * i + 2;
            *(ulong*)(p + Layout.LeftOff) = li < n
                ? (handles ? (ulong)perm[li] : (ulong)w.Addr(perm[li]))
                : (handles ? Layout.NullHandle : 0UL);
            *(ulong*)(p + Layout.RightOff) = ri < n
                ? (handles ? (ulong)perm[ri] : (ulong)w.Addr(perm[ri]))
                : (handles ? Layout.NullHandle : 0UL);
        }
    }

    static void LinkListManaged(MNode[] nodes, int[] perm)
    {
        for(int k = 0; k < perm.Length; k++)
        {
            nodes[perm[k]].Left = k + 1 < perm.Length ? nodes[perm[k + 1]] : null;
            nodes[perm[k]].Right = null;
        }
    }

    static void LinkTreeManaged(MNode[] nodes, int[] perm)
    {
        int n = perm.Length;
        for(int i = 0; i < n; i++)
        {
            long li = 2L * i + 1, ri = 2L * i + 2;
            nodes[perm[i]].Left = li < n ? nodes[perm[li]] : null;
            nodes[perm[i]].Right = ri < n ? nodes[perm[ri]] : null;
        }
    }

    static int[] Permutation(int n, bool shuffle, int seed)
    {
        int[] perm = new int[n];
        for(int i = 0; i < n; i++) perm[i] = i;
        if(shuffle)
        {
            var rnd = new Random(seed);
            for(int i = n - 1; i > 0; i--)
            {
                int j = rnd.Next(i + 1);
                (perm[i], perm[j]) = (perm[j], perm[i]);
            }
        }
        return perm;
    }

    // ---------- Вимірювання ----------

    const long TargetVisits = 32_000_000;
    const int Runs = 5;

    public static bool CheckOnly;
    public static string[]? Only;

    static bool On(string key) => Only == null || Only.Contains(key, StringComparer.OrdinalIgnoreCase);
    public static List<long> Checks = new();

    static double Measure(Func<long> once, long visitsPerCall)
    {
        if(CheckOnly) { Checks.Add(once()); return 1; }
        int repeat = (int)Math.Max(1, TargetVisits / visitsPerCall);
        long Run()
        {
            long s = 0;
            for(int r = 0; r < repeat; r++) s += once();
            return s;
        }

        Sink += Run();                                   // прогрів
        double[] samples = new double[Runs];
        var sw = new Stopwatch();
        for(int i = 0; i < Runs; i++)
        {
            sw.Restart();
            Sink += Run();
            sw.Stop();
            samples[i] = sw.Elapsed.TotalNanoseconds / (visitsPerCall * (double)repeat);
        }
        Array.Sort(samples);
        return samples[Runs / 2];                        // медіана
    }

    record Row(string Workload, double Direct, double Inline, double Handle, double Cached, double Managed);

    public static void RunSize(int n)
    {
        Console.WriteLine();
        double mb = (double)n * Layout.NodeSize / (1 << 20);
        double tableMb = (double)BitOperations.RoundUpToPowerOf2((ulong)n) * 8 / (1 << 20);
        Console.WriteLine($"=== {n:N0} об'єктів (купа {mb:F1} МБ + HandleTable {tableMb:F1} МБ) ===");

        var rows = new List<Row>();
        using var w = new World(n);
        ulong m = w.Mask;

        var nodes = new MNode[n];
        for(int i = 0; i < n; i++) nodes[i] = new MNode { Value = i };
        GC.Collect(2, GCCollectionMode.Forced, true, true);

        int[] seq = Permutation(n, false, 0);
        int[] shuffled = Permutation(n, true, 42);

        foreach(var (name, perm) in new[] { ("List/seq", seq), ("List/shuffled", shuffled) })
        {
            if(!On("list")) break;
            nint head = (nint)w.Addr(perm[0]);
            ulong headH = (ulong)perm[0];
            LinkListNative(w, perm, handles: false);
            double d = Measure(() => ListDirect((byte*)head), n);
            ulong* headSlot = (ulong*)NativeMemory.Alloc(8);
            *headSlot = (ulong)head;
            nint hs = (nint)headSlot;
            double il = Measure(() => ListInline((ulong*)hs), n);
            NativeMemory.Free(headSlot);
            LinkListNative(w, perm, handles: true);
            double h = Measure(() => ListHandle(w.Table, m, headH), n);
            double c = Measure(() => ListHandleCached(w.Table, m, headH), n);
            LinkListManaged(nodes, perm);
            MNode mh = nodes[perm[0]];
            double mg = Measure(() => ListManaged(mh), n);
            rows.Add(new Row(name, d, il, h, c, mg));
        }

        if(On("tree"))
        {
            nint root = (nint)w.Addr(shuffled[0]);
            ulong rootH = (ulong)shuffled[0];
            LinkTreeNative(w, shuffled, handles: false);
            double d = Measure(() => TreeDirect((byte*)root), n);
            ulong* rootSlot = (ulong*)NativeMemory.Alloc(8);
            *rootSlot = (ulong)root;
            nint rsl = (nint)rootSlot;
            double il = Measure(() => TreeInline((ulong*)rsl), n);
            NativeMemory.Free(rootSlot);
            LinkTreeNative(w, shuffled, handles: true);
            double h = Measure(() => TreeHandle(w.Table, m, rootH), n);
            double c = Measure(() => TreeHandleCached(w.Table, m, rootH), n);
            LinkTreeManaged(nodes, shuffled);
            MNode mr = nodes[shuffled[0]];
            double mg = Measure(() => TreeManaged(mr), n);
            rows.Add(new Row("Tree", d, il, h, c, mg));
        }

        if(On("compute"))
        {
            nint root = (nint)w.Addr(shuffled[0]);
            ulong rootH = (ulong)shuffled[0];
            LinkTreeNative(w, shuffled, handles: false);
            double d = Measure(() => TreeWorkDirect((byte*)root), n);
            ulong* rootSlot = (ulong*)NativeMemory.Alloc(8);
            *rootSlot = (ulong)root;
            nint rsl = (nint)rootSlot;
            double il = Measure(() => TreeWorkInline((ulong*)rsl), n);
            NativeMemory.Free(rootSlot);
            LinkTreeNative(w, shuffled, handles: true);
            double h = Measure(() => TreeWorkHandle(w.Table, m, rootH), n);
            double c = Measure(() => TreeWorkHandleCached(w.Table, m, rootH), n);
            LinkTreeManaged(nodes, shuffled);
            MNode mr = nodes[shuffled[0]];
            double mg = Measure(() => TreeWorkManaged(mr), n);
            rows.Add(new Row("Tree+compute", d, il, h, c, mg));
        }

        if(On("random"))
        {
            var rnd = new Random(7);
            int[] order = new int[n];
            for(int k = 0; k < n; k++) order[k] = rnd.Next(n);
            ulong[] directRoots = new ulong[n];
            ulong[] handleRoots = new ulong[n];
            for(int i = 0; i < n; i++)
            {
                directRoots[i] = (ulong)w.Addr(i);
                handleRoots[i] = (ulong)i;
            }
            double d = Measure(() => RandomDirect(directRoots, order), n);
            double h = Measure(() => RandomHandle(w.Table, m, handleRoots, order), n);
            double mg = Measure(() => RandomManaged(nodes, order), n);

            // InlineHandle через власників у масиві
            ulong* owners = (ulong*)NativeMemory.Alloc((nuint)n * 8);
            for(int i = 0; i < n; i++) owners[i] = (ulong)w.Addr(i);
            nint ow = (nint)owners;
            double il = Measure(() => RandomInline((ulong*)ow, order), n);
            NativeMemory.Free(owners);

            // InlineHandle через позики на слоти в батьківських вузлах дерева
            LinkTreeNative(w, shuffled, handles: false);
            ulong* rootSlot = (ulong*)NativeMemory.Alloc(8);
            *rootSlot = (ulong)w.Addr(shuffled[0]);
            nint[] borrows = new nint[n];
            borrows[shuffled[0]] = (nint)rootSlot;
            for(int i = 0; i < n; i++)
            {
                long li = 2L * i + 1, ri = 2L * i + 2;
                if(li < n) borrows[shuffled[li]] = (nint)(w.Addr(shuffled[i]) + Layout.LeftOff);
                if(ri < n) borrows[shuffled[ri]] = (nint)(w.Addr(shuffled[i]) + Layout.RightOff);
            }
            double ib = Measure(() => RandomBorrowInline(borrows, order), n);
            NativeMemory.Free(rootSlot);

            rows.Add(new Row("Random", d, il, h, double.NaN, mg));
            rows.Add(new Row("Random/borrow", d, ib, h, double.NaN, mg));
        }

        if(On("hash"))
        {
            nodes = null!;                                   // звільняємо пам'ять під хеш-таблицю
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            rows.Add(RunHash(n));
        }

        Console.WriteLine($"{"Сценарій",-15}{"Direct",9}{"Inline",9}{"Handle",9}{"Cached",9}{"Managed",9}{"Inline/D",10}{"Handle/D",10}{"Cached/D",10}");
        foreach(var r in rows)
        {
            string cached = double.IsNaN(r.Cached) ? "—" : r.Cached.ToString("F2");
            string cachedRatio = double.IsNaN(r.Cached) ? "—" : (r.Cached / r.Direct).ToString("F2") + "x";
            Console.WriteLine($"{r.Workload,-15}{r.Direct,9:F2}{r.Inline,9:F2}{r.Handle,9:F2}{cached,9}{r.Managed,9:F2}{(r.Inline / r.Direct).ToString("F2") + "x",10}{(r.Handle / r.Direct).ToString("F2") + "x",10}{cachedRatio,10}");
        }
        Console.WriteLine("(Inline = handle у полі-власнику; Random/borrow: Inline читає через позику на слот у батьківському вузлі)");
        Console.WriteLine("(нс на відвіданий об'єкт, медіана з 5 прогонів)");

        GC.KeepAlive(nodes);
    }

    static Row RunHash(int n)
    {
        ulong bucketCount = BitOperations.RoundUpToPowerOf2((ulong)n);
        ulong bmask = bucketCount - 1;
        var rnd = new Random(11);

        // Ключі: 24 випадкові латинські літери
        byte[][] keys = new byte[n][];
        for(int i = 0; i < n; i++)
        {
            keys[i] = new byte[KeyLen];
            for(int j = 0; j < KeyLen; j++) keys[i][j] = (byte)('a' + rnd.Next(26));
        }
        int[] queryIdx = new int[n];
        for(int i = 0; i < n; i++) queryIdx[i] = rnd.Next(n);

        double d, il, h, c, mg;
        using(var a = new Arena(16 + (long)bucketCount * 8 + (long)n * (StrSize + Layout.NodeSize) + 64, 2 * n + 1))
        {
            // Спершу масив бакетів, потім по черзі «рядок → запис», як алокувала б програма
            int bucketsH = a.Alloc(16 + (int)(bucketCount * 8));
            ulong* buckets = (ulong*)(a.Addr(bucketsH) + 16);
            int[] strH = new int[n];
            int[] entH = new int[n];
            for(int i = 0; i < n; i++)
            {
                strH[i] = a.Alloc(StrSize);
                byte* sp = a.Addr(strH[i]);
                *(int*)(sp + 16) = KeyLen;
                fixed(byte* src = keys[i]) Buffer.MemoryCopy(src, sp + StrData, KeyLen, KeyLen);

                entH[i] = a.Alloc(Layout.NodeSize);
                byte* ep = a.Addr(entH[i]);
                ulong slot = Fnv(sp + StrData) & bmask;
                *(long*)(ep + Layout.ValueOff) = i;
                *(ulong*)(ep + Layout.LeftOff) = (ulong)sp;
                *(ulong*)(ep + Layout.RightOff) = buckets[slot];
                buckets[slot] = (ulong)ep;
            }

            // Прямі посилання
            ulong[] qDirect = new ulong[n];
            for(int i = 0; i < n; i++) qDirect[i] = (ulong)a.Addr(strH[queryIdx[i]]);
            nint bucketsObj = (nint)a.Addr(bucketsH);
            d = Measure(() => HashDirect((byte*)bucketsObj, bmask, qDirect), n);

            // InlineHandle на тих самих структурах (прапорці нульові), запити — власники у масиві
            ulong* qInline = (ulong*)NativeMemory.Alloc((nuint)n * 8);
            for(int i = 0; i < n; i++) qInline[i] = qDirect[i];
            nint qi = (nint)qInline;
            il = Measure(() => HashInline((byte*)bucketsObj, bmask, (ulong*)qi, n), n);
            NativeMemory.Free(qInline);

            // Перекодовуємо ті самі посилання в handle (через зворотний вказівник у заголовку)
            for(ulong b = 0; b < bucketCount; b++) buckets[b] = a.HandleOf(buckets[b]);
            for(int i = 0; i < n; i++)
            {
                byte* ep = a.Addr(entH[i]);
                *(ulong*)(ep + Layout.LeftOff) = a.HandleOf(*(ulong*)(ep + Layout.LeftOff));
                *(ulong*)(ep + Layout.RightOff) = a.HandleOf(*(ulong*)(ep + Layout.RightOff));
            }
            ulong[] qHandle = new ulong[n];
            for(int i = 0; i < n; i++) qHandle[i] = (ulong)strH[queryIdx[i]];
            ulong bh = (ulong)bucketsH;
            ulong amask = a.Mask;
            nint table = (nint)a.Table;
            h = Measure(() => HashHandle((ulong*)table, amask, bh, bmask, qHandle), n);
            c = Measure(() => HashHandleCached((ulong*)table, amask, bh, bmask, qHandle), n);
        }

        {
            var mBuckets = new MEntry?[bucketCount];
            var mKeys = new string[n];
            for(int i = 0; i < n; i++)
            {
                mKeys[i] = string.Create(KeyLen, keys[i], (span, k) => { for(int j = 0; j < span.Length; j++) span[j] = (char)k[j]; });
                ulong slot = Fnv(mKeys[i]) & bmask;
                mBuckets[slot] = new MEntry { Key = mKeys[i], Value = i, Next = mBuckets[slot] };
            }
            string[] qManaged = new string[n];
            for(int i = 0; i < n; i++) qManaged[i] = mKeys[queryIdx[i]];
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            mg = Measure(() => HashManaged(mBuckets, bmask, qManaged), n);
        }

        return new Row("Hash lookup", d, il, h, c, mg);
    }
}

static class Program
{
    static void Main(string[] args)
    {
        int[] sizes = { 16_384, 1_048_576, 16_777_216 };
        for(int i = 0; i < args.Length; i++)
        {
            if(args[i] == "--check") Bench.CheckOnly = true;
            if(args[i] == "--only" && i + 1 < args.Length) Bench.Only = args[i + 1].Split(',');
            if(args[i] == "--quick") sizes = new[] { 16_384, 1_048_576 };
            if(args[i] == "--sizes" && i + 1 < args.Length)
                sizes = args[i + 1].Split(',').Select(int.Parse).ToArray();
        }

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine($"HandleBench | {RuntimeInformation.OSDescription} | {RuntimeInformation.FrameworkDescription} | {Environment.ProcessorCount} логічних процесорів");
        string[] readKeys = { "list", "tree", "compute", "random", "hash" };
        string[] ownKeys = { "move", "vec", "sort", "evac" };
        bool On(string k) => Bench.Only == null || Bench.Only.Contains(k, StringComparer.OrdinalIgnoreCase);
        foreach(int n in sizes)
        {
            if(readKeys.Any(On)) Bench.RunSize(n);
            if(ownKeys.Any(On)) Own.RunSize(n, Bench.CheckOnly, On);
        }
        if(Bench.CheckOnly)
        {
            Console.WriteLine("checks: " + string.Join(" ", Bench.Checks));
            Console.WriteLine("own checks: " + string.Join(" ", Own.Checks));
        }
        Console.WriteLine($"\n(контрольна сума: {Bench.Sink + Own.Sink})");
    }
}
