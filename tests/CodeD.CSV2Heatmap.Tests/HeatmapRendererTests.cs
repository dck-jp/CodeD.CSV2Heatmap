using Microsoft.VisualStudio.TestTools.UnitTesting;
using CodeD;
using SkiaSharp;
using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;

namespace CodeD.Tests
{
    [TestClass()]
    public class HeatmapRendererTests
    {
        [TestMethod]
        public void HeatmapRendererTest()
        {
            var src = new[,] { { 0.1, 0.1, 0.1 } };
            using var zmap = new HeatmapRenderer(src, 0);
            zmap.Data.IsNotNull();
        }

        [TestMethod]
        public async Task HeatmapRendererTest_FileRead1()
        {
            var testFilename01 = TestHelpers.GetTestFilePath("grid_test1.csv");
            using var zmap = await HeatmapRenderer.CreateAsync(testFilename01, 0);
            zmap.Data.GetLength(0).Is(3); // X方向
            zmap.Data.GetLength(1).Is(1); // Y方向
        }

        [TestMethod()]
        public async Task HeatmapRendererTest_FileRead2()
        {
            var testFilename02 = TestHelpers.GetTestFilePath("grid_test2.csv");
            using var zmap = await HeatmapRenderer.CreateAsync(testFilename02, 0);
            zmap.Data.GetLength(0).Is(3); // X方向
            zmap.Data.GetLength(1).Is(2); // Y方向
        }

        [TestMethod()]
        public async Task ToBitmapTest()
        {
            var testFilename01 = TestHelpers.GetTestFilePath("grid_test1.csv");
            using var zmap = await HeatmapRenderer.CreateAsync(testFilename01, 0);
            using var bitmap = zmap.ToBitmap();
            bitmap.Width.Is(3);
            bitmap.Height.Is(1);
        }

        [TestMethod()]
        public void ToBitmapTest_SIMD_vs_Normal_SmallData()
        {
            var smallData = new double[10, 10];
            for (int i = 0; i < 10; i++)
            {
                for (int j = 0; j < 10; j++)
                {
                    smallData[i, j] = (i + j) / 19.0;
                }
            }

            using var renderer = new HeatmapRenderer(smallData, 1.0);
            using var bitmap = renderer.ToBitmap(0, 1.0, HeatmapRenderer.ColorMode.Rainbow, HeatmapRenderer.ConvertMode.None);

            bitmap.Width.Is(10);
            bitmap.Height.Is(10);

            bitmap.GetPixel(0, 0).Alpha.Is((byte)255);
            bitmap.GetPixel(5, 5).Alpha.Is((byte)255);
            bitmap.GetPixel(9, 9).Alpha.Is((byte)255);
        }

        [TestMethod()]
        public void ToBitmapTest_SIMD_vs_Normal_LargeData()
        {
            var largeData = new double[32, 32];
            for (int i = 0; i < 32; i++)
            {
                for (int j = 0; j < 32; j++)
                {
                    largeData[i, j] = (i * 32 + j) / 1024.0;
                }
            }

            using var renderer = new HeatmapRenderer(largeData, 1.0);
            using var bitmap = renderer.ToBitmap(0, 1.0, HeatmapRenderer.ColorMode.Rainbow, HeatmapRenderer.ConvertMode.None);

            bitmap.Width.Is(32);
            bitmap.Height.Is(32);

            bitmap.GetPixel(0, 0).Alpha.Is((byte)255);
            bitmap.GetPixel(16, 16).Alpha.Is((byte)255);
            bitmap.GetPixel(31, 31).Alpha.Is((byte)255);
        }

        [TestMethod()]
        public void ToBitmapTest_SIMD_ConsistencyCheck()
        {
            // 非4倍数のサイズ(73x67)で4x4転置本体と端数ループの両方を検証
            const int w = 73;
            const int h = 67;
            var testData = new double[w, h];
            var random = new Random(12345);

            for (int i = 0; i < w; i++)
            {
                for (int j = 0; j < h; j++)
                {
                    testData[i, j] = 0.001 + random.NextDouble() * 99.0;
                }
            }

            using var renderer = new HeatmapRenderer(testData, 1.0);
            foreach (var mode in new[] { HeatmapRenderer.ConvertMode.None, HeatmapRenderer.ConvertMode.log, HeatmapRenderer.ConvertMode.ln })
            {
                using var bitmap = renderer.ToBitmap(0.001, 100.0, HeatmapRenderer.ColorMode.Rainbow, mode);
                bitmap.Width.Is(w);
                bitmap.Height.Is(h);

                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++)
                    {
                        var c = bitmap.GetPixel(x, y);
                        c.Alpha.Is((byte)255);
                    }
                }
            }
        }

        [TestMethod()]
        public async Task ToBitmapTest_RowMajorDirect_Matches_ColMajorData()
        {
            var assemblyLocation = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var root = Path.GetFullPath(Path.Combine(assemblyLocation, "..", "..", "..", "..", ".."));
            var filePath = Path.Combine(root, "samples", "grid_sample_temperature.csv");

            // 1. CreateAsync (Row-Major zero-copy path)
            using var rowMajorRenderer = await HeatmapRenderer.CreateAsync(filePath);
            using var bmpRowMajor = rowMajorRenderer.ToBitmap(null, null, HeatmapRenderer.ColorMode.Rainbow, HeatmapRenderer.ConvertMode.None);

            // 2. Materialize Data[,] and render via Col-Major path
            var dataCopy = (double[,])rowMajorRenderer.Data.Clone();
            using var colMajorRenderer = new HeatmapRenderer(dataCopy);
            using var bmpColMajor = colMajorRenderer.ToBitmap(null, null, HeatmapRenderer.ColorMode.Rainbow, HeatmapRenderer.ConvertMode.None);

            bmpRowMajor.Width.Is(bmpColMajor.Width);
            bmpRowMajor.Height.Is(bmpColMajor.Height);

            for (int y = 0; y < bmpRowMajor.Height; y++)
            {
                for (int x = 0; x < bmpRowMajor.Width; x++)
                {
                    bmpRowMajor.GetPixel(x, y).Is(bmpColMajor.GetPixel(x, y));
                }
            }
        }

        [TestMethod()]
        public void ToBitmapTest_SIMD_EdgeCases()
        {
            var edgeData = new double[20, 20];
            for (int i = 0; i < 20; i++)
            {
                for (int j = 0; j < 20; j++)
                {
                    if (i == 0 && j == 0)
                        edgeData[i, j] = 0.0;
                    else if (i == 19 && j == 19)
                        edgeData[i, j] = 1.0;
                    else
                        edgeData[i, j] = 0.5;
                }
            }

            using var renderer = new HeatmapRenderer(edgeData, 1.0);
            using var bitmap = renderer.ToBitmap(0, 1.0, HeatmapRenderer.ColorMode.Rainbow, HeatmapRenderer.ConvertMode.None);

            var colorMin = bitmap.GetPixel(0, 0);
            var colorMax = bitmap.GetPixel(19, 19);

            var minMaxDiff = Math.Abs(colorMin.Red - colorMax.Red) +
                             Math.Abs(colorMin.Green - colorMax.Green) +
                             Math.Abs(colorMin.Blue - colorMax.Blue);
            Assert.IsTrue(minMaxDiff > 0, "最小値と最大値で色が異なるはず");
        }

        [TestMethod()]
        public void ToBitmapTest_SIMD_ColorModes()
        {
            var testData = new double[30, 30];
            for (int i = 0; i < 30; i++)
            {
                for (int j = 0; j < 30; j++)
                {
                    testData[i, j] = (i + j) / 58.0;
                }
            }

            using var renderer = new HeatmapRenderer(testData, 1.0);

            using var bitmapRainbow = renderer.ToBitmap(0, 1.0, HeatmapRenderer.ColorMode.Rainbow);
            bitmapRainbow.Width.Is(30);
            bitmapRainbow.Height.Is(30);

            using var bitmapMono = renderer.ToBitmap(0, 1.0, HeatmapRenderer.ColorMode.Monochorome);
            bitmapMono.Width.Is(30);
            bitmapMono.Height.Is(30);

            using var bitmapBPW = renderer.ToBitmap(0, 1.0, HeatmapRenderer.ColorMode.BlackPurpleWhite);
            bitmapBPW.Width.Is(30);
            bitmapBPW.Height.Is(30);
        }

        [TestMethod()]
        public void ToBitmapTest_SIMD_ConvertModes()
        {
            var testData = new double[25, 25];
            for (int i = 0; i < 25; i++)
            {
                for (int j = 0; j < 25; j++)
                {
                    testData[i, j] = 1.0 + (i + j) / 10.0;
                }
            }

            using var renderer = new HeatmapRenderer(testData, 1.0);

            using var bitmapNone = renderer.ToBitmap(1.0, 6.0, HeatmapRenderer.ColorMode.Rainbow, HeatmapRenderer.ConvertMode.None);
            bitmapNone.Width.Is(25);

            using var bitmapLog = renderer.ToBitmap(1.0, 6.0, HeatmapRenderer.ColorMode.Rainbow, HeatmapRenderer.ConvertMode.log);
            bitmapLog.Width.Is(25);

            using var bitmapLn = renderer.ToBitmap(1.0, 6.0, HeatmapRenderer.ColorMode.Rainbow, HeatmapRenderer.ConvertMode.ln);
            bitmapLn.Width.Is(25);
        }

        [TestMethod()]
        public void GetPlaneCorrection_SquareGrid_RemovesTilt()
        {
            const int size = 64;
            var tilted = new double[size, size];
            for (int x = 0; x < size; x++)
            {
                for (int y = 0; y < size; y++)
                {
                    tilted[x, y] = 2.5 * x - 1.3 * y + 10.0;
                }
            }

            using var renderer = new HeatmapRenderer(tilted, pixelSize: 1.0);
            using var corrected = renderer.GetPlaneCorrection();

            for (int x = 0; x < size; x++)
            {
                for (int y = 0; y < size; y++)
                {
                    Assert.IsFalse(double.IsNaN(corrected.Data[x, y]));
                    Assert.IsTrue(Math.Abs(corrected.Data[x, y]) < 1e-9, $"Expected ~0 at ({x},{y}), got {corrected.Data[x, y]}");
                }
            }
        }
    }
}