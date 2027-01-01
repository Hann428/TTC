// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using CheatL.Core;

namespace CheatL.GodotProbe;

public sealed class BoundedReader(IMemorySource source,long maximumBytes=64L*1048576,double maximumSeconds=25)
{
    readonly Dictionary<ulong, byte[]> pages = new();
    readonly Queue<ulong> order = new();
    long scopedBytes = long.MaxValue;
    double scopedSeconds = double.PositiveInfinity;
    public readonly Stopwatch Watch = Stopwatch.StartNew();
    public long Bytes { get; private set; }
    internal T ReadWithin<T>(long additionalBytes, double additionalSeconds, Func<T> read)
    {
        long previousBytes = scopedBytes;
        double previousSeconds = scopedSeconds;
        scopedBytes = Math.Min(scopedBytes, Bytes + additionalBytes);
        scopedSeconds = Math.Min(scopedSeconds, Watch.Elapsed.TotalSeconds + additionalSeconds);
        try { return read(); }
        finally
        {
            scopedBytes = previousBytes;
            scopedSeconds = previousSeconds;
        }
    }
    internal bool HasReadBudget() => Bytes < Math.Min(maximumBytes, scopedBytes)
        && Watch.Elapsed.TotalSeconds < Math.Min(maximumSeconds, scopedSeconds);

    internal void ClearCache()
    {
        pages.Clear();
        order.Clear();
    }

    public static bool Pointer(ulong p) => p >= 0x10000 && p < 0x800000000000 && p % 8 == 0;
    public byte[]? Raw(ulong address, int count)
    {
        if (!BeginRaw(address, count)) return null;
        var bytes = new byte[count];
        return source.Read(address, bytes, count) ? bytes : null;
    }
    internal bool RawInto(ulong address, byte[] buffer, int count)
        => count <= buffer.Length && BeginRaw(address, count) && source.Read(address, buffer, count);

    bool BeginRaw(ulong address, int count)
    {
        if (Watch.Elapsed.TotalSeconds > Math.Min(maximumSeconds, scopedSeconds)
            || Bytes + count > Math.Min(maximumBytes, scopedBytes))
            throw new TimeoutException("读取预算已用完；请暂停游戏后重新识别。");
        if (address < 0x10000 || count <= 0 || count > 1048576 || address > 0x800000000000UL - (ulong)count) return false;
        var delay = (Bytes + count) / (8.0 * 1048576) - Watch.Elapsed.TotalSeconds;
        if (delay > 0) Thread.Sleep(TimeSpan.FromSeconds(Math.Min(delay, .125)));
        if (Watch.Elapsed.TotalSeconds > scopedSeconds)
            throw new TimeoutException("本轮组件读取预算已用完。");
        Bytes += count;
        return true;
    }
    public byte[]? Read(ulong address, int count)
    {
        if (Watch.Elapsed.TotalSeconds > Math.Min(maximumSeconds, scopedSeconds))
            throw new TimeoutException("对象解析超时，请重试。");
        ulong page = address & ~4095UL;
        if (count <= 0 || ((address + (ulong)count - 1) & ~4095UL) != page) return Raw(address, count);
        if (!pages.TryGetValue(page, out var bytes))
        {
            bytes = Raw(page, 4096);
            if (bytes == null) return Raw(address, count);
            pages.Add(page, bytes); order.Enqueue(page);
            if (pages.Count > 4096) pages.Remove(order.Dequeue());
        }
        return bytes.AsSpan((int)(address - page), count).ToArray();
    }
    public ulong Q(ulong address) => Read(address, 8) is { } b ? U64(b) : 0;
    public static uint U32(byte[] b, int o = 0) => BitConverter.ToUInt32(b, o);
    public static ulong U64(byte[] b, int o = 0) => BitConverter.ToUInt64(b, o);
}

public sealed record Section(string Name, ulong Address, uint Size, uint Flags);
