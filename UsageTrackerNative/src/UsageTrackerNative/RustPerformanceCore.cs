using System.Runtime.InteropServices;
using System.Text;

namespace UsageTrackerNative;

public static class RustPerformanceCore
{
    [StructLayout(LayoutKind.Sequential)]
    public readonly struct Interval(long start, long end)
    {
        public readonly long Start = start;
        public readonly long End = end;
    }

    private static readonly Lazy<bool> Available = new(() =>
    {
        try { return VersionNative() == 2; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
    });
    public static bool IsAvailable => Available.Value;

    [DllImport("shiji_core", EntryPoint = "shiji_core_version", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint VersionNative();
    [DllImport("shiji_core", EntryPoint = "shiji_aggregate", CallingConvention = CallingConvention.Cdecl)]
    private static extern int AggregateNative([In] Interval[] records, nuint count,
        [In] Interval[] ranges, nuint rangeCount, [Out] long[] totals);
    [DllImport("shiji_core", EntryPoint = "shiji_filter_matches", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FilterNative([In] byte[] expression, nuint length,
        [In] byte[] matches, nuint count, nuint termCount, [Out] byte[] result);

    [DllImport("shiji_core", EntryPoint = "shiji_daily", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DailyNative([In] Interval[] records, nuint count, long firstTick, long dayTicks, nuint days, [Out] long[] totals);

    public static long[] Daily(Interval[] records, DateTime firstDay, int days)
    {
        days = Math.Max(0, days);
        var totals = new long[days];
        if (days == 0 || records.Length == 0) return totals;
        var first = UsageTimeRange.GetDayStart(firstDay).Ticks;
        if (IsAvailable && DailyNative(records, (nuint)records.Length, first, TimeSpan.TicksPerDay, (nuint)days, totals) == 0) return totals;
        var end = checked(first + (long)days * TimeSpan.TicksPerDay);
        foreach (var record in records)
        {
            var start = Math.Max(record.Start, first);
            var finish = Math.Min(record.End, end);
            if (finish <= start) continue;
            var firstIndex = (int)((start - first) / TimeSpan.TicksPerDay);
            var lastIndex = (int)((finish - 1 - first) / TimeSpan.TicksPerDay);
            for (var i = firstIndex; i <= lastIndex; i++)
            {
                var lower = first + (long)i * TimeSpan.TicksPerDay;
                totals[i] = checked(totals[i] + Math.Min(finish, lower + TimeSpan.TicksPerDay) - Math.Max(start, lower));
            }
        }
        return totals;
    }

    public static long[] Aggregate(Interval[] records, Interval[] ranges)
    {
        var totals = new long[ranges.Length];
        if (records.Length == 0 || ranges.Length == 0) return totals;
        if (IsAvailable && ranges.Length <= 4096
            && AggregateNative(records, (nuint)records.Length, ranges, (nuint)ranges.Length, totals) == 0) return totals;
        for (var i = 0; i < ranges.Length; i++)
            foreach (var record in records)
                totals[i] = checked(totals[i] + Math.Max(0, Math.Min(record.End, ranges[i].End) - Math.Max(record.Start, ranges[i].Start)));
        return totals;
    }

    public static bool[] MatchBatch<T>(IReadOnlyList<T> items, string? expression, Func<T, string, bool> matchesTerm)
    {
        var result = new bool[items.Count];
        if (string.IsNullOrWhiteSpace(expression)) { Array.Fill(result, true); return result; }
        var terms = expression.Split(['+', '＋', '*', '＊', '-', '－', '|', '&', '!', '！', '(', ')', '（', '）'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();
        // Keep .NET's ordinal-ignore-case semantics. Only the boolean batch evaluator crosses FFI.
        if (IsAvailable && terms.Length > 0 && expression.Length <= 4096 && (long)terms.Length * items.Count <= 32_000_000)
        {
            var bits = new byte[items.Count * terms.Length];
            for (var row = 0; row < items.Count; row++)
                for (var col = 0; col < terms.Length; col++)
                    bits[row * terms.Length + col] = matchesTerm(items[row], terms[col]) ? (byte)1 : (byte)0;
            var output = new byte[items.Count];
            var text = Encoding.UTF8.GetBytes(expression);
            if (items.Count > 0 && FilterNative(text, (nuint)text.Length, bits, (nuint)items.Count, (nuint)terms.Length, output) == 0)
                return output.Select(value => value != 0).ToArray();
        }
        for (var row = 0; row < items.Count; row++)
        {
            var item = items[row];
            result[row] = SearchExpressionMatcher.IsMatch(expression, term => matchesTerm(item, term));
        }
        return result;
    }
}
