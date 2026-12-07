using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using static CodeD.HeatmapRenderer;

namespace CodeD.Tests
{
    /// <summary>
    /// HeatmapRenderer maps each value to a color through several hand-specialized copies of the same
    /// formula (row-major AVX2, column-major AVX2 tiles, Vector&lt;T&gt; fallback, scalar, out-of-range).
    /// Every copy must agree pixel-for-pixel with this straightforward reference; asserting only
    /// width/height/alpha let divergent copies ship before (see 5b415b4).
    /// </summary>
    [TestClass]
    public class RenderPathEquivalenceTests
    {
        private const int MaxIndex = 764;

        private static readonly (int W, int H)[] Sizes =
        {
            (3, 1),     // below the 16-pixel SIMD threshold: scalar path
            (73, 67),   // not a multiple of 4: 4x4 transpose body plus tails
            (211, 181), // >= ParallelPixelThreshold: parallel tiles / row strips
        };

        private static readonly ConvertMode[] ConvertModes = { ConvertMode.None, ConvertMode.log, ConvertMode.ln };
        private static readonly ColorMode[] ColorModes = { ColorMode.Rainbow, ColorMode.Monochorome, ColorMode.BlackPurpleWhite };

        [TestMethod]
        public void ColumnMajorArray_MatchesReference()
        {
            foreach (var (w, h) in Sizes)
            {
                var data = MakeData(w, h, seed: w * 31 + h);
                using var renderer = new HeatmapRenderer((double[,])data.Clone());
                AssertAllModesMatch(renderer, data, $"array {w}x{h}");
            }
        }

        [TestMethod]
        public async Task RowMajorBufferFromFile_MatchesReference()
        {
            foreach (var (w, h) in Sizes)
            {
                var path = WriteCsv(MakeData(w, h, seed: w * 17 + h));
                try
                {
                    using var renderer = await HeatmapRenderer.CreateAsync(path);
                    var parsed = (double[,])renderer.Data.Clone();
                    AssertAllModesMatch(renderer, parsed, $"file {w}x{h}");
                }
                finally
                {
                    File.Delete(path);
                }
            }
        }

        [TestMethod]
        public void OutOfRangeColor_MatchesReference()
        {
            var outOfRange = new SKColor(1, 2, 3);
            foreach (var (w, h) in Sizes)
            {
                var data = MakeData(w, h, seed: w + h);
                using var renderer = new HeatmapRenderer((double[,])data.Clone())
                {
                    EnablesOutOfRangeColor = true,
                    OutOfRangeColor = outOfRange,
                };
                const double min = 20.0, max = 80.0;
                foreach (var convert in ConvertModes)
                {
                    foreach (var color in ColorModes)
                    {
                        using var bmp = renderer.ToBitmap(min, max, color, convert);
                        var table = ReferenceTable(color);
                        for (int y = 0; y < h; y++)
                        {
                            for (int x = 0; x < w; x++)
                            {
                                double v = data[x, y];
                                var expected = v < min || v > max ? outOfRange : table[ReferenceIndex(v, min, max, convert)];
                                AssertPixel(expected, bmp.GetPixel(x, y), $"OOR {w}x{h} {convert}/{color}", x, y, v);
                            }
                        }
                    }
                }
            }
        }

        private static void AssertAllModesMatch(HeatmapRenderer renderer, double[,] data, string label)
        {
            int w = data.GetLength(0), h = data.GetLength(1);
            var ranges = new List<(double? Min, double? Max)> { (null, null), (5.0, 95.0), (0.001, 100.0) };
            foreach (var (minArg, maxArg) in ranges)
            {
                double min = minArg ?? DataMin(data);
                double max = maxArg ?? DataMax(data);
                foreach (var convert in ConvertModes)
                {
                    foreach (var color in ColorModes)
                    {
                        using var bmp = renderer.ToBitmap(minArg, maxArg, color, convert);
                        bmp.Width.Is(w);
                        bmp.Height.Is(h);
                        var table = ReferenceTable(color);
                        for (int y = 0; y < h; y++)
                        {
                            for (int x = 0; x < w; x++)
                            {
                                double v = data[x, y];
                                var expected = table[ReferenceIndex(v, min, max, convert)];
                                AssertPixel(expected, bmp.GetPixel(x, y), $"{label} [{minArg},{maxArg}] {convert}/{color}", x, y, v);
                            }
                        }
                    }
                }
            }
        }

        private static void AssertPixel(SKColor expected, SKColor actual, string label, int x, int y, double v)
        {
            if (expected != actual)
            {
                Assert.Fail($"{label}: pixel ({x},{y}) value {v.ToString("R", CultureInfo.InvariantCulture)} expected {expected} but was {actual}");
            }
        }

        /// <summary>The color index contract: linear (or log-of-offset) scaling of [min, max] onto [0, 764], truncated and clamped.</summary>
        private static int ReferenceIndex(double v, double min, double max, ConvertMode convert)
        {
            double range = max - min;
            double index;
            switch (convert)
            {
                case ConvertMode.None:
                    index = range != 0.0 ? (v - min) * (MaxIndex / range) : 0.0;
                    break;
                case ConvertMode.log:
                    index = range > 0.0 ? Math.Log10(v - min + double.Epsilon) * (MaxIndex / Math.Log10(range)) : 0.0;
                    break;
                default:
                    index = range > 0.0 ? Math.Log(v - min + double.Epsilon) * (MaxIndex / Math.Log(range)) : 0.0;
                    break;
            }
            if (double.IsNaN(index) || index < 0) return 0;
            if (index > MaxIndex) return MaxIndex;
            return (int)index;
        }

        private static SKColor[] ReferenceTable(ColorMode mode)
        {
            var c = new SKColor[MaxIndex + 1];
            for (int i = 0; i <= MaxIndex; i++)
            {
                switch (mode)
                {
                    case ColorMode.Rainbow:
                        c[i] = i < 255 ? new SKColor(0, (byte)i, 255)
                             : i < 510 ? new SKColor((byte)(i - 255), 255, (byte)(510 - i))
                             : new SKColor(255, (byte)(765 - i), 0);
                        break;
                    case ColorMode.Monochorome:
                        byte g = (byte)((i + 1) / 3);
                        c[i] = new SKColor(g, g, g);
                        break;
                    default:
                        int vis = i < 510 ? (i + 1) / 2 : i - 510;
                        c[i] = i < 510 ? new SKColor((byte)(vis / 2), 0, (byte)vis) : new SKColor(255, (byte)vis, 255);
                        break;
                }
            }
            return c;
        }

        /// <summary>Values in [0.001, 100) plus exact boundary hits, so clamping and tails are exercised.</summary>
        private static double[,] MakeData(int w, int h, int seed)
        {
            var rnd = new Random(seed);
            var d = new double[w, h];
            for (int x = 0; x < w; x++)
            {
                for (int y = 0; y < h; y++)
                {
                    d[x, y] = 0.001 + rnd.NextDouble() * 99.999;
                }
            }
            d[0, 0] = 0.001;
            d[w - 1, h - 1] = 100.0;
            return d;
        }

        private static string WriteCsv(double[,] data)
        {
            var sb = new StringBuilder();
            for (int y = 0; y < data.GetLength(1); y++)
            {
                for (int x = 0; x < data.GetLength(0); x++)
                {
                    if (x > 0) sb.Append(',');
                    sb.Append(data[x, y].ToString("R", CultureInfo.InvariantCulture));
                }
                sb.Append('\n');
            }
            var path = Path.Combine(Path.GetTempPath(), $"render-oracle-{Guid.NewGuid():N}.csv");
            File.WriteAllText(path, sb.ToString());
            return path;
        }

        private static double DataMin(double[,] d)
        {
            double m = double.MaxValue;
            foreach (var v in d) if (v < m) m = v;
            return m;
        }

        private static double DataMax(double[,] d)
        {
            double m = double.MinValue;
            foreach (var v in d) if (v > m) m = v;
            return m;
        }
    }
}
