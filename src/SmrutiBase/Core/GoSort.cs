namespace SmrutiBase;

// Go's slices.SortStableFunc (src/slices/zsortanyfunc.go): insertion sort in blocks of 20, then SymMerge. Ported step
// by step, because PocketBase sorts with comparators that aren't a consistent order (the crons list puts every "__pb"
// job last by answering 1 for any of them), and then the result depends on the exact comparisons and swaps.
internal static partial class Go
{
    /// <summary>
    /// Go's <c>strings.Compare</c> (-1, 0 or 1): the byte order of the UTF-8 forms, which is the code point order. Plain
    /// ordinal comparison of .NET's UTF-16 differs only where surrogate pairs meet U+E000 to U+FFFF.
    /// </summary>
    public static int CompareStrings(string a, string b)
    {
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
        {
            int x = a[i], y = b[i];
            if (x == y) continue;
            if (x >= 0xD800 && y >= 0xD800)
            {
                // surrogates (code points from U+10000) after U+E000 to U+FFFF
                x = x >= 0xE000 ? x - 0x800 : x + 0x2000;
                y = y >= 0xE000 ? y - 0x800 : y + 0x2000;
            }
            return x < y ? -1 : 1;
        }
        return a.Length == b.Length ? 0 : a.Length < b.Length ? -1 : 1;
    }

    /// <summary>Go's <c>slices.SortStableFunc</c>: sorts <paramref name="data"/> in place, keeping equal items in order.</summary>
    public static void SortStableFunc<T>(IList<T> data, Func<T, T, int> cmp)
    {
        var n = data.Count;
        var blockSize = 20;
        int a = 0, b = blockSize;
        while (b <= n)
        {
            InsertionSort(data, a, b, cmp);
            a = b;
            b += blockSize;
        }
        InsertionSort(data, a, n, cmp);

        while (blockSize < n)
        {
            a = 0;
            b = 2 * blockSize;
            while (b <= n)
            {
                SymMerge(data, a, a + blockSize, b, cmp);
                a = b;
                b += 2 * blockSize;
            }
            var m = a + blockSize;
            if (m < n) SymMerge(data, a, m, n, cmp);
            blockSize *= 2;
        }
    }

    private static void InsertionSort<T>(IList<T> data, int a, int b, Func<T, T, int> cmp)
    {
        for (var i = a + 1; i < b; i++)
            for (var j = i; j > a && cmp(data[j], data[j - 1]) < 0; j--)
                (data[j], data[j - 1]) = (data[j - 1], data[j]);
    }

    // Merges the sorted data[a:m] and data[m:b] (Kim and Kutzner's SymMerge, as Go has it).
    private static void SymMerge<T>(IList<T> data, int a, int m, int b, Func<T, T, int> cmp)
    {
        if (m - a == 1)
        {
            // Binary search for the lowest index i in [m, b) with data[i] >= data[a], then data[a] moves to i-1.
            int i = m, j = b;
            while (i < j)
            {
                var h = (int)((uint)(i + j) >> 1);
                if (cmp(data[h], data[a]) < 0) i = h + 1;
                else j = h;
            }
            for (var k = a; k < i - 1; k++) (data[k], data[k + 1]) = (data[k + 1], data[k]);
            return;
        }
        if (b - m == 1)
        {
            // Binary search for the lowest index i in [a, m) with data[i] > data[m], then data[m] moves to i.
            int i = a, j = m;
            while (i < j)
            {
                var h = (int)((uint)(i + j) >> 1);
                if (!(cmp(data[m], data[h]) < 0)) i = h + 1;
                else j = h;
            }
            for (var k = m; k > i; k--) (data[k], data[k - 1]) = (data[k - 1], data[k]);
            return;
        }

        var mid = (int)((uint)(a + b) >> 1);
        var n = mid + m;
        int start, r;
        if (m > mid)
        {
            start = n - b;
            r = mid;
        }
        else
        {
            start = a;
            r = m;
        }
        var p = n - 1;
        while (start < r)
        {
            var c = (int)((uint)(start + r) >> 1);
            if (!(cmp(data[p - c], data[c]) < 0)) start = c + 1;
            else r = c;
        }

        var end = n - start;
        if (start < m && m < end) Rotate(data, start, m, end);
        if (a < start && start < mid) SymMerge(data, a, start, mid, cmp);
        if (mid < end && end < b) SymMerge(data, mid, end, b, cmp);
    }

    // Swaps data[a:m] and data[m:b] by block swaps.
    private static void Rotate<T>(IList<T> data, int a, int m, int b)
    {
        int i = m - a, j = b - m;
        while (i != j)
        {
            if (i > j)
            {
                SwapRange(data, m - i, m, j);
                i -= j;
            }
            else
            {
                SwapRange(data, m - i, m + j - i, i);
                j -= i;
            }
        }
        SwapRange(data, m - i, m, i);
    }

    private static void SwapRange<T>(IList<T> data, int a, int b, int n)
    {
        for (var i = 0; i < n; i++) (data[a + i], data[b + i]) = (data[b + i], data[a + i]);
    }
}
