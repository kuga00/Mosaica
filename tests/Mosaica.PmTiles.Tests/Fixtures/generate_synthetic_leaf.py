#!/usr/bin/env python3
"""Generate the self-authored MBTiles input for mosaica-synthetic-leaf.pmtiles."""

from __future__ import annotations

import argparse
import sqlite3
from pathlib import Path


MASK64 = (1 << 64) - 1
COORD_MASK = (1 << 28) - 1
ZOOM = 14
SEED = 0x4D4F5341
ENTRY_COUNT = 7_000
PAYLOAD = bytes.fromhex("0a 09 73 79 6e 74 68 65 74 69 63 78 02 28 80 20")
LCG_MULTIPLIER = 6_364_136_223_846_793_005
LCG_INCREMENT = 1_442_695_040_888_963_407


class FixedLcg:
    """A fixed 64-bit LCG; no language/runtime random implementation is used."""

    def __init__(self, seed: int) -> None:
        self.state = seed & MASK64

    def next_coordinate(self) -> int:
        self.state = (self.state * LCG_MULTIPLIER + LCG_INCREMENT) & MASK64
        return (self.state >> 32) & COORD_MASK


def generate(path: Path, seed: int, entry_count: int) -> None:
    if entry_count <= 0:
        raise ValueError("entry_count must be positive")

    metadata = [
        ("name", "Mosaica synthetic leaf fixture"),
        ("format", "pbf"),
        ("minzoom", str(ZOOM)),
        ("maxzoom", str(ZOOM)),
        ("center", "0,0,14"),
        ("bounds", "-180,-85,180,85"),
    ]
    forbidden_markers = ("openstreetmap", "odbl", "protomaps", "attribution")
    for key, value in metadata:
        if any(marker in f"{key} {value}".lower() for marker in forbidden_markers):
            raise AssertionError("synthetic metadata contains a third-party marker")

    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists():
        path.unlink()

    generator = FixedLcg(seed)
    coordinates: list[int] = []
    seen: set[int] = set()
    while len(coordinates) < entry_count:
        coordinate = generator.next_coordinate()
        if coordinate not in seen:
            seen.add(coordinate)
            coordinates.append(coordinate)

    with sqlite3.connect(path) as connection:
        connection.executescript(
            """
            CREATE TABLE metadata (name TEXT, value TEXT);
            CREATE TABLE tiles (
                zoom_level INTEGER,
                tile_column INTEGER,
                tile_row INTEGER,
                tile_data BLOB
            );
            """
        )
        connection.executemany(
            "INSERT INTO metadata(name, value) VALUES (?, ?)", metadata
        )
        for coordinate in coordinates:
            x = coordinate & ((1 << ZOOM) - 1)
            xyz_y = coordinate >> ZOOM
            # MBTiles stores TMS rows; convert the generated XYZ y explicitly.
            tms_y = ((1 << ZOOM) - 1) - xyz_y
            connection.execute(
                "INSERT INTO tiles VALUES (?, ?, ?, ?)",
                (ZOOM, x, tms_y, PAYLOAD),
            )

        actual_count = connection.execute("SELECT COUNT(*) FROM tiles").fetchone()[0]
        if actual_count != entry_count:
            raise AssertionError(f"expected {entry_count} tiles, got {actual_count}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mbtiles", type=Path, required=True)
    parser.add_argument("--seed", type=lambda value: int(value, 0), default=SEED)
    parser.add_argument("--entries", type=int, default=ENTRY_COUNT)
    args = parser.parse_args()
    generate(args.mbtiles, args.seed, args.entries)
    print(f"generated {args.entries} synthetic z{ZOOM} tiles at {args.mbtiles}")


if __name__ == "__main__":
    main()
