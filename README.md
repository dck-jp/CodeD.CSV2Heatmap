# CodeD.CSV2Heatmap

**Render heatmap images from CSV grid data and XYZ point clouds.** A fast, SIMD-accelerated .NET library for AFM surface topography, profilometer height maps, and intensity maps.

[日本語](README.ja.md) | English

[![.NET Standard 2.0](https://img.shields.io/badge/.NET%20Standard-2.0-blue.svg)](https://docs.microsoft.com/en-us/dotnet/standard/net-standard)
[![NuGet](https://img.shields.io/nuget/v/CodeD.CSV2Heatmap.svg)](https://www.nuget.org/packages/CodeD.CSV2Heatmap/)
[![License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

**[Try it in your browser](https://dck-jp.github.io/CodeD.CSV2Heatmap/).** Drop a CSV grid or an XYZ point cloud on the page. This library renders the heatmap locally. There is no install and no upload.

The pictures below were produced by this library from synthetic grids (AFM-like terraces, a profilometer height map, a regular XYZ point cloud, and a log-scaled intensity map). Regenerate them with `dotnet run -c Release --project samples/CodeD.CSV2Heatmap.Gallery`.

<table>
  <tr>
    <td align="center" valign="top">
      <img src="docs/images/afm-surface.png" width="420" alt="Rainbow heatmap of an AFM-like surface: wide monolayer terraces, a round island, a pit, a diagonal scratch, and three nanoparticles">
    </td>
    <td align="center" valign="top">
      <img src="docs/images/profilometer-height.png" width="420" alt="Black-purple-white heatmap of a profilometer-style height map with grinding lay and a dark wear groove">
    </td>
  </tr>
  <tr>
    <td align="center" valign="top">
      <img src="docs/images/xyz-point-cloud.png" width="420" alt="Rainbow heatmap of an XYZ point cloud: a spherical cap and three smaller particles on a flat substrate">
    </td>
    <td align="center" valign="top">
      <img src="docs/images/intensity-log.png" width="420" alt="Log10 rainbow heatmap of a focused beam: bright core, diffraction rings, and two satellite spots">
    </td>
  </tr>
</table>

Same AFM-like surface, three built-in color modes. Low is on the left of each bar.

<table>
  <tr>
    <td align="center"><img src="docs/images/colormap-rainbow.png" width="260" alt="Close-up of the AFM surface in the rainbow color mode, blue low to red high"></td>
    <td align="center"><img src="docs/images/colormap-monochrome.png" width="260" alt="Close-up of the AFM surface in monochrome, black low to white high"></td>
    <td align="center"><img src="docs/images/colormap-black-purple-white.png" width="260" alt="Close-up of the AFM surface in black-purple-white"></td>
  </tr>
</table>

## Quick start

```bash
dotnet add package CodeD.CSV2Heatmap
```

On Linux, also add the Skia native binaries. SkiaSharp 2.88 does not pull them in by itself:

```bash
dotnet add package SkiaSharp.NativeAssets.Linux.NoDependencies --version 2.88.8
```

```csharp
using CodeD;
using SkiaSharp;

// Inside an async method.
// Grid CSV: one number per cell. Rows are Y, columns are X.
// Lines before the first all-numeric row are kept as a header and skipped.
using var heatmap = await HeatmapRenderer.CreateAsync("heightmap.csv");

using SKBitmap bitmap = heatmap.ToBitmap(
    colorMode: HeatmapRenderer.ColorMode.Rainbow,
    convertMode: HeatmapRenderer.ConvertMode.None);

using SKImage image = SKImage.FromBitmap(bitmap);
using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);
using FileStream stream = File.Create("heatmap.png");
png.SaveTo(stream);
```

`ToBitmap` maps the minimum to the low end of the palette and the maximum to the high end. Pass `min` and `max` to lock the scale. One output pixel per cell: a 4000×4000 grid becomes a 4000×4000 bitmap.

More (plane correction, rotation, trimming, log scales, row-major buffers): [docs/USAGE.md](docs/USAGE.md).

## What it reads

Delimiters are tab, comma, or space. The first numeric line chooses one (tab, then comma, then space). Lines before that line are stored in `Header`. A token that is not a number becomes `NaN`. The first data row is the top of the image.

| Input | API | Layout |
|---|---|---|
| Grid / matrix CSV. Height map, surface topography, intensity map, raster | `HeatmapRenderer.CreateAsync(path)` or `GridCsvParser.CreateAsync(path)` | One value per cell. Each line is a Y row. Values on the line are X columns. |
| XYZ point cloud, tabular XYZ | `XyzCsvParser.CreateAsync(path, zColNum)` | Column 1 is X, column 2 is Y. `zColNum` is the 1-based Z column (3 is the first Z). Extra Z columns are allowed; one is selected. |

XYZ points must already lie on a regular grid. The step is the gap between the two smallest distinct X values, and the same for Y. Scattered points are not interpolated.

```csharp
using var parser = await XyzCsvParser.CreateAsync("scan.csv", zColNum: 3);
using var heatmap = new HeatmapRenderer(parser.Data, pixelSize: 1.0);
using SKBitmap bitmap = heatmap.ToBitmap();
```

Tiny examples live in [`samples/`](samples/).

## Color and scale

| `ColorMode` | Low → high |
|---|---|
| `Rainbow` (default) | Blue → cyan → green → yellow → red |
| `Monochorome` | Black → white. The enum name is spelled that way. |
| `BlackPurpleWhite` | Black → purple → white |

| `ConvertMode` | Scale |
|---|---|
| `None` (default) | Linear |
| `log` | Common log, log10 of (value − min) |
| `ln` | Natural log of (value − min) |

`GetPlaneCorrection`, `GetTrim`, `GetRotateCW`, `GetRotateCCW`, and `GetRotate` return a new grid. Plane correction needs a non-zero `pixelSize`.

## Benchmarks

Coloring an already-loaded square grid into a bitmap, then optionally PNG-encoding that bitmap in memory. CSV parsing and disk writes are not in these numbers. Parser timings for this library are in [docs/BENCHMARKS.md](docs/BENCHMARKS.md).

Each library does the same job: linear scale, one pixel per cell, no axes, ticks, title, or color bar.

| Library | How the time was taken |
|---|---|
| This repository, Release, `net8.0` | `ToBitmap` with `ColorMode.Rainbow` and `ConvertMode.None`. PNG is SkiaSharp encode at quality 100. The csproj version is 1.2.0. |
| ScottPlot 5.0.55 | Jet colormap, `Smooth = false`, frameless, grid hidden. `Heatmap.Update()` rebuilds the bitmap, then `GetImage` or `GetImageBytes`. |
| OxyPlot 2.2.0 + OxyPlot.SkiaSharp | `HeatMapSeries` with `HeatMapRenderMethod.Bitmap`, Jet palette, axes and color axis hidden. Raster is `Invalidate` + `Update` + `Render`. PNG is `Invalidate` + `PngExporter`. |
| matplotlib 3.11.2 (numpy 2.5.5) | Jet. Raster is min/max plus `colormap(..., bytes=True)`. PNG is `pyplot.imsave` into a `BytesIO`. |

ScottPlot 5.1 needs SkiaSharp 3. OxyPlot.SkiaSharp 2.2.0 and this library use SkiaSharp 2.88, and those two Skia majors cannot load in one process. The ScottPlot column is 5.0.55, the last 5.0 release on SkiaSharp 2.88, not 5.1.

The grid is `sin(x·0.01)·cos(y·0.013) + 0.25·sin((x+y)·0.002)`, the same formula in C# and Python. .NET numbers are BenchmarkDotNet means (`SimpleJob`, 2 warmups, 6 iterations, throughput). Python numbers are the mean of 6 iterations; each iteration repeats the call until 250 ms have passed, after 2 warmups. Every library used its default threading on 4 cores. CodeD parallelizes when the grid is at least 32,768 pixels.

Measured on 2026-12-06. BenchmarkDotNet v0.14.0, Ubuntu 24.04.5 LTS, Intel Xeon (the guest reports that generic brand string; family 6, model 207, stepping 2), 4 cores, 16 GB RAM. .NET SDK 10.0.404, runtime .NET 8.0.34, RyuJIT with AVX-512 feature flags and `VectorSize=256` (`Vector<double>` is 4-wide). GC is concurrent workstation. BenchmarkDotNet could not raise process priority, so the run is at normal priority. Python 3.12.3.

**Color the grid** (mean milliseconds):

| Grid | CodeD | matplotlib | OxyPlot | ScottPlot |
|---:|---:|---:|---:|---:|
| 512² | 0.223 | 2.70 | 12.9 | 15.5 |
| 1024² | 1.04 | 8.01 | 57.6 | 56.0 |
| 2048² | 3.36 | 33.2 | 227 | 248 |
| 4000² | 18.1 | 247 | 857 | 879 |

**Color the grid and encode a PNG in memory** (mean milliseconds):

| Grid | CodeD | matplotlib | OxyPlot | ScottPlot |
|---:|---:|---:|---:|---:|
| 512² | 25.1 | 25.0 | 34.8 | 36.5 |
| 1024² | 100.0 | 96.4 | 139.0 | 145.3 |
| 2048² | 402.3 | 402.1 | 570.8 | 613.2 |
| 4000² | 1531 | 1581 | 2125 | 2204 |

At 4000×4000, coloring takes 18.1 ms here, 247 ms in matplotlib, 857 ms in OxyPlot, and 879 ms in ScottPlot. Adding PNG encoding pulls the four together: 1.53 s, 1.58 s, 2.13 s, and 2.20 s. At 512² the matplotlib PNG mean is slightly lower than CodeD (25.0 ms vs 25.1 ms). The .NET error bars are small next to these gaps; the widest was ScottPlot’s 2048² PNG (mean 613 ms, standard deviation 44 ms).

Managed allocations, which do not include Skia’s native pixel buffer, stay around 2–4 KB per CodeD call at every size. The same column shows about 1.13 GiB for a ScottPlot 4000² raster and about 555 MiB for OxyPlot. The input grid is created during setup and is not part of those figures.

Reproduce:

```bash
dotnet run -c Release --project benchmarks/comparison
python3 benchmarks/comparison/matplotlib_bench.py
```

`--smoke` on the .NET project renders a small preview with each library and prints one unoptimized pass per size. Those passes are not the table above.

## Build

```bash
dotnet build CodeD.CSV2Heatmap.sln -c Release
dotnet test tests/CodeD.CSV2Heatmap.Tests -c Release
```

Targets `netstandard2.0` and `net8.0`. Runtime dependencies: SkiaSharp 2.88.8 and UTF.Unknown 2.5.1.

The browser demo is [`demo/CodeD.CSV2Heatmap.Demo`](demo/CodeD.CSV2Heatmap.Demo), a Blazor WebAssembly app. It is not part of the solution build. Publishing links SkiaSharp’s WebAssembly static library and needs the .NET 8 SDK plus the `wasm-tools` workload:

```bash
dotnet workload install wasm-tools
dotnet publish demo/CodeD.CSV2Heatmap.Demo -c Release
```

[`.github/workflows/demo-pages.yml`](.github/workflows/demo-pages.yml) publishes that project and deploys it to GitHub Pages. Gallery samples bundled in the demo are smaller copies of the surfaces above; regenerate them with `python3 demo/generate_gallery_samples.py`.

## License

MIT. See [LICENSE](LICENSE).

**dck-jp**

Changes: [CHANGELOG.md](CHANGELOG.md).
