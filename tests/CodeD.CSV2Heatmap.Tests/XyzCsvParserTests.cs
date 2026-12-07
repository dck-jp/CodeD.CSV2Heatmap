using System;
using System.Buffers;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using CodeD;

namespace CodeD.Tests
{
    [TestClass]
    public class XyzCsvParserTests
    {
        [TestMethod]
        public async Task XyzCsvParser_TabSeparated_WithHeader_Test()
        {
            var filePath = TestHelpers.GetTestFilePath("sample_tab_separated.txt");
            using var xyz = await XyzCsvParser.CreateAsync(filePath, zColNum: 3);
            var array = xyz.Data;
            var header = xyz.Header;

            Assert.IsNotNull(xyz);
            Assert.IsNotNull(array);
            Assert.IsTrue(header.Contains("header1"));
            Assert.IsTrue(header.Contains("header2"));
            Assert.AreEqual(3, array.GetLength(0));
            Assert.AreEqual(2, array.GetLength(1));
            Assert.AreEqual(10.5, array[0, 0]);
            Assert.AreEqual(15.0, array[2, 1]);
        }

        [TestMethod]
        public async Task XyzCsvParser_CommaSeparated_Test()
        {
            var filePath = TestHelpers.GetTestFilePath("sample_comma_separated.txt");
            using var xyz = await XyzCsvParser.CreateAsync(filePath, zColNum: 3);
            var array = xyz.Data;
            var header = xyz.Header;

            Assert.IsNotNull(xyz);
            Assert.IsNotNull(array);
            Assert.IsTrue(header.Contains("テストデータ"));
            Assert.AreEqual(3, array.GetLength(0));
            Assert.AreEqual(2, array.GetLength(1));
        }

        [TestMethod]
        public async Task XyzCsvParser_RealData_Test()
        {
            var filePath = TestHelpers.GetTestFilePath("sample_real_data.txt");
            using var xyz = await XyzCsvParser.CreateAsync(filePath, zColNum: 3);
            var header = xyz.Header;
            var array = xyz.Data;

            Assert.IsNotNull(xyz);
            Assert.IsNotNull(array);
            Assert.IsTrue(header.Contains("データ開始"));
            Assert.AreEqual(3, array.GetLength(0));
            Assert.AreEqual(3, array.GetLength(1));
            Assert.IsFalse(double.IsNaN(array[0, 0]));
        }

        [TestMethod]
        public async Task XyzCsvParser_InvalidColumnNumber_Test()
        {
            var filePath = TestHelpers.GetTestFilePath("sample_tab_separated.txt");
            using var xyz = await XyzCsvParser.CreateAsync(filePath, zColNum: 10);
            var array = xyz.Data;

            Assert.IsNotNull(xyz);
            Assert.IsNull(array);
        }

        [TestMethod]
        public async Task XyzCsvParser_HeaderParsing_Test()
        {
            var filePath = TestHelpers.GetTestFilePath("sample_tab_separated.txt");
            using var xyz = await XyzCsvParser.CreateAsync(filePath, zColNum: 3);

            Assert.IsNotNull(xyz.Header);
            Assert.IsTrue(xyz.Header.Length > 0);
            var headerLines = xyz.Header.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.IsTrue(headerLines.Length >= 2);
        }

        [TestMethod]
        public async Task XyzCsvParser_CreateAsync_Test()
        {
            var filePath = TestHelpers.GetTestFilePath("sample_tab_separated.txt");
            using var xyz = await XyzCsvParser.CreateAsync(filePath, zColNum: 3);
            var array = xyz.Data;
            var header = xyz.Header;

            Assert.IsNotNull(xyz);
            Assert.IsNotNull(array);
            Assert.IsTrue(header.Contains("header1"));
            Assert.IsTrue(header.Contains("header2"));
            Assert.AreEqual(3, array.GetLength(0));
            Assert.AreEqual(2, array.GetLength(1));
        }

        [TestMethod]
        public async Task XyzCsvParser_ZeroCopyBuffer_And_Extract_Test()
        {
            var filePath = TestHelpers.GetTestFilePath("sample_tab_separated.txt");
            using var xyz = await XyzCsvParser.CreateAsync(filePath, zColNum: 3);

            // True zero-copy: row-major buffer must exist BEFORE accessing Data[,]
            var mem = xyz.GetRowMajorBuffer(createIfMissing: false);
            Assert.IsFalse(mem.IsEmpty);
            Assert.AreEqual(6, mem.Length);
            Assert.AreEqual(10.5, mem.Span[0]);
            Assert.AreEqual(15.0, mem.Span[5]);

            var extracted = xyz.ExtractRowMajorBuffer(createIfMissing: false);
            try
            {
                Assert.IsNotNull(extracted);
                Assert.ThrowsException<InvalidOperationException>(() => { var _ = xyz.Data; });
            }
            finally
            {
                ArrayPool<double>.Shared.Return(extracted);
            }
        }

        [TestMethod]
        public async Task XyzSampleStar_Matches_GridSampleStar_Test()
        {
            var assemblyLocation = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var root = Path.GetFullPath(Path.Combine(assemblyLocation, "..", "..", "..", "..", ".."));
            var xyzPath = Path.Combine(root, "samples", "xyz_sample_star.csv");
            var gridPath = Path.Combine(root, "samples", "grid_sample_star.csv");

            using var xyz = await XyzCsvParser.CreateAsync(xyzPath, zColNum: 3);
            using var grid = await GridCsvParser.CreateAsync(gridPath);

            Assert.AreEqual(grid.XSize, xyz.XSize);
            Assert.AreEqual(grid.YSize, xyz.YSize);
            Assert.AreEqual(grid.Min, xyz.Min);
            Assert.AreEqual(grid.Max, xyz.Max);

            AssertBuffersEqual(
                grid.GetRowMajorBuffer(createIfMissing: false),
                xyz.GetRowMajorBuffer(createIfMissing: false));
        }

        private static void AssertBuffersEqual(ReadOnlyMemory<double> expectedMem, ReadOnlyMemory<double> actualMem)
        {
            ReadOnlySpan<double> expected = expectedMem.Span;
            ReadOnlySpan<double> actual = actualMem.Span;
            Assert.AreEqual(expected.Length, actual.Length);

            for (int i = 0; i < expected.Length; i++)
            {
                Assert.AreEqual(expected[i], actual[i], $"Mismatch at index {i}");
            }
        }

        [TestMethod]
        public async Task XyzCsvParser_NonUtf8Fallback_PreservesMissingAsNaN_AndMatchesUtf8()
        {
            string utf8File = Path.Combine(Path.GetTempPath(), $"xyz_utf8_{Guid.NewGuid():N}.csv");
            string utf16File = Path.Combine(Path.GetTempPath(), $"xyz_utf16_{Guid.NewGuid():N}.csv");
            try
            {
                var content = "X,Y,Z\r\n0,0,10.0\r\n1,0,invalid\r\n0,1,20.0\r\n1,1,30.0\r\n   \r\n";
                File.WriteAllText(utf8File, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.WriteAllText(utf16File, content, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

                using var pUtf8 = await XyzCsvParser.CreateAsync(utf8File, zColNum: 3);
                using var pUtf16 = await XyzCsvParser.CreateAsync(utf16File, zColNum: 3);

                foreach (var p in new[] { pUtf8, pUtf16 })
                {
                    Assert.AreEqual(2, p.XSize);
                    Assert.AreEqual(2, p.YSize);
                    Assert.AreEqual(10.0, p.Min);
                    Assert.AreEqual(30.0, p.Max);
                    Assert.AreEqual(10.0, p.Data[0, 0]);
                    Assert.IsTrue(double.IsNaN(p.Data[1, 0]), $"Expected NaN for invalid token, got {p.Data[1, 0]}");
                    Assert.AreEqual(20.0, p.Data[0, 1]);
                    Assert.AreEqual(30.0, p.Data[1, 1]);
                }
            }
            finally
            {
                if (File.Exists(utf8File)) File.Delete(utf8File);
                if (File.Exists(utf16File)) File.Delete(utf16File);
            }
        }
    }
}