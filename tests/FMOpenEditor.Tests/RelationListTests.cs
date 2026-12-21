using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Definitions;
using FMOpenEditor.Core.Memory;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Tests;

public class RelationListTests
{
    private const nint Module = 0x10000;
    private const nint Heap = 0x20000;
    private const nint AllocFunc = Module + 0x200;
    private const nint AllocGlobal = Module + 0x900;
    private const nint AllocObj = Heap + 0x5000;
    private const nint AllocBuckets = Heap + 0x6000;

    private sealed class AllocFakeMemory : IMemoryAccess, IRemoteAllocator
    {
        public FakeMemory Inner { get; } = new();
        public nint NextAlloc { get; set; } = Heap + 0x9000;
        public List<(nint Func, nint Arg0, nuint Size)> Calls { get; } = [];

        public bool Read(nint address, Span<byte> buffer) => Inner.Read(address, buffer);
        public bool Write(nint address, ReadOnlySpan<byte> data) => Inner.Write(address, data);
        public IEnumerable<MemoryRegion> Regions() => Inner.Regions();

        public nint AllocateViaFunction(nint funcAddr, nint arg0, nuint size)
        {
            Calls.Add((funcAddr, arg0, size));
            var ptr = NextAlloc;
            NextAlloc += (nint)((size + 15) & ~(nuint)15);
            return ptr;
        }
    }

    private static (AllocFakeMemory Mem, LiveDatabase Db, Entity Player, Entity England, Entity Spain, nint VecHeader) Build()
    {
        var afm = new AllocFakeMemory();
        var m = afm.Inner;
        m.Map(Module, 0x1000, writable: false).Map(Heap, 0x10000);

        // si_alloc signature at AllocFunc.
        var sigBytes = SignatureScanner.Parse(
            "56 57 53 48 83 EC 20 48 89 D6 80 79 34 01 75 3B " +
            "48 8B 41 18 48 8B 51 20 48 29 C2 48 C1 FA 03 48 39 D6 73 27 " +
            "48 8B 3C F0 48 85 FF 74 1E 8B 5F 78 48 8D 4F 20 FF 15");
        m.Bytes(AllocFunc, sigBytes.Select(b => b ?? 0).ToArray());

        // Caller pattern at Module + 0x400: mov rcx, [rip+disp]; lea rdx, [r13*8+0]; call AllocFunc.
        var caller = Module + 0x400;
        m.Bytes(caller, 0x48, 0x8B, 0x0D);
        m.I32(caller + 3, (int)(AllocGlobal - (caller + 7)));
        m.Bytes(caller + 7, 0x4A, 0x8D, 0x14, 0xED, 0x00, 0x00, 0x00, 0x00, 0xE8);
        m.I32(caller + 16, (int)(AllocFunc - (caller + 20)));

        // Global SI allocator singleton metadata (hdrOff=0, useSlabs=1, 4097 buckets).
        m.I64(AllocGlobal, AllocObj);
        m.I64(AllocObj + 0x18, AllocBuckets);
        m.I64(AllocObj + 0x20, AllocBuckets + 4097 * 8);
        m.I32(AllocObj + 0x30, 0);
        m.Bytes(AllocObj + 0x34, 1);

        // People root (1 player) and Nations root (2 nations).
        m.I64(Module + 0x800, Heap);
        m.I64(Module + 0x808, Heap + 0x100);
        m.I64(Heap, Heap + 0x1000);
        m.I64(Heap + 8, Heap + 0x1008);
        var playerAddr = Heap + 0x2000;
        m.I64(Heap + 0x1000, playerAddr);

        m.I64(Heap + 0x100, Heap + 0x1100);
        m.I64(Heap + 0x108, Heap + 0x1110);
        var engAddr = Heap + 0x2200;
        var espAddr = Heap + 0x2300;
        m.I64(Heap + 0x1100, engAddr);
        m.I64(Heap + 0x1108, espAddr);
        m.I32(engAddr, 139);
        m.I32(espAddr, 150);

        // Player's relation vector header at player + 0x78: 1 unrelated entry, FULL (end == cap).
        var vecHdr = Heap + 0x3000;
        var vecBuf = Heap + 0x3100;
        m.I32(playerAddr, 1);
        m.I64(playerAddr + 0x68, engAddr);
        m.I64(playerAddr + 0x78, vecHdr);
        m.I64(vecHdr + 0, vecBuf);
        m.I64(vecHdr + 8, vecBuf + 16);
        m.I64(vecHdr + 16, vecBuf + 16);
        // Existing unrelated entry (kind=0x08, rtype=0x46 -> TrainedInNation = England).
        m.I64(vecBuf + 0, engAddr);
        m.I16(vecBuf + 0xA, 0x4608);
        m.Bytes(vecBuf + 0xC, 0x02, 0xFF, 0x00, 0xFF);

        var def = new GameDefinition
        {
            Game = "Test",
            Version = "1",
            Roots = new()
            {
                ["People"] = new() { ModuleOffset = $"0x{0x800:X}", Deref = ["0x0"] },
                ["Nations"] = new() { ModuleOffset = $"0x{0x808:X}", Deref = ["0x0"] },
            },
            Collections = new()
            {
                ["Player"] = new() { Root = "People", Layout = CollectionLayout.PointerRange },
                ["Nation"] = new() { Root = "Nations", Layout = CollectionLayout.PointerRange },
            },
            Structs = new()
            {
                ["Player"] = new()
                {
                    ["Id"] = new() { Offset = "0x0", Type = FieldType.I32 },
                    ["Nation"] = new() { Offset = "0x68", Type = FieldType.EntityPtr },
                    ["SecondNation"] = new()
                    {
                        Path = ["0x78"],
                        Offset = "0x0",
                        Type = FieldType.EntityPtr,
                        Entry = new()
                        {
                            Stride = 16,
                            KeyOffset = "0xA",
                            KeyType = FieldType.U16,
                            Key = 0x0908,
                            ValueOffset = "0x0",
                            DefaultTail = "645000FF",
                        },
                    },
                    ["TrainedInNation"] = new()
                    {
                        Path = ["0x78"],
                        Offset = "0x0",
                        Type = FieldType.EntityPtr,
                        Entry = new()
                        {
                            Stride = 16,
                            KeyOffset = "0xA",
                            KeyType = FieldType.U16,
                            Key = 0x4608,
                            ValueOffset = "0x0",
                            DefaultTail = "02FF00FF",
                        },
                    },
                },
                ["Nation"] = new()
                {
                    ["Id"] = new() { Offset = "0x0", Type = FieldType.I32 },
                },
            },
        };

        var db = new LiveDatabase(afm, def, Module, 0x1000, "test");
        return (afm, db, db.Find(EntityKind.Player, 1)!, db.Find(EntityKind.Nation, 139)!, db.Find(EntityKind.Nation, 150)!, vecHdr);
    }

    [Fact]
    public void Adding_second_nation_to_full_relation_vector_grows_via_game_allocator_and_undoes_cleanly()
    {
        var (mem, db, player, england, spain, vecHdr) = Build();
        Assert.Equal(england.Id, db.Read(player, "TrainedInNation"));
        Assert.Null(db.Read(player, "SecondNation"));

        var oldBegin = mem.Inner.ReadPointer(vecHdr);
        db.StartRecording();
        db.Write(player, "SecondNation", spain.Id);
        var patches = db.StopRecording();

        // Allocated exact 32 bytes from FM27's resolved SI allocator singleton.
        Assert.Single(mem.Calls);
        Assert.Equal((AllocFunc, AllocObj, (nuint)32), mem.Calls[0]);

        // Both old TrainedInNation and new SecondNation exist in the grown vector.
        Assert.Equal(england.Id, db.Read(player, "TrainedInNation"));
        Assert.Equal(spain.Id, db.Read(player, "SecondNation"));
        var newBegin = mem.Inner.ReadPointer(vecHdr);
        var newEnd = mem.Inner.ReadPointer(vecHdr + 8);
        var newCap = mem.Inner.ReadPointer(vecHdr + 16);
        Assert.NotEqual(oldBegin, newBegin);
        Assert.Equal(32, newEnd - newBegin);
        Assert.Equal(newEnd, newCap);

        // Verify tail bytes on the newly appended entry (64 50 00 FF).
        var tail = mem.Inner.ReadBytes(newBegin + 16 + 12, 4);
        Assert.Equal(new byte[] { 0x64, 0x50, 0x00, 0xFF }, tail);

        // Undo reverts the vector header back to the untouched original buffer.
        db.Revert(patches);
        Assert.Equal(oldBegin, mem.Inner.ReadPointer(vecHdr));
        Assert.Equal(england.Id, db.Read(player, "TrainedInNation"));
        Assert.Null(db.Read(player, "SecondNation"));
    }

    [Fact]
    public void Editing_and_removing_existing_relation_entry_works_in_place_without_allocating()
    {
        var (mem, db, player, _, spain, _) = Build();
        db.Write(player, "TrainedInNation", spain.Id);
        Assert.Empty(mem.Calls);
        Assert.Equal(spain.Id, db.Read(player, "TrainedInNation"));

        db.Write(player, "TrainedInNation", null);
        Assert.Empty(mem.Calls);
        Assert.Null(db.Read(player, "TrainedInNation"));
    }
}
