using System.Diagnostics;
using System.Numerics;
using System.Runtime.Intrinsics.X86;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Running;
using CodeD;
using SkiaSharp;

namespace CodeD.CSV2Heatmap.Comparison;

/// <summary>
/// Cross-library heatmap timings.
///
///   dotnet run -c Release --project benchmarks/comparison -- --smoke
///   dotnet run -c Release --project benchmarks/comparison
///
/// --smoke renders one image per library (and times one pass at each size) so a
/// bad setup fails before BenchmarkDotNet. The numbers in the README come from
/// the BenchmarkDotNet run, not from --smoke.
/// </summary>
internal static class Program
{
    private static void Main(string[] args)
    {
        if (args.Any(a => a == "--smoke"))
        {
            Smoke();
            return;
        }

        string artifacts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "BenchmarkDotNet.Artifacts"));
        Directory.CreateDirectory(artifacts);
        IConfig config = DefaultConfig.Instance.WithArtifactsPath(artifacts);
        string[] bdnArgs = args.Length == 0 ? new[] { "--filter", "*" } : args;
        BenchmarkSwitcher.FromTypes(new[] { typeof(RenderBenchmarks) }).Run(bdnArgs, config);
    }

    private static void Smoke()
    {
        Console.WriteLine(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
        Console.WriteLine(System.Runtime.InteropServices.RuntimeInformation.OSDescription);
        Console.WriteLine($"Processors={Environment.ProcessorCount} Vector<double>.Count={Vector<double>.Count} AVX2={Avx2.IsSupported}");
        Console.WriteLine("CodeD=" + typeof(HeatmapRenderer).Assembly.GetName().Version);
        Console.WriteLine("ScottPlot=" + typeof(ScottPlot.Plot).Assembly.GetName().Version);
        Console.WriteLine("OxyPlot=" + typeof(OxyPlot.PlotModel).Assembly.GetName().Version);
        Console.WriteLine("SkiaSharp=" + typeof(SKBitmap).Assembly.GetName().Version);

        const int preview = 128;
        string dir = Path.Combine(Path.GetTempPath(), "coded-comparison-smoke");
        Directory.CreateDirectory(dir);
        double[,] previewData = GridData.Create(preview);

        using (var heatmap = new HeatmapRenderer(previewData, 1.0))
        using (SKBitmap bitmap = heatmap.ToBitmap())
        using (SKImage image = SKImage.FromBitmap(bitmap))
        using (SKData png = image.Encode(SKEncodedImageFormat.Png, 100))
        using (var stream = File.Create(Path.Combine(dir, "coded.png")))
        {
            png.SaveTo(stream);
            RequireVarying(bitmap, "CodeD");
        }

        using (var plot = new ScottPlot.Plot())
        {
            var hm = plot.Add.Heatmap(previewData);
            hm.Colormap = new ScottPlot.Colormaps.Jet();
            hm.Smooth = false;
            plot.Axes.Frameless();
            plot.Layout.Frameless();
            plot.HideGrid();
            plot.Axes.Margins(0, 0);
            hm.Update();
            byte[] scottPng = plot.GetImageBytes(preview, preview, ScottPlot.ImageFormat.Png);
            File.WriteAllBytes(Path.Combine(dir, "scottplot.png"), scottPng);
            RequirePng(scottPng, "ScottPlot");
        }

        var oxy = RenderBenchmarks.BuildOxyPlot(previewData, preview);
        var exporter = new OxyPlot.SkiaSharp.PngExporter { Width = preview, Height = preview };
        using (var stream = File.Create(Path.Combine(dir, "oxyplot.png")))
            exporter.Export(oxy, stream);
        RequirePng(File.ReadAllBytes(Path.Combine(dir, "oxyplot.png")), "OxyPlot");

        Console.WriteLine("Smoke images: " + dir);

        foreach (int size in new[] { 512, 1024, 2048, 4000 })
        {
            Console.WriteLine($"-- size {size} --");
            double[,] data = GridData.Create(size);
            using var heatmap = new HeatmapRenderer(data, 1.0);
            Time("CodeD raster", () =>
            {
                using SKBitmap bitmap = heatmap.ToBitmap();
                return bitmap.Width;
            });
            Time("CodeD png", () =>
            {
                using SKBitmap bitmap = heatmap.ToBitmap();
                using SKImage image = SKImage.FromBitmap(bitmap);
                using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);
                return (int)png.Size;
            });

            using var scott = new ScottPlot.Plot();
            var heat = scott.Add.Heatmap(data);
            heat.Colormap = new ScottPlot.Colormaps.Jet();
            heat.Smooth = false;
            scott.Axes.Frameless();
            scott.Layout.Frameless();
            scott.HideGrid();
            scott.Axes.Margins(0, 0);
            Time("ScottPlot update", () => { heat.Update(); return 1; });
            Time("ScottPlot image", () =>
            {
                using ScottPlot.Image image = scott.GetImage(size, size);
                return image.Width;
            });
            Time("ScottPlot update+png", () =>
            {
                heat.Update();
                return scott.GetImageBytes(size, size, ScottPlot.ImageFormat.Png).Length;
            });

            var model = RenderBenchmarks.BuildOxyPlot(data, size);
            var series = (OxyPlot.Series.HeatMapSeries)model.Series[0];
            var pngExporter = new OxyPlot.SkiaSharp.PngExporter { Width = size, Height = size };
            Time("OxyPlot update", () =>
            {
                series.Invalidate();
                ((OxyPlot.IPlotModel)model).Update(true);
                return 1;
            });
            Time("OxyPlot raster", () =>
            {
                series.Invalidate();
                ((OxyPlot.IPlotModel)model).Update(true);
                var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(info);
                using var context = new OxyPlot.SkiaSharp.SkiaRenderContext
                {
                    SkCanvas = surface.Canvas,
                    RenderTarget = OxyPlot.SkiaSharp.RenderTarget.PixelGraphic
                };
                ((OxyPlot.IPlotModel)model).Render(context, new OxyPlot.OxyRect(0, 0, size, size));
                using SKPixmap? pixmap = surface.PeekPixels();
                return pixmap?.Width ?? 0;
            });
            Time("OxyPlot png", () =>
            {
                series.Invalidate();
                using var ms = new MemoryStream();
                pngExporter.Export(model, ms);
                return (int)ms.Length;
            });
        }
    }

    private static void Time(string name, Func<int> action)
    {
        int sink = action();
        var watch = Stopwatch.StartNew();
        sink = action();
        watch.Stop();
        Console.WriteLine($"  {name,-22} {watch.Elapsed.TotalMilliseconds,10:0.0} ms  (result {sink})");
    }

    private static void RequireVarying(SKBitmap bitmap, string name)
    {
        SKColor a = bitmap.GetPixel(0, 0);
        SKColor b = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        SKColor c = bitmap.GetPixel(bitmap.Width - 1, bitmap.Height - 1);
        if (a == b && b == c)
            throw new InvalidOperationException(name + " rendered a flat image.");
        Console.WriteLine($"{name} preview ok {bitmap.Width}x{bitmap.Height}");
    }

    private static void RequirePng(byte[] png, string name)
    {
        if (png.Length < 32 || png[0] != 0x89 || png[1] != 0x50)
            throw new InvalidOperationException(name + " did not produce a PNG.");
        Console.WriteLine($"{name} preview ok {png.Length} bytes");
    }
}
