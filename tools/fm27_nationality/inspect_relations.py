#!/usr/bin/env python3
"""Decode db::PERSON+0x78 (relations container) across live FM27 players.

Checks what pointer/container lives at person+0x78, catalogs every entry pointing to
a db::NATION or db::CLUB, and groups them by their type bytes (+0xA, +0xB, etc.).
"""
import pickle
import struct
import sys
from collections import Counter, defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from probe import Proc, find_fm_pid

CACHE_DIR = Path(__file__).resolve().parent / "cache"
PERSON_OFF = 0x288


def main():
    pid = int(sys.argv[1]) if len(sys.argv) > 1 else find_fm_pid()
    nations = set(pickle.load(open(CACHE_DIR / "fm_nation.pkl", "rb")))
    clubs = set(pickle.load(open(CACHE_DIR / "fm_club.pkl", "rb")))
    players = pickle.load(open(CACHE_DIR / "fm_player.pkl", "rb"))
    print(f"Loaded {len(nations)} nations, {len(clubs)} clubs, {len(players)} players")

    p = Proc(pid)
    try:
        # 1. Inspect raw structure of what person+0x78 points to
        print("\n=== First 5 non-null person+0x78 headers ===")
        shown = 0
        for obj in players:
            hdr_ptr = struct.unpack("<Q", p.read(obj + PERSON_OFF + 0x78, 8))[0]
            if not hdr_ptr:
                continue
            hdr = p.read(hdr_ptr, 0x40)
            if not hdr or len(hdr) < 0x40:
                continue
            qs = struct.unpack("<8Q", hdr)
            print(f"player={obj:#x} +0x78={hdr_ptr:#x}: " + " ".join(f"{q:#x}" for q in qs))
            # Check if qs[0]..qs[1] looks like a vector of entries
            for idx in (0, 1, 2, 3, 4):
                b, e = qs[idx], qs[idx + 1]
                if 0x10000 < b < e <= b + 0x800 and (e - b) <= 0x800:
                    blob = p.read(b, min(e - b, 0x100))
                    if blob:
                        n_show = min(len(blob), 0x80)
                        print(f"  vec[{idx}..{idx+1}] len={e-b:#x}: {blob[:n_show].hex()}")
            shown += 1
            if shown >= 5:
                break

        # 2. Scan first 10,000 players for entries inside +0x78 pointing to NATION/CLUB
        # First detect which (begin, end) slots hold the vector
        nat_by_type = Counter()
        club_by_type = Counter()
        nat_examples = defaultdict(list)
        club_examples = defaultdict(list)
        vec_slot_counts = Counter()

        for obj in players[:10000]:
            hdr_ptr = struct.unpack("<Q", p.read(obj + PERSON_OFF + 0x78, 8))[0]
            if not hdr_ptr:
                continue
            hdr = p.read(hdr_ptr, 0x40)
            if not hdr or len(hdr) < 0x40:
                continue
            qs = struct.unpack("<8Q", hdr)
            for idx in range(0, 7):
                b, e = qs[idx], qs[idx + 1]
                if not (0x10000 < b < e <= b + 0x1000):
                    continue
                bl = e - b
                # Try stride 0x10 (16 bytes) and 0x18 (24 bytes)
                if bl % 0x10 != 0 and bl % 0x18 != 0:
                    continue
                blob = p.read(b, bl)
                if not blob or len(blob) != bl:
                    continue
                # Auto-detect whether pointers at +0x0 hit nations/clubs
                found_any = False
                for stride in (0x10, 0x18, 0x8):
                    if bl % stride != 0:
                        continue
                    for off in range(0, bl, stride):
                        ptr = struct.unpack_from("<Q", blob, off)[0]
                        if ptr in nations or ptr in clubs:
                            found_any = True
                            entry = blob[off : off + stride]
                            # Check bytes at +0x8..+0xC
                            b8, b9, ba, bb = entry[8:12] if len(entry) >= 12 else (0, 0, 0, 0)
                            key = (idx, stride, ba, bb)
                            if ptr in nations:
                                nat_by_type[key] += 1
                                if len(nat_examples[key]) < 2:
                                    nat_examples[key].append((obj, entry.hex()))
                            else:
                                club_by_type[key] += 1
                                if len(club_examples[key]) < 2:
                                    club_examples[key].append((obj, entry.hex()))
                    if found_any:
                        vec_slot_counts[(idx, stride)] += 1
                        break

        print(f"\n=== Vector slot hits (hdr_qword_idx, stride): count ===")
        for k, c in vec_slot_counts.most_common(10):
            print(f"  slot={k[0]} stride={k[1]:#x}: {c}")

        print("\n=== NATION relation entries (slot, stride, +0xA, +0xB): count ===")
        for k, c in nat_by_type.most_common(25):
            print(f"  slot={k[0]} stride={k[1]:#x} +0xA={k[2]:#04x} +0xB={k[3]:#04x}: {c:6d}  ex={nat_examples[k][0][1]}")

        print("\n=== CLUB relation entries (slot, stride, +0xA, +0xB): count ===")
        for k, c in club_by_type.most_common(25):
            print(f"  slot={k[0]} stride={k[1]:#x} +0xA={k[2]:#04x} +0xB={k[3]:#04x}: {c:6d}  ex={club_examples[k][0][1]}")
    finally:
        p.close()


if __name__ == "__main__":
    main()
