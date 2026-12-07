using Microsoft.VisualStudio.TestTools.UnitTesting;
using CodeD;
using System;
using System.Buffers;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace CodeD.Tests
{
    [TestClass()]
    public class ZMapParserTests
    {
        [TestMethod]
        public async Task GridCsvParserTest1()
        {
            var filePath = TestHelpers.GetTestFilePath("grid_test1.csv");
            using var p = await GridCsvParser.CreateAsync(filePath);
            p.YSize.Is(1);
            p.XSize.Is(3);
            p.Data[0, 0].Is(0.1);
        }

        [TestMethod]
        public async Task GridCsvParserTest2()
        {
            var filePath = TestHelpers.GetTestFilePath("grid_test2.csv");
            using var p = await GridCsvParser.CreateAsync(filePath);
            p.YSize.Is(2);
            p.XSize.Is(3);
            p.Data[2, 1].Is(0.2);
        }

        [TestMethod()]
        public async Task CreateRawDataTest1()
        {
            var filePath = TestHelpers.GetTestFilePath("grid_test1.csv");
            using var p = await GridCsvParser.CreateAsync(filePath);
            var s = p.AsDynamic().CreateRawData(filePath) as string[];
            s.Length.Is(1);
        }

        [TestMethod()]
        public async Task CreateRawDataTest2()
        {
            var filePath = TestHelpers.GetTestFilePath("grid_test2.csv");
            using var p = await GridCsvParser.CreateAsync(filePath);
            var s = p.AsDynamic().CreateRawData(filePath) as string[];
            s.Length.Is(2);
        }

        [TestMethod()]
        public async Task GetSplitCharTest1()
        {
            var filePath = TestHelpers.GetTestFilePath("grid_test1.csv");
            using var p = await GridCsvParser.CreateAsync(filePath);
            var raw = p.AsDynamic().CreateRawData(filePath) as string[];
            var s = p.AsDynamic().SplitHeader(raw) as string[];
            s.Length.Is(1);
        }

        [TestMethod()]
        public async Task GetSplitCharTest2()
        {
            var filePath = TestHelpers.GetTestFilePath("grid_test2.csv");
            using var p = await GridCsvParser.CreateAsync(filePath);
            var raw = p.AsDynamic().CreateRawData(filePath) as string[];
            var s = p.AsDynamic().SplitHeader(raw) as string[];
            s.Length.Is(2);
        }

        [TestMethod]
        public async Task GridSampleStarParsingTest()
        {
            var assemblyLocation = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var root = Path.GetFullPath(Path.Combine(assemblyLocation, "..", "..", "..", "..", ".."));
            var filePath = Path.Combine(root, "samples", "grid_sample_star.csv");

            using var p = await GridCsvParser.CreateAsync(filePath);

            p.XSize.Is(2943);
            p.YSize.Is(1962);
            Assert.IsNotNull(p.Data);
            p.Min.Is(4.0);
            p.Max.Is(254.0);
            Assert.IsFalse(string.IsNullOrEmpty(p.Header));
            Assert.IsTrue(p.Header.Contains("width"));
        }

        [TestMethod]
        public async Task GetRowMajorBuffer_ZeroCopy_And_Extract_Constraints()
        {
            var assemblyLocation = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var root = Path.GetFullPath(Path.Combine(assemblyLocation, "..", "..", "..", "..", ".."));
            var filePath = Path.Combine(root, "samples", "grid_sample_star.csv");

            // Reference parser to materialize Data[,]
            using var refParser = await GridCsvParser.CreateAsync(filePath);
            var expected = new double[refParser.XSize * refParser.YSize];
            for (int c = 0; c < refParser.XSize; c++)
            {
                for (int r = 0; r < refParser.YSize; r++)
                {
                    expected[r * refParser.XSize + c] = refParser.Data[c, r];
                }
            }

            // Fresh parser: verify true zero-copy buffer BEFORE accessing Data[,]
            using var p = await GridCsvParser.CreateAsync(filePath);
            var mem = p.GetRowMajorBuffer(createIfMissing: false);
            Assert.IsFalse(mem.IsEmpty);
            Assert.AreEqual(p.XSize * p.YSize, mem.Length);
            Assert.IsTrue(MemoryMarshal.TryGetArray(mem, out ArraySegment<double> seg));
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.AreEqual(expected[i], seg.Array[seg.Offset + i]);
            }

            // Extract ownership directly without materializing Data[,]
            var buf = p.ExtractRowMajorBuffer(createIfMissing: false);
            try
            {
                Assert.IsNotNull(buf);
                Assert.IsTrue(buf.Length >= expected.Length);
                for (int i = 0; i < expected.Length; i++)
                {
                    Assert.AreEqual(expected[i], buf[i]);
                }

                Assert.ThrowsException<InvalidOperationException>(() => { var _ = p.Data; });
            }
            finally
            {
                ArrayPool<double>.Shared.Return(buf);
            }
        }

        [TestMethod]
        public async Task Parse_ScientificNotation_Negative_And_InvalidCellInBody()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"grid_test_{Guid.NewGuid():N}.csv");
            try
            {
                // 1行目: ヘッダ, 2行目: 数値のみ(本体開始・負数・指数表記), 3行目: 本体内の不正値(NaN化対象)
                var content = "# Header line\r\n-12.5,1.25e-3,100.0\r\n-0.005,invalid,42\r\n";
                File.WriteAllText(tempFile, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

                using var p = await GridCsvParser.CreateAsync(tempFile);
                p.XSize.Is(3);
                p.YSize.Is(2);
                p.Min.Is(-12.5);
                p.Max.Is(100.0);
                p.Data[0, 0].Is(-12.5);
                p.Data[1, 0].Is(1.25e-3);
                p.Data[2, 0].Is(100.0);
                p.Data[0, 1].Is(-0.005);
                Assert.IsTrue(double.IsNaN(p.Data[1, 1]));
                p.Data[2, 1].Is(42.0);
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [TestMethod]
        public async Task Parse_TrailingBlankLines_And_NonUtf8Fallback_MatchUtf8()
        {
            string utf8File = Path.Combine(Path.GetTempPath(), $"grid_utf8_{Guid.NewGuid():N}.csv");
            string utf16File = Path.Combine(Path.GetTempPath(), $"grid_utf16_{Guid.NewGuid():N}.csv");
            try
            {
                var content = "# Header line\r\n-12.5,1.25e-3,100.0\r\n-0.005,invalid,42\r\n   \r\n\r\n";
                File.WriteAllText(utf8File, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.WriteAllText(utf16File, content, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

                using var pUtf8 = await GridCsvParser.CreateAsync(utf8File);
                using var pUtf16 = await GridCsvParser.CreateAsync(utf16File);

                foreach (var p in new[] { pUtf8, pUtf16 })
                {
                    p.XSize.Is(3);
                    p.YSize.Is(2);
                    p.Min.Is(-12.5);
                    p.Max.Is(100.0);
                    p.Data[0, 0].Is(-12.5);
                    p.Data[1, 0].Is(1.25e-3);
                    p.Data[2, 0].Is(100.0);
                    p.Data[0, 1].Is(-0.005);
                    Assert.IsTrue(double.IsNaN(p.Data[1, 1]));
                    p.Data[2, 1].Is(42.0);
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