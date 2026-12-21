# FM27 Nationality / Second Nationality / Homegrown Notes

Live-verified against FM27 (`game_plugin.dll` `27.0.1`, pid `103399`, 251 nations, 23,405 clubs, 69,886 players, 33,107 non-players).

## Scripts in this folder

- `probe.py`: Fast single-pass RTTI vtable census (~1.3s total) over writable anonymous heap regions. Saves caches to `cache/`.
- `inspect_person.py`: Scans `db::ACTUAL_PLAYER` / `db::PERSON` direct pointers, 1-level dereferences, and `(begin, end)` vectors.
- `inspect_relations.py`: Decodes the `db::PERSON + 0x78` relation vector and groups entries targeting `db::NATION` and `db::CLUB`.

## Confirmed offsets (relative to `db::PERSON = db::ACTUAL_PLAYER + 0x288`)

| Field | Location | Confidence |
| --- | --- | --- |
| `Nation` (primary) | `person + 0x68` (`db::NATION*`) | **Confirmed** (69,886 / 69,886 players) |
| `Club` (current/last) | `person + 0x108` (`db::CLUB*`) | High (14,433 / 15,000 sampled players) |
| Relations holder | `person + 0x78` (ptr to `{ begin, end, cap }`) | **Confirmed** (16-byte entries) |

## `person + 0x78` relation entry layout (16 bytes)

```text
+0x00  u64  entityPtr   (db::NATION* when kind=0x08, db::CLUB* when kind=0x01)
+0x08  u16  value       (0 for most types; integer count for rtype=0x7C)
+0x0A  u8   kind        (0x08 = NATION, 0x01 = CLUB)
+0x0B  u8   rtype       (relation type)
+0x0C  u8   bC          (e.g. 0x64 = 100 or 0x0F = 15 for second nation)
+0x0D  u8   bD          (e.g. 0x50 / 0x55 / 0x5B / 0x00)
+0x0E  u8   bE          (usually 0x00)
+0x0F  u8   bF          (usually 0xFF)
```

## Observed `NATION` relation types (`kind = 0x08`, 25,000 sampled players)

| `rtype` | Count | Same as `person+0x68` | Diff from `person+0x68` | Top `+0xC..+0xF` | Likely meaning |
| --- | ---: | ---: | ---: | --- | --- |
| `0x09` | 9,527 | **0** | **9,527** | `(0x64,0x50,0x00,0xFF)` (6,423), `(0x64,0x55,0x00,0xFF)` (2,085), `(0x0F,0x00,0x00,0xFF)` (641) | **Second nationality** (never equals primary) |
| `0x46` | 27,026 | 20,525 | 6,501 | `(0x01,0xFF,0x00,0xFF)` (20,270), `(0x02,0xFF,0x00,0xFF)` (3,248), `(0x03,0xFF,0x00,0xFF)` (2,726) | Candidate: nation status / trained-in-nation (needs verification against known player) |
| `0x0E` | 2,172 | 722 | 1,450 | `(0x64,0x50,0x00,0xFF)` (2,172) | Candidate: declared / secondary eligibility |
| `0x7C` | 1,749 | 630 | 1,119 | `(0x00,0xFF,0x00,0xFF)` (1,749), `+0x8` = 2, 3, 4, 5... | Candidate: days/count/years-based nation relation |

## Observed `CLUB` relation types (`kind = 0x01`, 10,000 sampled players)

- `0x48`: 11,832
- `0x6A`: 8,980
- `0x03`: 5,782
- `0x69`: 2,284
- `0x04`: 963

## Verified against in-game screenshots

Both players confirmed **live in pid `103399`** (both Las Palmas youth intake, in-game year `2034`, age `16`):

- **Christian Moses** (`obj=0x284631d30`, `person=0x284631fb8`, DOB `2018-09-17`)
  - Primary `person + 0x68` = **Nigeria**
  - Relation `[0]` in `person + 0x78` = `NATION(Spain)`, `kind=0x08`, `rtype=0x09` (`u16@+0xA = 0x0908 = 2312`), `tail=(0x64, 0x50, 0x00, 0xFF)`
  - Relation `[7]` = `NATION(Spain)`, `rtype=0x46`, `tail=(0x02, 0xFF, 0x00, 0xFF)`
  - Relations `[6],[8]` = `CLUB(Las Palmas)`, `rtype=0x48`, `tail=(0x08/0x02, 0xFF, 0x00, 0xFF)`
  - Relation `[11]` = `CLUB(Las Palmas)`, `rtype=0x6A`, `tail=(0x03, 0x22, 0x09, 0xFF)`
  - `vec[0]` used/cap: `208 / 288` (5 spare slots)
- **Diego Martínez** (`obj=0x2846333e0`, `person=0x284633668`, DOB `2018-03-23`)
  - Primary `person + 0x68` = **Argentina**
  - Relation `[6]` in `person + 0x78` = `NATION(Spain)`, `kind=0x08`, `rtype=0x09` (`u16@+0xA = 0x0908 = 2312`), `tail=(0x0F, 0x00, 0x00, 0xFF)`
  - Relation `[1]` = `NATION(Spain)`, `rtype=0x46`, `tail=(0x01, 0xFF, 0x00, 0xFF)`
  - Relations `[2],[3]` = `CLUB(Las Palmas)`, `rtype=0x48`, `tail=(0x02/0x08, 0xFF, 0x00, 0xFF)`
  - Relation `[9]` = `CLUB(Burgos)` (on loan at Burgos), `rtype=0x6A`, `tail=(0x09, 0x22, 0x0B, 0xFF)`
  - `vec[0]` used/cap: `160 / 160` (0 spare slots — edit/remove works in place; adding needs reallocation)

### `rtype = 0x46` (`NATION`) & `rtype = 0x48` (`CLUB`) breakdown (20,000 players)

- `0x46` `tail[0]`: `0x01` (19,331), `0x03` (2,087), `0x02` (917), `0x0C` (253), `0x06` (165), `0x0B` (17).
- `0x48` `tail[0]`: `0x01` (17,365), `0x0A` (2,831), `0x05` (2,423), `0x02` (1,661), `0x07` (204), `0x08` (63), `0x0B` (47).
- `0x6A` points to Burgos for Diego Martínez (who is **on loan at Burgos**), so `0x6A` is likely not homegrown.

- **Pedro Lago** (`obj=0x283d1f310`, `person=0x283d1f598`, U21 apps=6, goals=8)
  - Primary `person + 0x68` = **Spain**
  - No `SecondNation` (`0x0908`) entry (UI: *No current eligibility*)
  - Relation `[10]` = `NATION(Spain)`, `kind=0x08`, `rtype=0x46` (`u16@+0xA = 0x4608 = 17928`), `tail=(0x02, 0xFF, 0x00, 0xFF)` (UI: **Nation Trained In: Spain — Homegrown 15-21, Fully Eligible**)
  - Relation `[11]` = `CLUB(Las Palmas)`, `kind=0x01`, `rtype=0x48` (`u16@+0xA = 0x4801 = 18433`), `tail=(0x01, 0xFF, 0x00, 0xFF)` (UI: **Club Trained In: Las Palmas — Homegrown 15-21, Fully Eligible**)
  - Relation `[12]` = `CLUB(Las Palmas)`, `kind=0x01`, `rtype=0x48`, `tail=(0x08, 0xFF, 0x00, 0xFF)`
  - `vec[0]` used/cap: `368 / 528` (10 spare slots)

## Status in `FMOpenEditor`

- `Nation` (`person + 0x68`) marked `verified: true` in `definitions/fm27-27.0.1.json`.
- `SecondNation` wired via `path: ["0x78"]`, `key: 2312` (`0x0908`), `defaultTail: "645000FF"`, marked `verified: true`.
- `TrainedInNation` wired via `path: ["0x78"]`, `key: 17928` (`0x4608`), `defaultTail: "02FF00FF"`, marked `verified: true`.
- `TrainedAtClub` wired via `path: ["0x78"]`, `key: 18433` (`0x4801`), `defaultTail: "01FF00FF"`, marked `verified: true`.
- `GameDefinition.cs` (`ListEntryDef.DefaultTail`) and `LiveDatabase.Lists.cs` updated to support `FieldType.EntityPtr` in list entries (read, edit in-place, remove on null, and append).
- When `end + stride > cap` (97.9% of players) or the vector is empty, `LiveDatabase.Lists.cs` resolves FM27's own thread-safe lock-free `SLIST` slab allocator (`si_alloc`, RVA `0xB18D0`, singleton global RVA `0x58C9590`) **by byte signature** and calls it via `CreateRemoteThread` (`ProcessMemory.AllocateViaFunction`) with exact `size = oldBytes + stride` (so `cap - begin` matches the slab bucket on future frees). The old buffer is left unfreed to prevent concurrent-reader UAF, and swapping `(begin, end, cap)` in one 24-byte `Put` makes Undo revert cleanly.
- Verified with `RelationListTests` (94/94 unit tests passing).

## Save-load speed findings (`27.2.1`, pid `103399`)

1. **RTTI sections:** All 22 definition classes have TypeDescriptors in `.srdata` (`0.5 MB`) and COLs/vtables in `.link` (`12 MB`). Previously `ModuleImage.Load` read **397.7 MB** single-threaded across Wine (including 298 MB `.impdata` `rwxp` and 76 MB code) and scanned **1.23 GB** byte-by-byte. Now `RttiScanner` reads only `.srdata` + `.link` (**13 MB**, parallel) and caches validated RVAs in `%LOCALAPPDATA%/FMOpenEditor/rtti-cache/`.
2. **Heap scan:** `RttiScanner.FindInstances` now splits large regions into balanced 8 MB chunks across cores and uses `Vector256<ulong>` SIMD range checks over `MemoryMarshal.Cast<byte, ulong>`.
3. **Record Id & sort reads:** `LiveDatabase.Refresh()` (~282k entities) and `SearchEngine.Run()` (`ReadMany`, e.g. 69,886 player `CurrentAbility` values) now use parallel 256 KB sliding-window reads (~1,200 / ~66 bulk reads instead of ~282k / ~70k individual Wine syscalls).
4. **Discovered `db::DATABASE` vectors** at `0x12e398fc0` (referenced via `mod+0x58ccc28`), holding contiguous `std::vector<T*>` arrays for 16 of 18 collections (`CONTINENT`, `CURRENCY_RECORD`, `LANGUAGE`, `CITY` 58,475, `INJURY`, `COMP` 8,339, `LOCAL_REGION`, `AWARD`, `MEDIA_SOURCE`, `CLUB` 23,866 incl. 462 `LEAGUE_BODY_CLUB`, `NATION` 251, `DERBY`, `STADIUM` 28,287, `STAGE_NAME`, `NATIONAL_TEAM` 50,631, `WEATHER`). `PLAYER`/`NON_PLAYER` master list not yet located (so the single fast SIMD heap pass remains necessary for `Player`/`Staff`/`ContractPool`/`Selections`).
