using System;
using System.Buffers;
using System.IO;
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
            var xyzPath = TestHelpers.GetSampleFilePath("xyz_sample_star.csv");
            var gridPath = TestHelpers.GetSampleFilePath("grid_sample_star.csv");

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

        [TestMethod]
        public async Task CreateAsync_InvalidFilePath_ThrowsBeforeFileAccess()
        {
#pragma warning disable IDISP005 // 例外検証用のラムダが返すタスクは生成されても破棄対象ではないため抑止する
            await Assert.ThrowsExceptionAsync<ArgumentNullException>(() => XyzCsvParser.CreateAsync(null, zColNum: 3));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => XyzCsvParser.CreateAsync(string.Empty, zColNum: 3));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => XyzCsvParser.CreateAsync("   ", zColNum: 3));
#pragma warning restore IDISP005
        }

        [TestMethod]
        public async Task CreateAsync_TinyStepHugeGrid_ThrowsInvalidDataException()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"xyz_test_{Guid.NewGuid():N}.csv");
            try
            {
                var content = "0,0,1\r\n1e-5,1e-5,2\r\n100,100,3\r\n";
                File.WriteAllText(tempFile, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

#pragma warning disable IDISP005 // 例外検証用のラムダが返すタスクは生成されても破棄対象ではないため抑止する
                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => XyzCsvParser.CreateAsync(tempFile, zColNum: 3));
#pragma warning restore IDISP005
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [TestMethod]
        public async Task CreateAsync_AllNaNCoordinates_DataIsNull()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"xyz_test_{Guid.NewGuid():N}.csv");
            try
            {
                var content = "NaN,NaN,1\r\nNaN,NaN,2\r\nNaN,NaN,3\r\n";
                File.WriteAllText(tempFile, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                using var xyz = await XyzCsvParser.CreateAsync(tempFile, zColNum: 3);
                Assert.IsNull(xyz.Data);
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [TestMethod]
        public async Task DisposedParser_ThrowsObjectDisposedException()
        {
#pragma warning disable IDISP005, IDISP016, IDISP017 // Dispose 済みインスタンスへのアクセスを検証するテストのため抑止する
            var filePath = TestHelpers.GetTestFilePath("sample_tab_separated.txt");
            var xyz = await XyzCsvParser.CreateAsync(filePath, zColNum: 3);
            Assert.IsNotNull(xyz.Data);
            xyz.Dispose();

            Assert.ThrowsException<ObjectDisposedException>(() => { var _ = xyz.Data; });
            Assert.ThrowsException<ObjectDisposedException>(() => xyz.GetRowMajorBuffer());
            Assert.ThrowsException<ObjectDisposedException>(() => xyz.ExtractRowMajorBuffer());
#pragma warning restore IDISP005, IDISP016, IDISP017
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
    }
}
