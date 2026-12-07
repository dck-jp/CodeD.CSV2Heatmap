#!/usr/bin/env python3
"""Write reduced gallery CSVs for the browser demo.

Formulas match samples/CodeD.CSV2Heatmap.Gallery/SyntheticSurfaces.cs.
Resolutions are smaller so the site stays quick to open.
"""

from __future__ import annotations

import math
import shutil
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "demo" / "CodeD.CSV2Heatmap.Demo" / "wwwroot" / "samples"


def to_i32(n: int) -> int:
    n %= 2**32
    if n >= 2**31:
        n -= 2**32
    return n


def noise(x: int, y: int) -> float:
    # Same unsigned hash as SyntheticSurfaces.Noise, including C# unchecked int32 multiply.
    n = to_i32(to_i32(x * 374761393) + to_i32(y * 668265263)) & 0xFFFFFFFF
    n = ((n ^ (n >> 13)) * 1274126177) & 0xFFFFFFFF
    n = (n ^ (n >> 16)) & 0xFFFFFFFF
    return (n & 0xFFFFFF) / 16777215.0


def bump(nx: float, ny: float, cx: float, cy: float, sx: float, sy: float) -> float:
    dx = (nx - cx) / sx
    dy = (ny - cy) / sy
    return math.exp(-0.5 * (dx * dx + dy * dy))


def spherical_cap(nx: float, ny: float, cx: float, cy: float, radius: float, height_scale: float) -> float:
    dx = nx - cx
    dy = ny - cy
    r2 = dx * dx + dy * dy
    limit = radius * radius
    if r2 >= limit:
        return 0.0
    return height_scale * math.sqrt(limit - r2)


def afm_field(nx: float, ny: float) -> float:
    z = 0.0
    z += 2.4 * math.sin(nx * math.pi * 1.7 + 0.4)
    z += 1.7 * math.sin(ny * math.pi * 1.35 + 0.9)
    z += 0.9 * math.sin((nx * 1.1 + ny) * math.pi)
    z += 0.7 * nx
    return z


def afm(width: int, height: int) -> list[list[float]]:
    rows: list[list[float]] = []
    for y in range(height):
        ny = y / (height - 1.0)
        row = []
        for x in range(width):
            nx = x / (width - 1.0)
            step = 1.0
            field = afm_field(nx, ny)
            field += (noise(x, y) - 0.5) * 0.18
            z = math.floor(field / step) * step
            if bump(nx, ny, 0.33, 0.42, 0.10, 0.075) > 0.50:
                z += step
            if bump(nx, ny, 0.64, 0.66, 0.08, 0.055) > 0.58:
                z -= step
            across = abs((ny - 0.18) - 0.55 * (nx - 0.08))
            if 0.08 < nx < 0.82 and across < 0.012:
                z -= (1.0 - across / 0.012) * 1.6
            z += 2.2 * bump(nx, ny, 0.76, 0.30, 0.030, 0.030)
            z += 1.3 * bump(nx, ny, 0.82, 0.38, 0.016, 0.016)
            z += 1.1 * bump(nx, ny, 0.18, 0.76, 0.022, 0.022)
            z += (noise(x * 3 + 11, y * 5 + 7) - 0.5) * 0.04
            row.append(z)
        rows.append(row)
    return rows


def profilometer(width: int, height: int) -> list[list[float]]:
    rows: list[list[float]] = []
    for y in range(height):
        ny = y / (height - 1.0)
        row = []
        for x in range(width):
            nx = x / (width - 1.0)
            crown = 16.0 * (1.0 - (ny * 2.0 - 1.0) ** 2)
            wave = 2.4 * math.sin(nx * math.pi * 3.0) + 1.1 * math.cos(ny * math.pi * 2.2)
            lay = 0.85 * math.sin(ny * math.pi * 46.0) + 0.18 * math.sin(nx * math.pi * 70.0)
            gy = ny - 0.57 - 0.035 * math.sin(nx * math.pi * 2.0)
            groove = -8.0 * math.exp(-(gy * gy) / (2.0 * 0.048 * 0.048))
            pits = -2.6 * bump(nx, ny, 0.18, 0.32, 0.035, 0.06) - 1.8 * bump(nx, ny, 0.78, 0.40, 0.028, 0.045)
            rough = (noise(x, y) - 0.5) * 0.45
            row.append(crown + wave + lay + groove + pits + rough)
        rows.append(row)
    return rows


def xyz_height(width: int, height: int) -> list[list[float]]:
    rows: list[list[float]] = []
    for y in range(height):
        ny = y / (height - 1.0)
        row = []
        for x in range(width):
            nx = x / (width - 1.0)
            z = 0.35 * nx - 0.12 * ny
            z += (noise(x, y) - 0.5) * 0.12
            z += spherical_cap(nx, ny, 0.46, 0.50, 0.20, 36.0)
            z += spherical_cap(nx, ny, 0.73, 0.30, 0.065, 7.5)
            z += spherical_cap(nx, ny, 0.28, 0.72, 0.048, 4.5)
            z += spherical_cap(nx, ny, 0.70, 0.70, 0.032, 2.4)
            row.append(z)
        rows.append(row)
    return rows


def intensity(width: int, height: int) -> list[list[float]]:
    rows: list[list[float]] = []
    for y in range(height):
        ny = (y + 0.5) / height - 0.5
        row = []
        for x in range(width):
            nx = (x + 0.5) / width - 0.5
            r = math.sqrt(nx * nx + ny * ny)
            core = 2.0e5 * math.exp(-(r * r) / (2.0 * 0.026 * 0.026))
            kr = r * 68.0
            ring = 0.0 if kr < 1e-4 else 4200.0 * (math.sin(kr) / kr) ** 2 * math.exp(-r * 1.4)
            satellite = 11000.0 * math.exp(
                -((nx - 0.13) ** 2 + (ny + 0.07) ** 2) / (2.0 * 0.012 * 0.012)
            ) + 6500.0 * math.exp(-((nx + 0.15) ** 2 + (ny - 0.11) ** 2) / (2.0 * 0.010 * 0.010))
            background = 25.0 + 10.0 * noise(x, y)
            row.append(core + ring + satellite + background)
        rows.append(row)
    return rows


def g9(value: float) -> str:
    return format(value, ".9g")


def write_grid(path: Path, header: str, rows: list[list[float]]) -> None:
    with path.open("w", encoding="utf-8", newline="\n") as handle:
        handle.write("# " + header + "\n")
        for row in rows:
            handle.write(",".join(g9(value) for value in row))
            handle.write("\n")


def write_xyz(path: Path, rows: list[list[float]]) -> None:
    with path.open("w", encoding="utf-8", newline="\n") as handle:
        handle.write("# Synthetic XYZ point cloud on a regular grid\n")
        handle.write("X,Y,Z\n")
        for y, row in enumerate(rows):
            for x, value in enumerate(row):
                handle.write(f"{x},{y},{g9(value)}\n")


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    write_grid(
        OUT / "afm-surface.csv",
        "AFM-like surface topography, height in nanometres",
        afm(320, 220),
    )
    write_grid(
        OUT / "profilometer-height.csv",
        "Profilometer-like height map, micrometres",
        profilometer(400, 220),
    )
    write_grid(
        OUT / "intensity-map.csv",
        "Focused beam intensity, arbitrary units",
        intensity(256, 256),
    )
    write_xyz(OUT / "xyz-point-cloud.csv", xyz_height(160, 160))

    copies = {
        "grid_sample_temperature.csv": "grid-temperature.csv",
        "grid_sample_simple.txt": "grid-simple.txt",
        "xyz_sample.txt": "xyz-small.txt",
    }
    for src_name, dest_name in copies.items():
        shutil.copyfile(ROOT / "samples" / src_name, OUT / dest_name)

    for path in sorted(OUT.iterdir()):
        print(f"{path.name}\t{path.stat().st_size}")


if __name__ == "__main__":
    main()
