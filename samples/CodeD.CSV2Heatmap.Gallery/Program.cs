using System.Globalization;
using System.Text;
using CodeD;
using SkiaSharp;

namespace CodeD.CSV2Heatmap.Gallery;

/// <summary>
/// Regenerates the README figures in docs/images.
/// Run from anywhere:
///   dotnet run -c Release --project samples/CodeD.CSV2Heatmap.Gallery
/// </summary>
internal static class Program
{
    private static async Task<int> Main()
    {
        string root = FindRepoRoot();
        string images = Path.Combine(root, "docs", "images");
        Directory.CreateDirectory(images);

        await RenderGridAsync(
            SyntheticSurfaces.AfmTopography(640, 480),
            "AFM-like surface topography, height in nanometres",
            Path.Combine(images, "afm-surface.png"),
            "AFM-like surface topography",
            "Rainbow  ·  monolayer terraces, island, pit, scratch",
            HeatmapRenderer.ColorMode.Rainbow,
            HeatmapRenderer.ConvertMode.None);

        double[,] afm = SyntheticSurfaces.AfmTopography(640, 480);
        await RenderColorModesAsync(afm, images);

        await RenderGridAsync(
            SyntheticSurfaces.ProfilometerHeight(760, 420),
            "Profilometer-like height map, micrometres",
            Path.Combine(images, "profilometer-height.png"),
            "Profilometer-style height map",
            "Black–purple–white  ·  form, grinding lay, wear groove",
            HeatmapRenderer.ColorMode.BlackPurpleWhite,
            HeatmapRenderer.ConvertMode.None);

        await RenderXyzAsync(
            SyntheticSurfaces.XyzHeight(420, 420),
            Path.Combine(images, "xyz-point-cloud.png"));

        await RenderGridAsync(
            SyntheticSurfaces.FocusedIntensity(512, 512),
            "Focused beam intensity, arbitrary units",
            Path.Combine(images, "intensity-log.png"),
            "Intensity map (log10)",
            "Rainbow  ·  focused spot, diffraction rings, two satellites",
            HeatmapRenderer.ColorMode.Rainbow,
            HeatmapRenderer.ConvertMode.log);

        Console.WriteLine("Wrote figures to " + images);
        return 0;
    }

    private static async Task RenderColorModesAsync(double[,] afm, string images)
    {
        string csv = Path.Combine(Path.GetTempPath(), "coded-gallery-colormap.csv");
        try
        {
            await WriteGridCsvAsync(csv, afm, "AFM-like surface, close-up source");
            using var heatmap = await HeatmapRenderer.CreateAsync(csv, pixelSize: 1.0);
            using HeatmapRenderer crop = heatmap.GetTrim(70, 50, 400, 300);

            SaveMode(crop, images, "colormap-rainbow.png",
                HeatmapRenderer.ColorMode.Rainbow, "Rainbow", "Blue → cyan → green → yellow → red");
            SaveMode(crop, images, "colormap-monochrome.png",
                HeatmapRenderer.ColorMode.Monochorome, "Monochrome", "Black → white  ·  ColorMode.Monochorome");
            SaveMode(crop, images, "colormap-black-purple-white.png",
                HeatmapRenderer.ColorMode.BlackPurpleWhite, "Black–purple–white", "Black → purple → white");
        }
        finally
        {
            TryDelete(csv);
        }
    }

    private static void SaveMode(
        HeatmapRenderer heatmap,
        string images,
        string fileName,
        HeatmapRenderer.ColorMode mode,
        string title,
        string subtitle)
    {
        using SKBitmap bitmap = heatmap.ToBitmap(colorMode: mode, convertMode: HeatmapRenderer.ConvertMode.None);
        (double min, double max) = Scan(heatmap);
        using SKBitmap bar = ColorBar(min, max, mode, HeatmapRenderer.ConvertMode.None, bitmap.Width);
        FigureComposer.Save(bitmap, bar, title, subtitle, Path.Combine(images, fileName));
        Console.WriteLine($"  {fileName}  {bitmap.Width}x{bitmap.Height}");
    }

    private static async Task RenderGridAsync(
        double[,] data,
        string header,
        string pngPath,
        string title,
        string subtitle,
        HeatmapRenderer.ColorMode mode,
        HeatmapRenderer.ConvertMode convert)
    {
        string csv = Path.Combine(Path.GetTempPath(), "coded-gallery-" + Path.GetFileName(pngPath) + ".csv");
        try
        {
            await WriteGridCsvAsync(csv, data, header);
            // Same calls as the README quick start: CSV grid → heatmap image.
            using var heatmap = await HeatmapRenderer.CreateAsync(csv, pixelSize: 1.0);
            using SKBitmap bitmap = heatmap.ToBitmap(colorMode: mode, convertMode: convert);
            (double min, double max) = Scan(heatmap);
            using SKBitmap bar = ColorBar(min, max, mode, convert, bitmap.Width);
            FigureComposer.Save(bitmap, bar, title, subtitle, pngPath);
            Console.WriteLine($"  {Path.GetFileName(pngPath)}  {bitmap.Width}x{bitmap.Height}  from {data.GetLength(0)}x{data.GetLength(1)} grid CSV");
        }
        finally
        {
            TryDelete(csv);
        }
    }

    private static async Task RenderXyzAsync(double[,] data, string pngPath)
    {
        string csv = Path.Combine(Path.GetTempPath(), "coded-gallery-xyz.csv");
        try
        {
            await WriteXyzCsvAsync(csv, data);
            using var parser = await XyzCsvParser.CreateAsync(csv, zColNum: 3);
            double[,] grid = parser.Data;
            int expectedX = data.GetLength(0);
            int expectedY = data.GetLength(1);
            if (grid.GetLength(0) != expectedX || grid.GetLength(1) != expectedY)
            {
                throw new InvalidOperationException(
                    $"XYZ parser produced {grid.GetLength(0)}x{grid.GetLength(1)}, expected {expectedX}x{expectedY}.");
            }

            using var heatmap = new HeatmapRenderer(grid, pixelSize: 1.0, header: parser.Header);
            using SKBitmap bitmap = heatmap.ToBitmap(
                colorMode: HeatmapRenderer.ColorMode.Rainbow,
                convertMode: HeatmapRenderer.ConvertMode.None);
            (double min, double max) = Scan(heatmap);
            using SKBitmap bar = ColorBar(min, max, HeatmapRenderer.ColorMode.Rainbow, HeatmapRenderer.ConvertMode.None, bitmap.Width);
            FigureComposer.Save(
                bitmap,
                bar,
                "XYZ point cloud",
                "Rainbow  ·  regular grid loaded with XyzCsvParser",
                pngPath);
            Console.WriteLine($"  {Path.GetFileName(pngPath)}  {bitmap.Width}x{bitmap.Height}  from XYZ CSV");
        }
        finally
        {
            TryDelete(csv);
        }
    }

    private static (double Min, double Max) Scan(HeatmapRenderer heatmap)
    {
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        double[,] data = heatmap.Data;
        int width = heatmap.XSize;
        int height = heatmap.YSize;
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++)
            {
                double value = data[x, y];
                if (value < min) min = value;
                if (value > max) max = value;
            }
        }

        return (min, max);
    }

    private static SKBitmap ColorBar(
        double min,
        double max,
        HeatmapRenderer.ColorMode mode,
        HeatmapRenderer.ConvertMode convert,
        int width)
    {
        var ramp = new double[width, 1];
        double span = max - min;
        bool logScale = convert == HeatmapRenderer.ConvertMode.log || convert == HeatmapRenderer.ConvertMode.ln;
        for (int x = 0; x < width; x++)
        {
            double t = x / (double)Math.Max(1, width - 1);
            // Log modes map log10/ln of (value - min). A geometric ramp uses the whole palette.
            ramp[x, 0] = logScale && span > 1.0
                ? min + Math.Pow(span, t)
                : min + span * t;
        }

        using var renderer = new HeatmapRenderer(ramp, pixelSize: 1.0);
        return renderer.ToBitmap(min, max, mode, convert);
    }

    private static async Task WriteGridCsvAsync(string path, double[,] data, string header)
    {
        int width = data.GetLength(0);
        int height = data.GetLength(1);
        var line = new StringBuilder(width * 8);
        await using var writer = new StreamWriter(path, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteLineAsync("# " + header);
        for (int y = 0; y < height; y++)
        {
            line.Clear();
            for (int x = 0; x < width; x++)
            {
                if (x > 0)
                    line.Append(',');
                line.Append(data[x, y].ToString("G9", CultureInfo.InvariantCulture));
            }

            await writer.WriteLineAsync(line);
        }
    }

    private static async Task WriteXyzCsvAsync(string path, double[,] data)
    {
        int width = data.GetLength(0);
        int height = data.GetLength(1);
        await using var writer = new StreamWriter(path, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteLineAsync("# Synthetic XYZ point cloud on a regular grid");
        await writer.WriteLineAsync("X,Y,Z");
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                string xs = x.ToString(CultureInfo.InvariantCulture);
                string ys = y.ToString(CultureInfo.InvariantCulture);
                string zs = data[x, y].ToString("G9", CultureInfo.InvariantCulture);
                await writer.WriteLineAsync(xs + "," + ys + "," + zs);
            }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CodeD.CSV2Heatmap.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find the repository root (CodeD.CSV2Heatmap.sln).");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Temp file left behind is harmless.
        }
    }
}
