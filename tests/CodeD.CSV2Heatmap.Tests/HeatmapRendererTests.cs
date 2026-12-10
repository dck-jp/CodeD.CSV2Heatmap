using Microsoft.VisualStudio.TestTools.UnitTesting;
using CodeD;
using SkiaSharp;
using System;
using System.Threading.Tasks;

namespace CodeD.Tests
{
    [TestClass]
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
            zmap.Data.GetLength(0).Is(3);
            zmap.Data.GetLength(1).Is(1);
        }

        [TestMethod]
        public async Task HeatmapRendererTest_FileRead2()
        {
            var testFilename02 = TestHelpers.GetTestFilePath("grid_test2.csv");
            using var zmap = await HeatmapRenderer.CreateAsync(testFilename02, 0);
            zmap.Data.GetLength(0).Is(3);
            zmap.Data.GetLength(1).Is(2);
        }

        [TestMethod]
        public async Task ToBitmapTest()
        {
            var testFilename01 = TestHelpers.GetTestFilePath("grid_test1.csv");
            using var zmap = await HeatmapRenderer.CreateAsync(testFilename01, 0);
            using var bitmap = zmap.ToBitmap();
            bitmap.Width.Is(3);
            bitmap.Height.Is(1);
        }

        [TestMethod]
        public async Task ToBitmapTest_RowMajorDirect_Matches_ColMajorData()
        {
            var filePath = TestHelpers.GetSampleFilePath("grid_sample_temperature.csv");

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

        [TestMethod]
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

        [TestMethod]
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

        [TestMethod]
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

        [TestMethod]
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

        [TestMethod]
        public void Constructor_InvalidArguments_Throw()
        {
#pragma warning disable IDISP005 // 例外検証用のラムダが返すインスタンスは生成されても破棄対象ではないため抑止する
            Assert.ThrowsException<ArgumentNullException>(() => new HeatmapRenderer(null));

            var data = new double[1, 1];
            double[] invalidPixelSizes = { -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity };
            foreach (var pixelSize in invalidPixelSizes)
            {
                var ex = Assert.ThrowsException<ArgumentOutOfRangeException>(() => new HeatmapRenderer(data, pixelSize));
                Assert.AreEqual("pixelSize", ex.ParamName);
            }
#pragma warning restore IDISP005
        }

        [TestMethod]
        public void ToBitmap_NoArgs_SetsMinMaxFromData()
        {
            var data = new double[,] { { -5.0, 0.0, 10.0 }, { 42.0, 3.5, -1.25 } };

            using var renderer = new HeatmapRenderer(data);
            using var bitmap = renderer.ToBitmap();

            renderer.Min.Is(-5.0);
            renderer.Max.Is(42.0);
        }

        [TestMethod]
        public async Task GetColumnData_And_GetRowData_OutOfRange_Throw()
        {
#pragma warning disable IDISP005 // 例外検証用のラムダが返すインスタンスは生成されても破棄対象ではないため抑止する
            using (var direct = new HeatmapRenderer(new double[3, 2]))
            {
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetColumnData(-1));
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetColumnData(3));
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetRowData(-1));
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetRowData(2));
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetTrim(-1, 0, 1, 1));
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetTrim(0, -1, 1, 1));
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetTrim(0, 0, -1, 1));
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetTrim(0, 0, 1, -1));
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetTrim(0, 0, 4, 1));
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetTrim(0, 0, 1, 3));
                Assert.ThrowsException<ArgumentOutOfRangeException>(() => direct.GetRotate(double.NaN));
            }

            var filePath = TestHelpers.GetTestFilePath("grid_test2.csv");
            using var pooled = await HeatmapRenderer.CreateAsync(filePath);
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => pooled.GetColumnData(-1));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => pooled.GetColumnData(3));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => pooled.GetRowData(-1));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => pooled.GetRowData(2));
#pragma warning restore IDISP005
        }

        [TestMethod]
        public void GetRotate_PiOver2_NonSquare_SwapsSizeAndKeepsPixelSize()
        {
            var data = new double[10, 4];
            for (int x = 0; x < 10; x++)
            {
                for (int y = 0; y < 4; y++)
                {
                    data[x, y] = 7.0;
                }
            }

            using var renderer = new HeatmapRenderer(data, pixelSize: 2.5);
            using var rotated = renderer.GetRotate(Math.PI / 2.0);

            rotated.XSize.Is(4);
            rotated.YSize.Is(10);
            rotated.PixelSize.Is(2.5);

            bool foundSourceValue = false;
            for (int x = 0; x < rotated.XSize; x++)
            {
                for (int y = 0; y < rotated.YSize; y++)
                {
                    double value = rotated.Data[x, y];
                    Assert.IsFalse(double.IsNaN(value), $"Rotated cell ({x},{y}) must not be NaN.");
                    Assert.IsTrue(value == 0.0 || value == 7.0, $"Rotated cell ({x},{y}) must be 0.0 or the source value 7.0, got {value}.");
                    if (value == 7.0) foundSourceValue = true;
                }
            }
            Assert.IsTrue(foundSourceValue, "At least one rotated cell must contain the source value.");
        }

        [TestMethod]
        public void ToBitmap_AllNaN_DoesNotThrowAndSetsNaNRange()
        {
            var data = new double[20, 20];
            for (int x = 0; x < 20; x++)
            {
                for (int y = 0; y < 20; y++)
                {
                    data[x, y] = double.NaN;
                }
            }

            using var renderer = new HeatmapRenderer(data);
            using var bitmap = renderer.ToBitmap();

            bitmap.Width.Is(20);
            bitmap.Height.Is(20);
            Assert.IsTrue(double.IsNaN(renderer.Min));
            Assert.IsTrue(double.IsNaN(renderer.Max));
        }

        [TestMethod]
        public void DisposedRenderer_ThrowsObjectDisposedException()
        {
#pragma warning disable IDISP005, IDISP016, IDISP017 // Dispose 済みインスタンスへのアクセスを検証するテストのため抑止する
            var renderer = new HeatmapRenderer(new double[,] { { 1.0, 2.0 }, { 3.0, 4.0 } });
            renderer.Dispose();

            Assert.ThrowsException<ObjectDisposedException>(() => { var _ = renderer.Data; });
            Assert.ThrowsException<ObjectDisposedException>(() => renderer.ToBitmap());
            Assert.ThrowsException<ObjectDisposedException>(() => renderer.GetColumnData(0));
            Assert.ThrowsException<ObjectDisposedException>(() => renderer.GetRowData(0));
            Assert.ThrowsException<ObjectDisposedException>(() => renderer.GetTrim(0, 0, 1, 1));
            Assert.ThrowsException<ObjectDisposedException>(() => renderer.GetRotate(0));
#pragma warning restore IDISP005, IDISP016, IDISP017
        }
    }
}
