#!/usr/bin/env python3
"""Fast Linux/Proton RTTI census + pointer field discovery for FM27 db:: classes.

Finds db::NATION, db::ACTUAL_PLAYER, db::ACTUAL_NON_PLAYER, and db::CLUB instances
in a single pass over writable anonymous memory regions, then reports which offsets
on player records consistently point to NATION or CLUB objects.
"""
import os
import pickle
import struct
import sys
import time
from collections import Counter
from pathlib import Path

import numpy as np

DLL = os.path.expanduser(
    "~/.local/share/Steam/steamapps/common/Football Manager 27/"
    "fm_Data/Plugins/x86_64/game_plugin.dll"
)
HERE = Path(__file__).resolve().parent
CACHE_DIR = HERE / "cache"


def find_fm_pid():
    for entry in Path("/proc").iterdir():
        if not entry.name.isdigit():
            continue
        try:
            cmd = (entry / "cmdline").read_bytes().decode("utf-8", "ignore")
        except OSError:
            continue
        if "Football Manager 27" in cmd and "fm.exe" in cmd and "steam.exe" not in cmd:
            if "proton" in cmd or "reaper" in cmd or "supervisor" in cmd or "srt-bwrap" in cmd:
                continue
            return int(entry.name)
    raise SystemExit("FM27 (fm.exe) process not found")


class Proc:
    def __init__(self, pid):
        self.pid = pid
        self.mem = os.open(f"/proc/{pid}/mem", os.O_RDONLY)
        self.base = None
        for line in open(f"/proc/{pid}/maps"):
            if "game_plugin.dll" in line and "r--p" in line:
                self.base = int(line.split("-")[0], 16)
                break
        if not self.base:
            raise SystemExit(f"game_plugin.dll not mapped in pid {pid}")
        print(f"pid={pid} game_plugin base={self.base:#x}", flush=True)

    def close(self):
        os.close(self.mem)

    def read(self, addr, size):
        try:
            return os.pread(self.mem, size, addr)
        except OSError:
            return b""

    def heap_regions(self):
        """Yield (lo, hi, perms) for writable anonymous/heap regions only."""
        for line in open(f"/proc/{self.pid}/maps"):
            parts = line.split()
            if len(parts) < 2:
                continue
            perms = parts[1]
            if "r" not in perms or "w" not in perms:
                continue
            # Skip file-backed mappings (pathname starts with '/') unless [heap]/[anon...]
            if len(parts) >= 6 and parts[5].startswith("/"):
                continue
            lo, hi = (int(x, 16) for x in parts[0].split("-"))
            if hi <= lo:
                continue
            yield lo, hi, perms


class PE:
    def __init__(self, path):
        self.raw = Path(path).read_bytes()
        pe = struct.unpack_from("<I", self.raw, 0x3C)[0]
        nsec = struct.unpack_from("<H", self.raw, pe + 6)[0]
        opt = struct.unpack_from("<H", self.raw, pe + 20)[0]
        self.imagebase = struct.unpack_from("<Q", self.raw, pe + 24 + 24)[0]
        self.secs = []
        o = pe + 24 + opt
        for _ in range(nsec):
            name = self.raw[o : o + 8].rstrip(b"\0").decode("ascii", "replace")
            vs, va, rs, ro = struct.unpack_from("<IIII", self.raw, o + 8)
            self.secs.append((name, va, vs, ro, rs))
            o += 40

    def rva(self, off):
        for _, va, _, ro, rs in self.secs:
            if ro <= off < ro + rs:
                return va + off - ro
        return None


def demangle(m):
    b = m[4:]
    if b.endswith("@@"):
        b = b[:-2]
    if "?" in b or "$" in b:
        return b
    return "::".join(reversed([x for x in b.split("@") if x]))


def rtti(pe, target_names):
    """Find vtables only for target_names using a single vectorized pass over PE sections."""
    raw = pe.raw
    tds = {}
    pos = 0
    while True:
        i = raw.find(b".?A", pos)
        if i < 0:
            break
        pos = i + 1
        if raw[i + 3 : i + 4] not in (b"V", b"U"):
            continue
        e = raw.find(b"\0", i, i + 600)
        if e < 0 or raw[e - 2 : e] != b"@@":
            continue
        name = demangle(raw[i:e].decode("ascii", "replace"))
        if name not in target_names:
            continue
        r = pe.rva(i - 16)
        if r is not None:
            tds[r] = name

    cols = {}
    for _, va, _, ro, rs in pe.secs:
        if rs < 64:
            continue
        a = np.frombuffer(raw, dtype="<u4", count=rs // 4, offset=ro)
        idx = np.nonzero(a[:-5] == 1)[0]
        ok = a[idx + 5] == (va + idx * 4)
        for i in idx[ok]:
            td = int(a[i + 3])
            if td in tds:
                cols[pe.imagebase + va + int(i) * 4] = (tds[td], int(a[i + 1]))

    out = {}
    if not cols:
        return out
    needles = np.array(sorted(cols.keys()), dtype="<u8")
    for _, va, _, ro, rs in pe.secs:
        if rs < 16:
            continue
        a = np.frombuffer(raw, dtype="<u8", count=rs // 8, offset=ro)
        mask = np.isin(a, needles)
        if mask.any():
            for i in np.nonzero(mask)[0]:
                col_abs = int(a[i])
                name, off = cols[col_abs]
                out.setdefault(name, []).append((pe.imagebase + va + int(i) * 8 + 8, off))
    return out


def census_all(proc, targets, chunk=16 * 1024 * 1024):
    """targets: list of (label, runtime_vtable, obj_off). Single pass over heap."""
    vt_map = {np.uint64(vt): (label, off) for label, vt, off in targets}
    vt_arr = np.array(sorted(vt_map.keys()), dtype="<u8")
    hits = {label: [] for label, _, _ in targets}

    t0 = time.monotonic()
    regions = list(proc.heap_regions())
    total_bytes = sum(hi - lo for lo, hi, _ in regions)
    print(f"Scanning {len(regions)} writable anon regions ({total_bytes / 1e9:.2f} GB)...", flush=True)

    scanned = 0
    for lo, hi, _ in regions:
        addr = lo
        while addr < hi:
            n = min(hi - addr, chunk)
            data = proc.read(addr, n)
            if data and len(data) >= 8:
                usable = len(data) & ~7
                arr = np.frombuffer(data, dtype="<u8", count=usable // 8)
                # Fast vectorized check: np.isin with sorted target list (tiny array)
                mask = np.isin(arr, vt_arr)
                if mask.any():
                    idxs = np.nonzero(mask)[0]
                    for i in idxs:
                        val = arr[i]
                        label, obj_off = vt_map[val]
                        hits[label].append(addr + int(i) * 8 - obj_off)
            scanned += n
            addr += n

    dt = time.monotonic() - t0
    print(f"Scanned {scanned / 1e9:.2f} GB in {dt:.1f}s", flush=True)
    return hits


def analyze_player_pointers(proc, nations, clubs, players, span=0x400):
    nation_set = set(nations)
    club_set = set(clubs)
    nation_hits = Counter()
    club_hits = Counter()
    checked = 0

    for base in players:
        d = proc.read(base, span)
        if not d or len(d) < span:
            continue
        checked += 1
        for off in range(0, span, 8):
            v = struct.unpack_from("<Q", d, off)[0]
            if v in nation_set:
                nation_hits[off] += 1
            elif v in club_set:
                club_hits[off] += 1

    print(f"\nplayers fully readable (span=0x{span:X}): {checked}/{len(players)}")
    print("offsets pointing to NATION (offset: count):")
    for off, c in nation_hits.most_common(20):
        print(f"  0x{off:X}: {c}")
    print("offsets pointing to CLUB (offset: count):")
    for off, c in club_hits.most_common(20):
        print(f"  0x{off:X}: {c}")

    print("\nnegative offsets (before db::PERSON, e.g. db::PLAYING_DATA -0x140..0):")
    neg_nation = Counter()
    neg_club = Counter()
    neg_span = 0x160
    for base in players[:5000]:
        d = proc.read(base - neg_span, neg_span)
        if not d or len(d) < neg_span:
            continue
        for i in range(0, neg_span, 8):
            v = struct.unpack_from("<Q", d, i)[0]
            off = i - neg_span
            if v in nation_set:
                neg_nation[off] += 1
            elif v in club_set:
                neg_club[off] += 1
    for off, c in neg_nation.most_common(10):
        print(f"  NATION -0x{-off:X}: {c}")
    for off, c in neg_club.most_common(10):
        print(f"  CLUB   -0x{-off:X}: {c}")


def main():
    pid = int(sys.argv[1]) if len(sys.argv) > 1 else find_fm_pid()
    wanted = [
        ("NATION", "db::NATION", 0x0),
        ("PLAYER", "db::ACTUAL_PLAYER", 0x288),
        ("CLUB", "db::CLUB", 0x0),
        ("NON_PLAYER", "db::ACTUAL_NON_PLAYER", 0x100),
    ]
    t0 = time.monotonic()
    pe = PE(DLL)
    cl = rtti(pe, {cls for _, cls, _ in wanted})
    print(f"RTTI parsed in {time.monotonic() - t0:.2f}s", flush=True)
    for label, cls, off in wanted:
        entries = cl.get(cls, [])
        print(f"{cls}: {[(hex(v), hex(o)) for v, o in entries[:4]]}", flush=True)

    proc = Proc(pid)
    try:
        delta = proc.base - pe.imagebase
        targets = []
        for label, cls, want_off in wanted:
            entries = [e for e in cl.get(cls, []) if e[1] == want_off] or cl.get(cls, [])[:1]
            if not entries:
                print(f"WARN: no vtable found for {cls}")
                continue
            vt_file, obj_off = entries[0]
            targets.append((label, vt_file + delta, obj_off))

        hits = census_all(proc, targets)
        CACHE_DIR.mkdir(parents=True, exist_ok=True)
        for label, addrs in hits.items():
            uniq = sorted(set(addrs))
            print(f"{label}: {len(uniq)} instances")
            with open(CACHE_DIR / f"fm_{label.lower()}.pkl", "wb") as f:
                pickle.dump(uniq, f)

        if hits.get("NATION") and hits.get("PLAYER"):
            analyze_player_pointers(
                proc,
                sorted(set(hits["NATION"])),
                sorted(set(hits.get("CLUB", []))),
                sorted(set(hits["PLAYER"])),
            )
    finally:
        proc.close()


if __name__ == "__main__":
    main()
