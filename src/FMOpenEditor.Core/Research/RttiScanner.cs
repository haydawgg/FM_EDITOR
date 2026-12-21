using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Json;
using FMOpenEditor.Core.Memory;

namespace FMOpenEditor.Core.Research;

/// <summary>One vtable of a class. A class with multiple inheritance has one per base subobject.</summary>
public sealed record RttiVtable(nint Address, nint CompleteObjectLocator, int ObjectOffset);

/// <summary>A C++ class found through MSVC run-time type information.</summary>
public sealed record RttiClass(string Name, string MangledName, nint TypeDescriptor, IReadOnlyList<RttiVtable> Vtables)
{
    /// <summary>The vtable stored at offset 0 of a complete object: the one to look for in the heap.</summary>
    public RttiVtable? PrimaryVtable => Vtables.FirstOrDefault(v => v.ObjectOffset == 0) ?? Vtables.FirstOrDefault();
}

/// <summary>Heap objects found by their vtable pointer.</summary>
public sealed record InstanceScanResult(IReadOnlyDictionary<nint, int> Counts, IReadOnlyDictionary<nint, List<nint>> Samples);

/// <summary>
/// Finds C++ classes in an MSVC x64 module through RTTI, then finds their objects in the heap.
/// <para>
/// MSVC stores each polymorphic class's name in a TypeDescriptor (<c>.?AVplayer@@</c>). A
/// CompleteObjectLocator refers to the TypeDescriptor by RVA and to itself by RVA, and the 8 bytes just
/// before each vtable point at a CompleteObjectLocator. Every live object of the class starts with a
/// pointer to that vtable, so scanning the heap for that pointer lists every object and gives each
/// one's base address. No root is needed.
/// </para>
/// </summary>
public static class RttiScanner
{
    private const int MaxNameLength = 512;
    private const int HeapChunkSize = 8 * 1024 * 1024;

    // FM27 stores TypeDescriptors in .srdata (0.5 MB) and COLs/vtables in .link (12 MB).
    // Checking these first avoids copying ~385 MB of unrelated code/.impdata across process boundaries.
    private static readonly HashSet<string> FastRttiSections = new(StringComparer.OrdinalIgnoreCase) { ".srdata", ".link" };

    public static List<RttiClass> FindClasses(IMemoryAccess memory, nint moduleBase, long moduleSize, CancellationToken ct = default) =>
        FindClasses(ModuleImage.Load(memory, moduleBase, moduleSize, ct), wantedNames: null, ct);

    /// <summary>
    /// Fast path when only specific class names are needed: reads only the compact RTTI PE sections
    /// (<c>.srdata</c> and <c>.link</c>, ~13 MB instead of ~400 MB) and filters immediately.
    /// Automatically falls back to the full module image if any requested class isn't found.
    /// </summary>
    public static List<RttiClass> FindClasses(IMemoryAccess memory, nint moduleBase, long moduleSize,
        IReadOnlySet<string>? wantedNames, CancellationToken ct = default)
    {
        if (wantedNames is not { Count: > 0 })
            return FindClasses(ModuleImage.Load(memory, moduleBase, moduleSize, ct), wantedNames: null, ct);

        var fastImage = ModuleImage.Load(memory, moduleBase, moduleSize, FastRttiSections, ct);
        var fast = FindClasses(fastImage, wantedNames, ct);
        if (fast.Count >= wantedNames.Count) return fast;

        return FindClasses(ModuleImage.Load(memory, moduleBase, moduleSize, ct), wantedNames, ct);
    }

    public static List<RttiClass> FindClasses(ModuleImage image, CancellationToken ct = default) =>
        FindClasses(image, wantedNames: null, ct);

    public static List<RttiClass> FindClasses(ModuleImage image, IReadOnlySet<string>? wantedNames, CancellationToken ct = default)
    {
        var baseAddr = image.Base;

        // 1. TypeDescriptors: { void* vftable; void* spare; char name[]; }, name starting ".?AV" or ".?AU".
        var typeDescriptors = new Dictionary<uint, (nint Address, string Name, string Mangled)>();
        var marker = ".?A"u8.ToArray();
        foreach (var (start, data) in image.Sections)
        {
            var pos = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var i = data.AsSpan(pos).IndexOf(marker);
                if (i < 0) break;
                pos += i;
                var nameAt = pos;
                pos++;
                if (nameAt < 16 || nameAt + 4 >= data.Length || (data[nameAt + 3] != 'V' && data[nameAt + 3] != 'U')) continue;
                if (BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(nameAt - 16, 8)) == 0) continue;
                var mangled = ReadAsciiZ(data, nameAt);
                if (mangled is null) continue;
                var demangled = Demangle(mangled);
                if (wantedNames is not null && !wantedNames.Contains(demangled)) continue;
                var td = start + nameAt - 16;
                typeDescriptors[(uint)(td - baseAddr)] = (td, demangled, mangled);
            }
        }
        if (typeDescriptors.Count == 0) return [];

        // 2. CompleteObjectLocators (x64): { u32 signature = 1; u32 offset; u32 cdOffset;
        //    u32 typeDescriptorRva; u32 classDescriptorRva; u32 selfRva; }
        var locators = new Dictionary<nint, (uint TdRva, int Offset)>();
        foreach (var (start, data) in image.Sections)
        {
            ct.ThrowIfCancellationRequested();
            var first = (int)((4 - (long)start % 4) % 4);
            var usable = data.Length - first;
            if (usable < 24) continue;
            var u32s = MemoryMarshal.Cast<byte, uint>(data.AsSpan(first, usable & ~3));
            var count = u32s.Length;
            for (var idx = 0; idx + 6 <= count; idx++)
            {
                if (u32s[idx] != 1) continue;
                var byteOff = first + idx * 4;
                var col = start + byteOff;
                if (u32s[idx + 5] != (uint)(col - baseAddr)) continue;
                var tdRva = u32s[idx + 3];
                if (!typeDescriptors.ContainsKey(tdRva)) continue;
                locators[col] = (tdRva, (int)u32s[idx + 1]);
            }
        }

        // 3. Vtables: the 8 bytes before a vtable hold the address of its CompleteObjectLocator.
        var vtables = new Dictionary<uint, List<RttiVtable>>();
        if (locators.Count > 0)
        {
            var minCol = (ulong)locators.Keys.Min();
            var colRange = (ulong)locators.Keys.Max() - minCol;
            foreach (var (start, data) in image.Sections)
            {
                ct.ThrowIfCancellationRequested();
                var first = (int)((8 - (long)start % 8) % 8);
                var usable = data.Length - first;
                if (usable < 8) continue;
                var u64s = MemoryMarshal.Cast<byte, ulong>(data.AsSpan(first, usable & ~7));
                for (var idx = 0; idx < u64s.Length; idx++)
                {
                    var v = u64s[idx];
                    if (v - minCol > colRange) continue;
                    var colAddr = (nint)v;
                    if (!locators.TryGetValue(colAddr, out var col)) continue;
                    if (!vtables.TryGetValue(col.TdRva, out var list)) vtables[col.TdRva] = list = [];
                    list.Add(new RttiVtable(start + first + idx * 8 + 8, colAddr, col.Offset));
                }
            }
        }

        return typeDescriptors
            .Select(kv => new RttiClass(kv.Value.Name, kv.Value.Mangled, kv.Value.Address,
                vtables.TryGetValue(kv.Key, out var v) ? v.OrderBy(x => x.ObjectOffset).ToList() : []))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ---- Persistent RTTI cache (validates live before trusting a single cached address) ----

    private sealed record CachedVtable(long VtableRva, long ColRva, int ObjectOffset);
    private sealed record CachedClass(string Name, string Mangled, long TdRva, List<CachedVtable> Vtables);

    private static string CachePathFor(string cacheKey)
    {
        var safe = string.Concat(cacheKey.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FMOpenEditor", "rtti-cache");
        return Path.Combine(dir, $"{safe}.json");
    }

    /// <summary>
    /// Loads cached RTTI RVAs for <paramref name="cacheKey"/> and validates every single vtable against
    /// live process memory in sub-millisecond time. Returns null if missing, stale, or mismatched.
    /// </summary>
    public static List<RttiClass>? LoadValidatedCache(IMemoryAccess memory, nint moduleBase,
        string cacheKey, IReadOnlySet<string> wantedNames)
    {
        try
        {
            var path = CachePathFor(cacheKey);
            if (!File.Exists(path)) return null;
            var entries = JsonSerializer.Deserialize<List<CachedClass>>(File.ReadAllText(path));
            if (entries is null || entries.Count == 0) return null;

            var byName = entries.ToDictionary(e => e.Name, StringComparer.Ordinal);
            var result = new List<RttiClass>(wantedNames.Count);
            Span<byte> nameBuf = stackalloc byte[MaxNameLength];

            foreach (var want in wantedNames)
            {
                if (!byName.TryGetValue(want, out var entry)) return null;
                var tdAddr = moduleBase + (nint)entry.TdRva;
                // Confirm the TypeDescriptor string still matches live memory.
                if (!memory.Read(tdAddr + 16, nameBuf)) return null;
                var nul = nameBuf.IndexOf((byte)0);
                if (nul <= 0) return null;
                var liveMangled = Encoding.ASCII.GetString(nameBuf[..nul]);
                if (!string.Equals(liveMangled, entry.Mangled, StringComparison.Ordinal)) return null;

                var vts = new List<RttiVtable>(entry.Vtables.Count);
                foreach (var vt in entry.Vtables)
                {
                    var vtAddr = moduleBase + (nint)vt.VtableRva;
                    var colAddr = moduleBase + (nint)vt.ColRva;
                    if (memory.ReadPointer(vtAddr - 8) != colAddr) return null;
                    if (memory.ReadUInt32(colAddr) != 1) return null;
                    if (memory.ReadInt32(colAddr + 4) != vt.ObjectOffset) return null;
                    if (memory.ReadUInt32(colAddr + 12) != (uint)entry.TdRva) return null;
                    if (memory.ReadUInt32(colAddr + 20) != (uint)vt.ColRva) return null;
                    vts.Add(new RttiVtable(vtAddr, colAddr, vt.ObjectOffset));
                }
                result.Add(new RttiClass(entry.Name, entry.Mangled, tdAddr, vts));
            }
            return result;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void SaveCache(nint moduleBase, string cacheKey, IReadOnlyList<RttiClass> classes)
    {
        try
        {
            var path = CachePathFor(cacheKey);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var payload = classes.Select(c => new CachedClass(
                c.Name,
                c.MangledName,
                (long)(c.TypeDescriptor - moduleBase),
                c.Vtables.Select(v => new CachedVtable(
                    (long)(v.Address - moduleBase),
                    (long)(v.CompleteObjectLocator - moduleBase),
                    v.ObjectOffset)).ToList()
            )).ToList();
            File.WriteAllText(path, JsonSerializer.Serialize(payload));
        }
        catch (Exception)
        {
            // Caching is purely best-effort; never fail a connect on a cache write error.
        }
    }

    /// <summary>
    /// Scans writable memory outside the module for 8-byte-aligned pointers to any of <paramref name="vtables"/>.
    /// Splits large regions into fixed-size chunks for balanced multi-core throughput and uses SIMD
    /// range checks over <see cref="ulong"/> spans.
    /// </summary>
    public static InstanceScanResult FindInstances(IMemoryAccess memory, IReadOnlyCollection<RttiVtable> vtables,
        nint moduleBase, long moduleSize, int maxSamplesPerVtable = 1000, CancellationToken ct = default)
    {
        var offsets = new Dictionary<long, int>();
        foreach (var v in vtables) offsets[v.Address] = v.ObjectOffset;
        var counts = offsets.Keys.ToDictionary(v => (nint)v, _ => 0);
        var samples = offsets.Keys.ToDictionary(v => (nint)v, _ => new List<nint>());
        if (offsets.Count == 0) return new InstanceScanResult(counts, samples);

        var flat = offsets.Select(kv => (Addr: (ulong)kv.Key, ObjOff: kv.Value)).ToArray();
        var useFlat = flat.Length <= 64;
        var minVt = flat.Min(x => x.Addr);
        var maxVt = flat.Max(x => x.Addr);
        var rangeVt = maxVt - minVt;

        // Split big regions into balanced chunks so no single 256 MB region stalls one worker thread.
        var chunks = new List<(nint Start, int Size)>();
        foreach (var r in memory.Regions().Where(r => r.Writable).Outside(moduleBase, moduleSize))
        {
            for (long off = 0; off < r.Size; off += HeapChunkSize)
            {
                var sz = (int)Math.Min(HeapChunkSize, r.Size - off);
                if (sz >= 8) chunks.Add((r.Start + (nint)off, sz));
            }
        }

        var perChunk = new List<(nint Vtable, nint Object)>?[chunks.Count];
        var vMin = Vector256.Create(minVt);
        var vRange = Vector256.Create(rangeVt);

        Parallel.For(0, chunks.Count, new ParallelOptions { CancellationToken = ct },
            () => new byte[HeapChunkSize],
            (c, _, buffer) =>
            {
                var (address, size) = chunks[c];
                var data = buffer.AsSpan(0, size);
                if (!memory.Read(address, data))
                {
                    perChunk[c] = null;
                    return buffer;
                }

                List<(nint, nint)>? hits = null;
                var first = (int)((8 - (long)address % 8) % 8);
                var usable = size - first;
                if (usable < 8)
                {
                    perChunk[c] = null;
                    return buffer;
                }

                var u64s = MemoryMarshal.Cast<byte, ulong>(data.Slice(first, usable & ~7));
                var baseAddr = address + first;
                var i = 0;
                var len = u64s.Length;

                if (Vector256.IsHardwareAccelerated && len >= Vector256<ulong>.Count)
                {
                    ref var src = ref MemoryMarshal.GetReference(u64s);
                    var simdEnd = len - Vector256<ulong>.Count;
                    for (; i <= simdEnd; i += Vector256<ulong>.Count)
                    {
                        var v = Vector256.LoadUnsafe(ref Unsafe.Add(ref src, i));
                        var mask = Vector256.LessThanOrEqual(v - vMin, vRange);
                        if (mask == Vector256<ulong>.Zero) continue;
                        for (var lane = 0; lane < Vector256<ulong>.Count; lane++)
                        {
                            var cand = v.GetElement(lane);
                            if (cand - minVt > rangeVt) continue;
                            TryRecordHit(ref hits, cand, baseAddr + (i + lane) * 8, flat, useFlat, offsets);
                        }
                    }
                }

                for (; i < len; i++)
                {
                    var cand = u64s[i];
                    if (cand - minVt > rangeVt) continue;
                    TryRecordHit(ref hits, cand, baseAddr + i * 8, flat, useFlat, offsets);
                }

                perChunk[c] = hits;
                return buffer;
            },
            _ => { });

        for (var c = 0; c < perChunk.Length; c++)
        {
            if (perChunk[c] is not { } hits) continue;
            foreach (var (vtable, obj) in hits)
            {
                counts[vtable]++;
                var list = samples[vtable];
                if (list.Count < maxSamplesPerVtable) list.Add(obj);
            }
        }
        return new InstanceScanResult(counts, samples);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TryRecordHit(ref List<(nint, nint)>? hits, ulong cand, nint slotAddr,
        (ulong Addr, int ObjOff)[] flat, bool useFlat, Dictionary<long, int> offsets)
    {
        if (useFlat)
        {
            for (var k = 0; k < flat.Length; k++)
            {
                if (flat[k].Addr != cand) continue;
                (hits ??= []).Add(((nint)cand, slotAddr - flat[k].ObjOff));
                return;
            }
            return;
        }
        if (offsets.TryGetValue((long)cand, out var objectOffset))
            (hits ??= []).Add(((nint)cand, slotAddr - objectOffset));
    }

    /// <summary>Overload for bare vtable addresses (object offset 0).</summary>
    public static InstanceScanResult FindInstances(IMemoryAccess memory, IReadOnlyCollection<nint> vtables,
        nint moduleBase, long moduleSize, int maxSamplesPerVtable = 1000, CancellationToken ct = default) =>
        FindInstances(memory, vtables.Distinct().Select(v => new RttiVtable(v, 0, 0)).ToList(), moduleBase, moduleSize, maxSamplesPerVtable, ct);

    /// <summary>Turns <c>.?AVplayer@fm@@</c> into <c>fm::player</c>. Templates and other complex names are returned as-is.</summary>
    public static string Demangle(string mangled)
    {
        if (!mangled.StartsWith(".?A", StringComparison.Ordinal) || mangled.Length < 5) return mangled;
        var body = mangled[4..];
        if (body.EndsWith("@@", StringComparison.Ordinal)) body = body[..^2];
        if (body.Contains('?') || body.Contains('$')) return body;
        var parts = body.Split('@', StringSplitOptions.RemoveEmptyEntries);
        Array.Reverse(parts);
        return string.Join("::", parts);
    }

    private static string? ReadAsciiZ(byte[] data, int start)
    {
        var end = start;
        while (end < data.Length && end - start < MaxNameLength && data[end] != 0)
        {
            if (data[end] < 0x20 || data[end] > 0x7E) return null;
            end++;
        }
        if (end >= data.Length || data[end] != 0 || !"@@"u8.SequenceEqual(data.AsSpan(end - 2, 2))) return null;
        return Encoding.ASCII.GetString(data, start, end - start);
    }
}
