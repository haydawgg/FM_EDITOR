using System.Buffers.Binary;
using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Definitions;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Tests;

public class GameDateTests
{
    [Fact]
    public void LiveDatabase_reads_GameDate_with_upper_flag_bits_and_computes_age_at_in_game_date()
    {
        const nint modBase = 0x10000;
        const nint heap = 0x20000;
        const nint gameDateAddr = modBase + 0x200;
        const nint peopleVec = heap + 0x100;
        const nint peopleBuf = heap + 0x200;
        const nint playerAddr = heap + 0x300;

        var mem = new FakeMemory();
        mem.Map(modBase, 0x1000, writable: false).Map(heap, 0x1000);

        // Live FM27 packed date observed in game: 0x07f3822a => year 2035, day-of-year 42 (2035-02-11), upper bits 0x8200.
        var dateBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(dateBytes, 0x07f3822a);
        mem.Write(gameDateAddr, dateBytes);

        // Player vector with one player born 2018-03-23 => 16 on 2035-02-11 (not 8 on 2026-12-21!).
        mem.I64(modBase + 0x800, peopleVec);
        mem.I64(peopleVec + 0, peopleBuf);
        mem.I64(peopleVec + 8, peopleBuf + 8);
        mem.I64(peopleBuf, playerAddr);
        mem.I32(playerAddr + 0xC, 1);

        var dobBytes = new byte[4];
        var dob = new DateOnly(2018, 3, 23);
        BinaryPrimitives.WriteUInt16LittleEndian(dobBytes, (ushort)dob.DayOfYear);
        BinaryPrimitives.WriteUInt16LittleEndian(dobBytes.AsSpan(2), (ushort)dob.Year);
        mem.Write(playerAddr + 0x88, dobBytes);

        var def = new GameDefinition
        {
            Game = "FM27",
            Version = "test",
            DateDayBase = 1,
            GameDateRoot = "GameDate",
            GameDate = new FieldDef { Offset = "0x0", Type = FieldType.FmDate, Verified = true },
            Roots = new()
            {
                ["GameDate"] = new RootDef { ModuleOffset = "0x200" },
                ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] },
            },
            Collections = new()
            {
                ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerRange },
            },
            Structs = new()
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["DateOfBirth"] = new FieldDef { Offset = "0x88", Type = FieldType.FmDate },
                },
            },
        };

        using var db = new LiveDatabase(mem, def, modBase, 0x1000, "test");
        Assert.Equal(new DateOnly(2035, 2, 11), db.GameDate);

        using var session = new EditorSession(db);
        var player = session.GetAll(EntityKind.Player).Single();
        Assert.Equal(16, session.Read(player, "Age"));

        // Verify Refresh() invalidates the cached GameDate and picks up a newly advanced day.
        BinaryPrimitives.WriteUInt32LittleEndian(dateBytes, 0x07f30000u | (uint)new DateOnly(2035, 3, 23).DayOfYear);
        mem.Write(gameDateAddr, dateBytes);
        db.Refresh();
        Assert.Equal(new DateOnly(2035, 3, 23), db.GameDate);
        Assert.Equal(17, session.Read(player, "Age"));
    }
}
