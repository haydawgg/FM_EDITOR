using System.Buffers.Binary;
using FMOpenEditor.Core.Definitions;
using FMOpenEditor.Core.Memory;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Data;

public sealed partial class LiveDatabase
{
    private const int MaxEntries = 256;

    // Signature for FM27's thread-safe lock-free SLIST allocator: void* si_alloc(void* allocator, size_t size).
    private const string SiAllocPattern =
        "56 57 53 48 83 EC 20 48 89 D6 80 79 34 01 75 ?? " +
        "48 8B 41 18 48 8B 51 20 48 29 C2 48 C1 FA 03 48 39 D6 73 ?? " +
        "48 8B 3C F0 48 85 FF 74 ?? 8B 5F 78 48 8D 4F 20 FF 15";

    // Signature for a caller loading the global SI allocator singleton before calling si_alloc.
    private const string SiAllocCallerPattern =
        "48 8B 0D ?? ?? ?? ?? 4A 8D 14 ED 00 00 00 00 E8 ?? ?? ?? ??";

    private bool _allocatorProbed;
    private (nint FuncAddr, nint AllocatorPtr, int NumBuckets)? _siAllocator;

    /// <summary>Address of the first entry of <paramref name="list"/> whose key matches, or null.</summary>
    private (nint Begin, nint End, nint Entry)? FindEntry(nint list, ListEntryDef entry)
    {
        var begin = _memory.ReadPointer(list);
        var end = _memory.ReadPointer(list + 8);
        if (begin == 0 || end <= begin || (end - begin) % entry.Stride != 0 || (end - begin) / entry.Stride > MaxEntries)
            return null;
        if (entry.Index is { } index)
            return index >= 0 && index < (end - begin) / entry.Stride ? (begin, end, begin + index * entry.Stride) : null;
        var keyAt = entry.KeyOffsetValue;
        for (var e = begin; e < end; e += entry.Stride)
            if ((long)ReadNumber(e + keyAt, entry.KeyType) == entry.Key) return (begin, end, e);
        return null;
    }

    private (nint FuncAddr, nint AllocatorPtr, int NumBuckets)? ResolveSiAllocator()
    {
        if (_allocatorProbed) return _siAllocator;
        _allocatorProbed = true;
        if (_memory is not IRemoteAllocator || _moduleBase == 0 || _moduleSize <= 0) return null;

        var funcSig = SignatureScanner.Parse(SiAllocPattern);
        var callerSig = SignatureScanner.Parse(SiAllocCallerPattern);
        nint funcAddr = 0;
        var callerRefs = new List<(nint Target, nint GlobalAddr)>();

        var modEnd = _moduleBase + (nint)_moduleSize;
        foreach (var reg in _memory.Regions())
        {
            var lo = Math.Max(reg.Start, _moduleBase);
            var hi = Math.Min(reg.Start + (nint)reg.Size, modEnd);
            if (hi <= lo || reg.Writable) continue;
            var size = (long)(hi - lo);
            const int chunk = 4 * 1024 * 1024;
            var overlap = Math.Max(funcSig.Length, callerSig.Length);
            var buf = new byte[chunk + overlap];
            for (long off = 0; off < size; off += chunk)
            {
                var len = (int)Math.Min(buf.Length, size - off);
                if (len < funcSig.Length) break;
                if (!_memory.Read(lo + (nint)off, buf.AsSpan(0, len))) continue;
                var span = buf.AsSpan(0, len);

                if (funcAddr == 0)
                {
                    var hit = SignatureScanner.IndexOf(span, funcSig);
                    if (hit >= 0) funcAddr = lo + (nint)off + hit;
                }

                // Collect caller references and match against funcAddr after the full scan.
                var pos = 0;
                while (callerRefs.Count < 256 && pos + callerSig.Length <= span.Length)
                {
                    var hit = SignatureScanner.IndexOf(span[pos..], callerSig);
                    if (hit < 0) break;
                    var at = lo + (nint)off + pos + hit;
                    var callDisp = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos + hit + 16, 4));
                    var target = at + 20 + callDisp;
                    if (target >= _moduleBase && target < modEnd)
                    {
                        var gDisp = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos + hit + 3, 4));
                        callerRefs.Add((target, at + 7 + gDisp));
                    }
                    pos += hit + 1;
                }
            }
        }

        if (funcAddr == 0) return null;
        foreach (var globalAddr in callerRefs.Where(r => r.Target == funcAddr).Select(r => r.GlobalAddr).Distinct())
        {
            var allocPtr = _memory.ReadPointer(globalAddr);
            if (allocPtr == 0) continue;
            var hdrOff = _memory.ReadUInt32(allocPtr + 0x30);
            var useSlabs = _memory.ReadByte(allocPtr + 0x34);
            var beg = _memory.ReadPointer(allocPtr + 0x18);
            var end = _memory.ReadPointer(allocPtr + 0x20);
            var buckets = (int)((end - beg) / 8);
            // Only accept the zero-header thread-safe slab allocator we verified live.
            if (hdrOff == 0 && useSlabs == 1 && beg != 0 && end > beg && buckets is >= 1024 and <= 1_000_000)
            {
                _siAllocator = (funcAddr, allocPtr, buckets);
                return _siAllocator;
            }
        }
        return null;
    }

    private static byte[] BuildEntityEntry(ListEntryDef entry, nint ptr)
    {
        var bytes = new byte[entry.Stride];
        BitConverter.TryWriteBytes(bytes.AsSpan((int)entry.ValueOffsetValue), (long)ptr);
        var keyAt = (int)entry.KeyOffsetValue;
        if (entry.KeyType == FieldType.U16)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(keyAt), (ushort)entry.Key);
        else if (entry.KeyType == FieldType.U8)
            bytes[keyAt] = (byte)entry.Key;
        else if (entry.KeyType is FieldType.U32 or FieldType.I32)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(keyAt), (uint)entry.Key);
        if (!string.IsNullOrWhiteSpace(entry.DefaultTail))
        {
            var tailBytes = Convert.FromHexString(entry.DefaultTail);
            tailBytes.CopyTo(bytes.AsSpan(entry.Stride - tailBytes.Length));
        }
        return bytes;
    }

    private object? ReadEntry(nint list, FieldDef field, ListEntryDef entry, ValueKind kind)
    {
        if (FindEntry(list, entry) is not { } found) return null;
        var valueAddr = found.Entry + entry.ValueOffsetValue;
        if (field.Type == FieldType.EntityPtr)
        {
            var ptr = _memory.ReadPointer(valueAddr);
            return ptr != 0 && _byAddress.TryGetValue(ptr, out var e) ? e.Id : null;
        }
        var raw = (long)ReadNumber(valueAddr, field.Type);
        if (entry.NoValue is { } none && raw == none) return null;
        var shown = Math.Round(raw / field.Scale);
        return kind == ValueKind.Money ? (object)(long)shown : (int)shown;
    }

    private void WriteEntry(nint list, FieldDef field, ListEntryDef entry, PropertyDef prop, object? value)
    {
        var found = FindEntry(list, entry);
        var isEntity = field.Type == FieldType.EntityPtr;
        var shouldRemove = isEntity ? value is null : (value is null ? 0 : Values.ToDouble(value)) == 0;
        if (shouldRemove)
        {
            if (found is not { } f) return;
            // Take the entry out: the ones after it move up, and the list ends one entry earlier.
            var tail = (int)(f.End - f.Entry - entry.Stride);
            if (tail > 0) Put(f.Entry, _memory.ReadBytes(f.Entry + entry.Stride, tail));
            Put(f.End - entry.Stride, new byte[entry.Stride]);
            Put(list + 8, BitConverter.GetBytes((long)(f.End - entry.Stride)));
            return;
        }
        if (isEntity)
        {
            var refKind = prop.RefKind ?? throw new InvalidDataException($"{prop.Key} has no reference kind.");
            var ptr = value is int id && Find(refKind, id) is { } refEntity ? refEntity.Address : 0;
            if (ptr == 0) throw new NotSupportedException($"Could not find the target {refKind.ToString().ToLowerInvariant()} for {prop.Label.ToLowerInvariant()}.");
            if (found is { } existing)
            {
                Put(existing.Entry + entry.ValueOffsetValue, BitConverter.GetBytes((long)ptr));
                return;
            }
            var begin = _memory.ReadPointer(list);
            var end = _memory.ReadPointer(list + 8);
            var cap = _memory.ReadPointer(list + 16);
            var entryBytes = BuildEntityEntry(entry, ptr);
            // Fast path: room already exists in the vector.
            if (begin != 0 && end >= begin && cap != 0 && end + entry.Stride <= cap)
            {
                Put(end, entryBytes);
                Put(list + 8, BitConverter.GetBytes((long)(end + entry.Stride)));
                return;
            }
            // Vector is full or empty: allocate a larger block from FM27's own thread-safe slab allocator.
            var oldBytes = begin == 0 && end == 0 ? 0 : (long)(end - begin);
            if (oldBytes < 0 || oldBytes % entry.Stride != 0 || oldBytes / entry.Stride > MaxEntries)
                throw new NotSupportedException($"This record's relation list has an unexpected layout, so {prop.Label.ToLowerInvariant()} was not modified.");
            var newSize = (int)oldBytes + entry.Stride;
            if (_memory is not IRemoteAllocator remoteAlloc || ResolveSiAllocator() is not { } si || newSize <= 0 || newSize >= si.NumBuckets)
                throw new NotSupportedException(
                    $"This record has no {prop.Label.ToLowerInvariant()} slot yet, and the game's allocator could not be resolved safely.");
            var newPtr = remoteAlloc.AllocateViaFunction(si.FuncAddr, si.AllocatorPtr, (nuint)newSize);
            if (newPtr == 0)
                throw new NotSupportedException($"The game's allocator returned null while growing the relation list for {prop.Label.ToLowerInvariant()}.");
            var combined = new byte[newSize];
            if (oldBytes > 0)
                _memory.ReadBytes(begin, (int)oldBytes).CopyTo(combined, 0);
            entryBytes.CopyTo(combined, (int)oldBytes);
            _memory.WriteChecked(newPtr, combined);
            // Swap (begin, end, cap) in one 24-byte write; leave the old slab block unfreed to avoid concurrent-reader UAF.
            var hdr = new byte[24];
            BinaryPrimitives.WriteInt64LittleEndian(hdr.AsSpan(0, 8), newPtr);
            BinaryPrimitives.WriteInt64LittleEndian(hdr.AsSpan(8, 8), newPtr + newSize);
            BinaryPrimitives.WriteInt64LittleEndian(hdr.AsSpan(16, 8), newPtr + newSize);
            Put(list, hdr);
            return;
        }
        var amount = value is null ? 0 : Values.ToDouble(value);
        if (found is not { } at)
            throw new NotSupportedException(
                $"This contract has no {prop.Label.ToLowerInvariant()} to change, and adding one needs room the game's list may not have.");
        WriteNumber(at.Entry + (nint)GameDefinition.ParseOffset(entry.ValueOffset), field, amount * field.Scale);
    }
}
