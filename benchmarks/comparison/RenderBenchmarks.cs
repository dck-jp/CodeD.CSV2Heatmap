using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using CodeD;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using OxyPlot.SkiaSharp;
using SkiaSharp;

namespace CodeD.CSV2Heatmap.Comparison;

/// <summary>
/// Already-loaded square grid → heatmap image.
/// Axes, ticks, titles, and color bars are off. Output is one pixel per cell.
/// Raster benchmarks stop at the colored bitmap. Png benchmarks also encode PNG into memory.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(warmupCount: 2, iterationCount: 6)]
public class RenderBenchmarks
{
    [Params(512, 1024, 2048, 4000)]
    public int Size { get; set; }

    private double[,] _data = null!;
    private HeatmapRenderer _heatmap = null!;
    private ScottPlot.Plot _scottPlot = null!;
    private ScottPlot.Plottables.Heatmap _scottHeatmap = null!;
    private PlotModel _oxy = null!;
    private HeatMapSeries _oxySeries = null!;
    private PngExporter _oxyPng = null!;
    private MemoryStream _png = null!;

    [GlobalSetup]
    public void Setup()
    {
        _data = GridData.Create(Size);
        _heatmap = new HeatmapRenderer(_data, pixelSize: 1.0);

        _scottPlot = new ScottPlot.Plot();
        _scottHeatmap = _scottPlot.Add.Heatmap(_data);
        _scottHeatmap.Colormap = new ScottPlot.Colormaps.Jet();
        _scottHeatmap.Smooth = false;
        _scottPlot.Axes.Frameless();
        _scottPlot.Layout.Frameless();
        _scottPlot.HideGrid();
        _scottPlot.Axes.Margins(0, 0);

        _oxy = BuildOxyPlot(_data, Size);
        _oxySeries = (HeatMapSeries)_oxy.Series[0];
        _oxyPng = new PngExporter { Width = Size, Height = Size };
        _png = new MemoryStream();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _heatmap.Dispose();
        _scottPlot.Dispose();
        _png.Dispose();
    }

    [Benchmark(Baseline = true, Description = "CodeD raster")]
    public int CodeD_Raster()
    {
        using SKBitmap bitmap = _heatmap.ToBitmap(
            colorMode: HeatmapRenderer.ColorMode.Rainbow,
            convertMode: HeatmapRenderer.ConvertMode.None);
        return bitmap.Width + Marshal.ReadByte(bitmap.GetPixels());
    }

    [Benchmark(Description = "CodeD raster + PNG")]
    public int CodeD_Png()
    {
        using SKBitmap bitmap = _heatmap.ToBitmap(
            colorMode: HeatmapRenderer.ColorMode.Rainbow,
            convertMode: HeatmapRenderer.ConvertMode.None);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        _png.Position = 0;
        _png.SetLength(0);
        encoded.SaveTo(_png);
        return (int)_png.Length;
    }

    [Benchmark(Description = "ScottPlot raster")]
    public int ScottPlot_Raster()
    {
        // Update rebuilds the colored bitmap from the grid. GetImage composites the frameless plot.
        _scottHeatmap.Update();
        using ScottPlot.Image image = _scottPlot.GetImage(Size, Size);
        return image.Width * image.Height;
    }

    [Benchmark(Description = "ScottPlot raster + PNG")]
    public int ScottPlot_Png()
    {
        _scottHeatmap.Update();
        byte[] png = _scottPlot.GetImageBytes(Size, Size, ScottPlot.ImageFormat.Png);
        return png.Length;
    }

    [Benchmark(Description = "OxyPlot raster")]
    public int OxyPlot_Raster()
    {
        // Invalidate + Update rebuilds the colored bitmap. Render draws it.
        // PngExporter does this itself; the raster path has to ask for it.
        _oxySeries.Invalidate();
        ((IPlotModel)_oxy).Update(true);
        var info = new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        using var context = new SkiaRenderContext
        {
            SkCanvas = surface.Canvas,
            RenderTarget = RenderTarget.PixelGraphic
        };
        ((IPlotModel)_oxy).Render(context, new OxyRect(0, 0, Size, Size));
        using SKImage image = surface.Snapshot();
        using SKPixmap pixmap = image.PeekPixels();
        return pixmap.Width + Marshal.ReadByte(pixmap.GetPixels());
    }

    [Benchmark(Description = "OxyPlot raster + PNG")]
    public int OxyPlot_Png()
    {
        _oxySeries.Invalidate();
        _png.Position = 0;
        _png.SetLength(0);
        _oxyPng.Export(_oxy, _png);
        return (int)_png.Length;
    }

    internal static PlotModel BuildOxyPlot(double[,] data, int size)
    {
        var model = new PlotModel
        {
            Background = OxyColors.White,
            PlotAreaBorderThickness = new OxyThickness(0),
            Padding = new OxyThickness(0),
            PlotMargins = new OxyThickness(0)
        };
        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Bottom,
            IsAxisVisible = false,
            Minimum = -0.5,
            Maximum = size - 0.5
        });
        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            IsAxisVisible = false,
            Minimum = -0.5,
            Maximum = size - 0.5
        });
        model.Axes.Add(new LinearColorAxis
        {
            Palette = OxyPalettes.Jet(256),
            Position = AxisPosition.None,
            IsAxisVisible = false,
            Key = "HeatColors"
        });
        model.Series.Add(new HeatMapSeries
        {
            X0 = 0,
            X1 = size - 1,
            Y0 = 0,
            Y1 = size - 1,
            Data = data,
            Interpolate = false,
            RenderMethod = HeatMapRenderMethod.Bitmap,
            ColorAxisKey = "HeatColors",
            LabelFontSize = 0
        });
        return model;
    }
}
