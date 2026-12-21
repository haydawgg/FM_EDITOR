#!/usr/bin/env python3
"""Inspect db::PERSON + db::ACTUAL_PLAYER offsets and follow 1-level / vector pointers
to find SecondNation, TrainedInNation, and TrainedAtClub structures in live FM27.
"""
import pickle
import struct
import sys
from collections import Counter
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

    proc = Proc(pid)
    try:
        # 1. Sample 10000 players across db::ACTUAL_PLAYER [0x0..0x480] (reported relative to db::PERSON)
        span = 0x480
        direct_nat = Counter()
        direct_club = Counter()
        indirect_nat = Counter()   # off -> (inner_off, count)
        indirect_club = Counter()  # off -> (inner_off, count)
        vec_nat = Counter()        # (off, elem_size, inner_off) -> count
        vec_club = Counter()

        sample = players[:15000]
        checked = 0
        for obj in sample:
            d = proc.read(obj, span)
            if not d or len(d) < span:
                continue
            checked += 1
            for off in range(0, span, 8):
                rel = off - PERSON_OFF
                v = struct.unpack_from("<Q", d, off)[0]
                if v == 0:
                    continue
                if v in nations:
                    direct_nat[rel] += 1
                elif v in clubs:
                    direct_club[rel] += 1
                elif 0x10000 < v < 0x7FFFFFFFFFFF and (v & 7) == 0:
                    # Only probe plausible heap pointers on a smaller subset for speed
                    if checked <= 1000:
                        # Check if v looks like a begin pointer of a small vector (end at off+8)
                        if off + 8 < span:
                            end = struct.unpack_from("<Q", d, off + 8)[0]
                            if v < end <= v + 0x400 and ((end - v) % 8 == 0):
                                blob = proc.read(v, end - v)
                                if blob and len(blob) == end - v:
                                    # Check for NATION/CLUB pointers inside first element (and stride)
                                    n_bytes = len(blob)
                                    for i in range(0, min(n_bytes, 0x80), 8):
                                        pv = struct.unpack_from("<Q", blob, i)[0]
                                        if pv in nations:
                                            vec_nat[(rel, n_bytes, i)] += 1
                                        elif pv in clubs:
                                            vec_club[(rel, n_bytes, i)] += 1

                        # Direct 1-level dereference (first 0x60 bytes)
                        sub = proc.read(v, 0x60)
                        if sub and len(sub) == 0x60:
                            for i in range(0, 0x60, 8):
                                pv = struct.unpack_from("<Q", sub, i)[0]
                                if pv in nations:
                                    indirect_nat[(rel, i)] += 1
                                elif pv in clubs:
                                    indirect_club[(rel, i)] += 1

        print(f"\nDirect pointers across {checked} players (offsets relative to db::PERSON = obj+0x288):")
        print("  NATION:")
        for rel, c in direct_nat.most_common(15):
            print(f"    {rel:+#06x}: {c}")
        print("  CLUB:")
        for rel, c in direct_club.most_common(15):
            print(f"    {rel:+#06x}: {c}")

        print("\n1-level indirect pointers (first 1000 players): (person_rel, inner_off): count")
        print("  -> NATION:")
        for (rel, i), c in indirect_nat.most_common(25):
            print(f"    ({rel:+#06x}, +{i:#x}): {c}")
        print("  -> CLUB:")
        for (rel, i), c in indirect_club.most_common(25):
            print(f"    ({rel:+#06x}, +{i:#x}): {c}")

        print("\nVector-like (begin, end) pairs pointing to NATION/CLUB (first 1000 players):")
        print("  -> NATION (person_rel, byte_len, inner_off): count")
        for (rel, bl, i), c in vec_nat.most_common(20):
            print(f"    ({rel:+#06x}, len={bl:#x}, +{i:#x}): {c}")
        print("  -> CLUB (person_rel, byte_len, inner_off): count")
        for (rel, bl, i), c in vec_club.most_common(20):
            print(f"    ({rel:+#06x}, len={bl:#x}, +{i:#x}): {c}")

        # 2. Show raw dump of a couple of players who have a non-null vector hit
        # Also specifically check db::PERSON +0x68 (Nation) and nearby fields
        print("\nSample db::PERSON [0x40..0x130] for first 2 players:")
        for obj in players[:2]:
            person = obj + PERSON_OFF
            d = proc.read(person + 0x40, 0xF0)
            if not d:
                continue
            print(f"  player={obj:#x} person={person:#x}")
            for i in range(0, len(d), 8):
                off = 0x40 + i
                v = struct.unpack_from("<Q", d, i)[0]
                tag = ""
                if v in nations:
                    tag = " <NATION>"
                elif v in clubs:
                    tag = " <CLUB>"
                print(f"    +{off:#05x}: {v:#018x}{tag}")
    finally:
        proc.close()


if __name__ == "__main__":
    main()
