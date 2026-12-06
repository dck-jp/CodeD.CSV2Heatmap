#!/usr/bin/env python3
"""Time matplotlib coloring the same grid the .NET comparison uses.

Measured work matches RenderBenchmarks.cs:

  * The grid is already in memory (no CSV).
  * Raster: min/max, then jet colormap into a uint8 RGBA array (no axes).
  * PNG: matplotlib.pyplot.imsave into a memory buffer (colormap + PNG, no axes).

Each reported sample is the mean of 6 iterations. Every iteration repeats the
call until 250 ms have elapsed (at least once), after 2 untimed warmups.
That follows the same idea as BenchmarkDotNet's throughput job.

Usage (from the repository root):

    python3 benchmarks/comparison/matplotlib_bench.py
"""

from __future__ import annotations

import io
import platform
import time

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np

SIZES = (512, 1024, 2048, 4000)
WARMUPS = 2
ITERATIONS = 6
TARGET_SECONDS = 0.250


def make_grid(size: int) -> np.ndarray:
    x = np.arange(size, dtype=np.float64)
    y = np.arange(size, dtype=np.float64)
    xx, yy = np.meshgrid(x, y, indexing="ij")
    return np.sin(xx * 0.01) * np.cos(yy * 0.013) + 0.25 * np.sin((xx + yy) * 0.002)


def rasterize(data: np.ndarray) -> int:
    vmin = float(data.min())
    vmax = float(data.max())
    span = vmax - vmin
    if span == 0.0:
        span = 1.0
    norm = np.clip((data - vmin) / span, 0.0, 1.0)
    rgba = plt.get_cmap("jet")(norm, bytes=True)
    return int(rgba[0, 0, 0]) + int(rgba.shape[0])


def save_png(data: np.ndarray) -> int:
    buffer = io.BytesIO()
    plt.imsave(buffer, data, cmap="jet", format="png", origin="upper")
    return buffer.tell()


def time_call(fn, data: np.ndarray) -> float:
    for _ in range(WARMUPS):
        fn(data)
    samples = []
    for _ in range(ITERATIONS):
        started = time.perf_counter()
        calls = 0
        while True:
            fn(data)
            calls += 1
            elapsed = time.perf_counter() - started
            if elapsed >= TARGET_SECONDS:
                break
        samples.append(elapsed / calls)
    return sum(samples) / len(samples)


def main() -> None:
    cpu = "unknown"
    try:
        with open("/proc/cpuinfo", encoding="utf-8") as handle:
            for line in handle:
                if line.startswith("model name"):
                    cpu = line.split(":", 1)[1].strip()
                    break
    except OSError:
        cpu = platform.processor()

    print(f"python {platform.python_version()}")
    print(f"numpy {np.__version__}")
    print(f"matplotlib {matplotlib.__version__}")
    print(f"platform {platform.platform()}")
    print(f"cpu {cpu}")
    print(f"processors {os_cpu_count()}")
    print()
    print("| Size | matplotlib raster (mean) | matplotlib raster+PNG (mean) |")
    print("|---:|---:|---:|")
    for size in SIZES:
        data = make_grid(size)
        raster = time_call(rasterize, data)
        png = time_call(save_png, data)
        print(f"| {size}x{size} | {raster * 1e3:.3f} ms | {png * 1e3:.3f} ms |")


def os_cpu_count() -> int:
    import os

    return os.cpu_count() or 0


if __name__ == "__main__":
    main()
