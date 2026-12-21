using System.Buffers.Binary;
using System.Text;

namespace FMOpenEditor.Core.Memory;

/// <summary>A copy of a loaded module's readable sections, for scans that need random access to it.</summary>
public sealed class ModuleImage
{
    private const int PageSize = 4096;
    private readonly List<(nint Start, byte[] Data)> _sections;

    private ModuleImage(nint moduleBase, long size, List<(nint, byte[])> sections)
    {
        Base = moduleBase;
        Size = size;
        _sections = sections;
    }

    public nint Base { get; }
    public long Size { get; }
    public IReadOnlyList<(nint Start, byte[] Data)> Sections => _sections;

    public bool Contains(nint address) => address >= Base && address < Base + (nint)Size;

    public static ModuleImage Load(IMemoryAccess memory, nint moduleBase, long size, CancellationToken ct = default) =>
        Load(memory, moduleBase, size, sectionNames: null, ct);

    /// <summary>
    /// Loads all readable sections of a module, or only the named PE sections (e.g. <c>.srdata</c>, <c>.link</c>)
    /// to avoid copying hundreds of megabytes of unrelated code/data across process boundaries.
    /// Falls back to loading all readable sections if the PE header cannot be read or matches none.
    /// </summary>
    public static ModuleImage Load(IMemoryAccess memory, nint moduleBase, long size,
        IReadOnlySet<string>? sectionNames, CancellationToken ct = default)
    {
        var end = moduleBase + (nint)size;
        List<(long Start, long End)>? targets = null;
        if (sectionNames is { Count: > 0 })
            targets = FindPeSectionRanges(memory, moduleBase, size, sectionNames);

        if (targets is null || targets.Count == 0)
        {
            targets = [];
            foreach (var r in memory.Regions())
            {
                ct.ThrowIfCancellationRequested();
                var s = Math.Max((long)r.Start, (long)moduleBase);
                var e = Math.Min((long)r.Start + r.Size, (long)end);
                if (e > s) targets.Add((s, e));
            }
        }

        // Read sections in parallel across workers (big win over Wine/Proton ReadProcessMemory).
        var loaded = new (nint Start, byte[] Data)[targets.Count];
        Parallel.For(0, targets.Count, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var (s, e) = targets[i];
            var data = new byte[e - s];
            if (!memory.Read((nint)s, data))
            {
                // Fall back to page by page; unreadable pages stay zero.
                for (long p = 0; p < data.Length; p += PageSize)
                {
                    var n = (int)Math.Min(PageSize, data.Length - p);
                    memory.Read((nint)(s + p), data.AsSpan((int)p, n));
                }
            }
            loaded[i] = ((nint)s, data);
        });

        return new ModuleImage(moduleBase, size, [.. loaded]);
    }

    private static List<(long Start, long End)>? FindPeSectionRanges(IMemoryAccess memory, nint moduleBase, long size,
        IReadOnlySet<string> sectionNames)
    {
        Span<byte> hdr = stackalloc byte[0x1000];
        if (!memory.Read(moduleBase, hdr)) return null;
        if (hdr[0] != 'M' || hdr[1] != 'Z') return null;
        var peOff = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(0x3C, 4));
        if (peOff < 0 || peOff + 24 > hdr.Length) return null;
        if (hdr[peOff] != 'P' || hdr[peOff + 1] != 'E' || hdr[peOff + 2] != 0 || hdr[peOff + 3] != 0) return null;
        var numSections = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(peOff + 6, 2));
        var optSize = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(peOff + 20, 2));
        var tableOff = peOff + 24 + optSize;
        if (tableOff < 0 || tableOff + numSections * 40 > hdr.Length) return null;

        var ranges = new List<(long Start, long End)>();
        for (var i = 0; i < numSections; i++)
        {
            var o = tableOff + i * 40;
            var nameSpan = hdr.Slice(o, 8);
            var nul = nameSpan.IndexOf((byte)0);
            var name = Encoding.ASCII.GetString(nul >= 0 ? nameSpan[..nul] : nameSpan);
            if (!sectionNames.Contains(name)) continue;
            var virtSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(o + 8, 4));
            var virtAddr = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(o + 12, 4));
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(o + 16, 4));
            var spanSize = Math.Max(virtSize, rawSize);
            if (spanSize == 0 || virtAddr >= size) continue;
            var s = (long)moduleBase + virtAddr;
            var e = Math.Min((long)moduleBase + size, s + spanSize);
            if (e > s) ranges.Add((s, e));
        }
        return ranges.Count > 0 ? ranges : null;
    }

    private ReadOnlySpan<byte> At(nint address, int length)
    {
        foreach (var (start, data) in _sections)
        {
            if (address >= start && address + length <= start + data.Length)
                return data.AsSpan((int)(address - start), length);
        }
        return default;
    }

    public bool TryReadUInt32(nint address, out uint value)
    {
        var s = At(address, 4);
        value = s.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(s) : 0;
        return s.Length == 4;
    }

    public bool TryReadUInt64(nint address, out ulong value)
    {
        var s = At(address, 8);
        value = s.Length == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(s) : 0;
        return s.Length == 8;
    }
}
