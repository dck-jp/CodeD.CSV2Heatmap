# Benchmarks

- Purpose: Compare HeatmapRenderer performance before/after optimizations and keep reproducible records.

## How to Run

```powershell
# Run from repository root
dotnet run -c Release -p benchmarks/CodeD.CSV2Heatmap.Benchmarks/CodeD.CSV2Heatmap.Benchmarks.csproj
```

## Benchmark Scope

- Input Data: Generated in code (64x64 = Medium, 256x256 = Large, 1024x1024 = XLarge)
- Measured:
  - `ToBitmap` (ColorMode: Rainbow + ConvertMode: None)
  - `ToBitmap` (ColorMode: Rainbow + ConvertMode: log / ln) (Medium only)
  - Plane correction `GetPlaneCorrection` (Medium only)
  - Rotation `GetRotateCW` (Medium only)
- Memory profile: `MemoryDiagnoser` enabled
- Config: `warmupCount = 1`, `iterationCount = 5`

## Operational Guidelines

- Correctness ensured by unit tests (`tests/CodeD.CSV2Heatmap.Tests`).
- Avoid storing large input data; if needed place under `benchmarks/**/data/` and ignore via `.gitignore`.
- Append representative results (date + commit hash) here after significant optimization steps.

### Recording Template

| Date | Commit | Environment | Benchmark | Value |
|---|---|---|---|---|
| 2025-11-16 | abcdef0 | Win11, .NET 8.0, SkiaSharp 2.88.8 | ToBitmap_Medium_None_Rainbow | Mean 12.34 ms, Alloc 1.2 KB |

## Baseline (2025-11-16, commit e50297d)

Environment: Windows 11, .NET 8.0.22, 13th Gen Intel Core i9-13900F

| Case | Mean | Alloc |
|---|---:|---:|
| ToBitmap Medium None | 44.703 us | 35.85 KB |
| ToBitmap Medium log | 41.370 us | 32.51 KB |
| ToBitmap Medium ln | 118.575 us | 32.33 KB |
| ToBitmap Large None | 179.764 us | 283.67 KB |
| ToBitmap XLarge None | 2.238 ms | 4174.51 KB |
| PlaneCorrection Medium | 13.192 us | 32.11 KB |
| RotateCW Medium | 4.332 us | 32.11 KB |

## Optimization v1: SIMD + Parallel + Zero-Allocation (2025-11-16, commit 35ebeb2)

Environment: Windows 11, .NET 8.0.22, 13th Gen Intel Core i9-13900F

Changes:
- SIMD via `Vector<double>`
- Parallel.For across X dimension
- Reusable color index buffer
- Unsafe pointer direct pixel writes
- Zero-allocation array slicing (stackalloc + Unsafe.Read)

| Case | Mean | Alloc | Baseline | Speed Δ | Memory Δ |
|---|---:|---:|---:|---:|---:|
| ToBitmap Medium None | 40.588 us | 16.13 KB | 44.703 us | +9.2% | -55.0% |
| ToBitmap Medium log  | 42.284 us | 12.54 KB | 41.370 us | -2.2% | -61.4% |
| ToBitmap Medium ln   | 44.355 us | 12.26 KB | 118.575 us | +62.6% ⭐⭐⭐ | -62.1% |
| ToBitmap Large None  | 122.978 us | 13.10 KB | 179.764 us | +31.6% ⭐ | -95.4% ⭐⭐⭐ |
| ToBitmap XLarge None | 1.647 ms | 20.20 KB | 2.238 ms | +26.4% ⭐⭐ | -99.5% ⭐⭐⭐ |
| PlaneCorrection Medium | 13.104 us | 32.12 KB | 13.192 us | ≈0% | ≈0% |
| RotateCW Medium        | 4.212 us  | 32.12 KB | 4.332 us  | ≈0% | ≈0% |

## Optimization v2: Color Map Caching (2025-11-16, branch perf/heatmap-renderer)

Environment: Windows 11, .NET 8.0.22, 13th Gen Intel Core i9-13900F

Changes:
- Cache Rainbow / Monochrome / BlackPurpleWhite color maps in static arrays.
- Avoid constructing the 765-element SKColor array each call (~3KB saved per invocation).

| Case | Mean | Alloc | v1 (Mean/Alloc) | Speed Δ vs v1 | Memory Δ vs v1 | vs Baseline (Speed / Memory) |
|---|---:|---:|---:|---:|---:|---:|
| ToBitmap Medium None | 40.686 us | 13.12 KB | 40.588 us / 16.13 KB | ≈0% | -18.7% | +9.0% / -63.4% |
| ToBitmap Medium log  | 38.561 us | 10.34 KB | 42.284 us / 12.54 KB | +8.8% ⭐ | -17.5% | +6.8% / -68.2% |
| ToBitmap Medium ln   | 44.819 us | 9.00 KB  | 44.355 us / 12.26 KB | -1.0% | -26.6% | +62.2% / -72.2% ⭐⭐⭐ |
| ToBitmap Large None  | 120.049 us | 10.01 KB | 122.978 us / 13.10 KB | +2.4% | -23.6% | +33.2% / -96.5% ⭐⭐⭐ |
| ToBitmap XLarge None | 1.687 ms | 17.24 KB | 1.647 ms / 20.20 KB | -2.4% | -14.6% | +24.6% / -99.6% ⭐⭐⭐ |
| PlaneCorrection Medium | 12.982 us | 32.12 KB | 13.104 us / 32.12 KB | +0.9% | ≈0% | +1.6% / ≈0% |
| RotateCW Medium        | 4.300 us  | 32.12 KB | 4.212 us / 32.12 KB  | -2.1% | ≈0% | +0.7% / ≈0% |

Overall (Baseline → v2):
- Speed: Medium ln +62.2%, Large +33.2%, XLarge +24.6%
- Memory: XLarge -99.6%, Large -96.5%, Medium -63–72%
- Techniques: Zero-allocation + color map caching achieve persistent low memory.


## Optimization v3: Pre-calculate Vector<double>.Count (2025-11-16, branch perf/heatmap-renderer)

Environment: Windows 11, .NET 8.0.22, 13th Gen Intel Core i9-13900F

Changes:
- Introduced `private static readonly int VectorSize = Vector<double>.Count;` in `HeatmapRenderer`.
- Replaced per-iteration `Vector<double>.Count` property reads in hot paths with the cached `VectorSize`.
- No functional changes; micro-optimization to reduce overhead in the SIMD loop.

Results (vs v2):

| Case | Mean | Alloc | v2 | Δ Speed | Δ Memory |
|---|---:|---:|---:|---:|---:|
| ToBitmap Medium None | 39.712 us | 13.02 KB | 40.686 us / 13.12 KB | +2.4% | -0.8% |
| ToBitmap Medium log | 41.767 us | 9.19 KB | 38.561 us / 10.34 KB | -8.3% | -11.1% |
| ToBitmap Medium ln | 43.479 us | 9.20 KB | 44.819 us / 9.00 KB | +3.0% | +2.2% |
| ToBitmap Large None | 114.303 us | 10.04 KB | 120.049 us / 10.01 KB | +4.8% | +0.3% |
| ToBitmap XLarge None | 1.638 ms | 17.14 KB | 1.687 ms / 17.24 KB | +2.9% | -0.6% |
| PlaneCorrection Medium | 13.162 us | 32.12 KB | 12.982 us / 32.12 KB | -1.4% | ±0% |
| RotateCW Medium | 4.391 us | 32.12 KB | 4.300 us / 32.12 KB | -2.1% | ±0% |

Notes:
- The change targets the rendering SIMD loop; non-render methods (Plane/Rotate) are unaffected functionally. Minor variance is expected.
- The largest gains appear on Large/XLarge sizes where loop overhead accumulates.

## Optimization v4: ConvertMode-specific fast paths (2025-11-16, branch perf/heatmap-renderer)

Environment: Windows 11, .NET 8.0.22, 13th Gen Intel Core i9-13900F

Changes:
- Removed per-pixel delegate calls in hot loops; inlined ConvertMode branches.
- SIMD vectorization for `ConvertMode.None` with precomputed `scale` and `min` vectors.
- Scalar specialized paths for `ConvertMode.log` (natural log) and `ConvertMode.ln` (log10), avoiding delegate overhead.

Results (vs v3):

| Case | Mean | Alloc | v3 | Δ Speed | Δ Memory |
|---|---:|---:|---:|---:|---:|
| ToBitmap Medium None | 39.217 us | 13.11 KB | 39.712 us / 13.02 KB | +1.2% | +0.7% |
| ToBitmap Large None | 92.655 us | 9.31 KB | 114.303 us / 10.04 KB | **+18.9%** | **-7.3%** |
| ToBitmap XLarge None | 1.417 ms | 14.47 KB | 1.638 ms / 17.14 KB | **+13.5%** | **-15.6%** |
| ToBitmap Medium Log | 34.920 us | 9.30 KB | 41.767 us / 9.19 KB | **+16.4%** | +1.2% |
| ToBitmap Medium Ln | 35.223 us | 9.39 KB | 43.479 us / 9.20 KB | **+19.0%** | +2.1% |
| PlaneCorrection Medium | 13.018 us | 32.12 KB | 13.162 us / 32.12 KB | +1.1% | ±0% |
| RotateCW Medium | 4.160 us | 32.12 KB | 4.391 us / 32.12 KB | +5.3% | ±0% |

Notes:
- Major gains on Large/XLarge from eliminating per-pixel delegate overhead and using SIMD for the `None` path.
- `log/ln` paths benefit from devirtualized scalar math; additional vectorization would require Math intrinsics or approximations.


## Optimization v5: AVX2 Intrinsics, 2D Tiling, Direct UTF-8 Parsing & O(N) XYZ Grid Inference (2026-12-06)

Environment: Windows 11 (10.0.26300), .NET 8.0.30 (X64 RyuJIT AVX2, FMA)

Changes:
- **HeatmapRenderer**:
  - Added zero-transpose row-major direct rendering path when initialized via `CreateAsync`.
  - Implemented 4x4 SSE2 in-register matrix transpose + 2D cache tiling (`32x256`) for `Data[,]` to eliminate 4KB strided write aliasing and false sharing.
  - Added AVX2/FMA vectorized logarithm (`FastLogAvx2`) for `ConvertMode.log` and `ConvertMode.ln`.
  - Raised `Parallel.For` threshold to `32,768` pixels to remove ThreadPool overhead on small/medium maps.
  - Replaced `O(W*H)` normal-equation coefficient loop in `GetPlaneCorrection` with `O(1)` closed-form sums + AVX2/FMA accumulation (also fixing singular matrix bug on square grids).
- **GridCsvParser**:
  - Reduced file reads from 3 full passes to 1 sequential read (64KB header encoding detection + direct UTF-8 `byte[]` buffer).
  - Added AVX2 newline offset scanning, AVX2 delimiter bitmasking, inline fast UTF-8 numeric parsing, and register-local `min`/`max` reduction (eliminating false sharing).
- **XyzCsvParser**:
  - Eliminated 10+ redundant `Distinct().OrderBy()` LINQ passes (`O(N log N)`) in favor of single-pass `O(N)` `AxisStats` (`min1`, `min2`, `max`) tracking.
  - Removed eager `ToArray()` and boxing `Data.Cast<double>().Min()/Max()` calls to preserve lazy `Data[,]` materialization.
  - Unified with single-read UTF-8 + AVX2 parallel line parsing and early column exit.

| Benchmark | v1.2.0 Baseline | Optimized (v5) | Speedup | Alloc (v1.2.0 -> v5) |
|---|---:|---:|---:|---:|
| `ToBitmap_Medium_None_Rainbow` | 10.822 us | 2.484 us | **4.36x** (-77.0%) | 4.32 KB -> 176 B (-96.0%) |
| `ToBitmap_Large_None_Rainbow` | 57.560 us | 16.259 us | **3.54x** (-71.8%) | 4.06 KB -> 3.05 KB (-25.0%) |
| `ToBitmap_XLarge_None_Rainbow` | 1,378.564 us | 795.111 us | **1.73x** (-42.3%) | 4.81 KB -> 4.87 KB (Gen0: 0) |
| `ToBitmap_Medium_Log_Rainbow` | 13.571 us | 8.087 us | **1.68x** (-40.4%) | 4.55 KB -> 176 B (-96.1%) |
| `ToBitmap_Medium_Ln_Rainbow` | 13.234 us | 8.008 us | **1.65x** (-39.5%) | 4.54 KB -> 176 B (-96.1%) |
| `PlaneCorrection_Medium` | 17.208 us | 4.497 us | **3.83x** (-73.9%) | 32.12 KB -> 32.15 KB |
| `RotateCW_Medium` | 8.170 us | 5.752 us | **1.42x** (-29.6%) | 32.12 KB -> 32.15 KB |
| `Parse_GridSampleStar` (17.3 MB) | 148.0 ms | 10.16 ms | **14.57x** (-93.1%) | 34.77 MB -> 6.93 KB (-99.98%) |
| `Parse_XyzSampleStar` (69.6 MB) | 2,044.0 ms | 59.60 ms | **34.30x** (-97.1%) | 1.57 GB -> 24.9 MB (-98.4%, GC: 0) |