using SkiaSharp;

namespace CodeD.CSV2Heatmap.Gallery;

internal static class FigureComposer
{
    public static void Save(SKBitmap heatmap, SKBitmap colorBar, string title, string subtitle, string path)
    {
        const int barHeight = 14;
        const int textBlock = 58;
        int width = heatmap.Width;
        int height = heatmap.Height + barHeight + textBlock;

        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        SKCanvas canvas = surface.Canvas;
        canvas.Clear(new SKColor(14, 17, 22));
        canvas.DrawBitmap(heatmap, 0, 0);

        var barDest = new SKRect(0, heatmap.Height, width, heatmap.Height + barHeight);
        using (var scalePaint = new SKPaint { FilterQuality = SKFilterQuality.Low, IsAntialias = false })
        {
            canvas.DrawBitmap(colorBar, barDest, scalePaint);
        }

        using var titlePaint = new SKPaint
        {
            Typeface = Typeface(bold: true),
            TextSize = 20,
            IsAntialias = true,
            Color = new SKColor(244, 246, 250),
            IsStroke = false
        };
        using var subPaint = new SKPaint
        {
            Typeface = Typeface(bold: false),
            TextSize = 15,
            IsAntialias = true,
            Color = new SKColor(168, 176, 188),
            IsStroke = false
        };

        float textTop = heatmap.Height + barHeight + 8;
        canvas.DrawText(title, 14, textTop + 18, titlePaint);
        canvas.DrawText(subtitle, 14, textTop + 40, subPaint);

        using SKImage image = surface.Snapshot();
        using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        png.SaveTo(stream);
    }

    private static SKTypeface Typeface(bool bold)
    {
        SKFontStyle style = bold ? SKFontStyle.Bold : SKFontStyle.Normal;
        foreach (string name in new[] { "Inter", "Liberation Sans", "DejaVu Sans" })
        {
            SKTypeface face = SKTypeface.FromFamilyName(name, style);
            if (face.FamilyName.Contains(name.Split(' ')[0], StringComparison.OrdinalIgnoreCase))
                return face;
            face.Dispose();
        }

        return SKTypeface.Default;
    }
}
