using Microsoft.VisualStudio.TestTools.UnitTesting;
using CodeD;
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace CodeD.Tests
{
    [TestClass]
    public class GridCsvParserTests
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

        [TestMethod]
        public async Task CreateRawDataTest1()
        {
            var filePath = TestHelpers.GetTestFilePath("grid_test1.csv");
            using var p = await GridCsvParser.CreateAsync(filePath);
            p.XSize.Is(3);
            p.YSize.Is(1);
            Assert.AreEqual(string.Empty, p.Header);
            p.Data[0, 0].Is(0.1);
            p.Data[1, 0].Is(0.1);
            p.Data[2, 0].Is(0.1);
        }

        [TestMethod]
        public async Task CreateRawDataTest2()
        {
            var filePath = TestHelpers.GetTestFilePath("grid_test2.csv");
            using var p = await GridCsvParser.CreateAsync(filePath);
            p.XSize.Is(3);
            p.YSize.Is(2);
            Assert.AreEqual(string.Empty, p.Header);
            p.Data[0, 0].Is(0.1);
            p.Data[1, 0].Is(0.1);
            p.Data[2, 0].Is(0.1);
            p.Data[0, 1].Is(0.2);
            p.Data[1, 1].Is(0.2);
            p.Data[2, 1].Is(0.2);
        }

        [TestMethod]
        public async Task GetSplitCharTest1()
        {
            // カンマ・タブ・空白のいずれでも同じ格子が読めることを公開 API で検証する。
            string[] contents =
            {
                "# mycol1,mycol2,mycol3\r\n1,2,3\r\n4,5,6\r\n",
                "# mycol1\tmycol2\tmycol3\r\n1\t2\t3\r\n4\t5\t6\r\n",
                "# mycol1 mycol2 mycol3\r\n1 2 3\r\n4 5 6\r\n",
            };
            foreach (var content in contents)
            {
                string tempFile = Path.Combine(Path.GetTempPath(), $"grid_test_{Guid.NewGuid():N}.csv");
                try
                {
                    File.WriteAllText(tempFile, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    using var p = await GridCsvParser.CreateAsync(tempFile);
                    p.XSize.Is(3);
                    p.YSize.Is(2);
                    Assert.IsTrue(p.Header.Contains("mycol1"));
                    p.Data[0, 0].Is(1.0);
                    p.Data[1, 0].Is(2.0);
                    p.Data[2, 0].Is(3.0);
                    p.Data[0, 1].Is(4.0);
                    p.Data[1, 1].Is(5.0);
                    p.Data[2, 1].Is(6.0);
                    p.Min.Is(1.0);
                    p.Max.Is(6.0);
                }
                finally
                {
                    if (File.Exists(tempFile)) File.Delete(tempFile);
                }
            }
        }

        [TestMethod]
        public async Task GetSplitCharTest2()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"grid_test_{Guid.NewGuid():N}.csv");
            try
            {
                // ヘッダ行は本体に混ざらず、Header に入り、Data の先頭は数値本体の 1 行目になる。
                var content = "# mycol1,mycol2,mycol3\r\n10,20,30\r\n40,50,60\r\n";
                File.WriteAllText(tempFile, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                using var p = await GridCsvParser.CreateAsync(tempFile);
                p.XSize.Is(3);
                p.YSize.Is(2);
                Assert.IsTrue(p.Header.Contains("mycol1"));
                Assert.IsTrue(p.Header.Contains("mycol3"));
                p.Data[0, 0].Is(10.0);
                p.Data[1, 0].Is(20.0);
                p.Data[2, 0].Is(30.0);
                p.Data[0, 1].Is(40.0);
                p.Data[1, 1].Is(50.0);
                p.Data[2, 1].Is(60.0);
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [TestMethod]
        public async Task GridSampleStarParsingTest()
        {
            var filePath = TestHelpers.GetSampleFilePath("grid_sample_star.csv");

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
            var filePath = TestHelpers.GetSampleFilePath("grid_sample_star.csv");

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
        public async Task CreateAsync_InvalidFilePath_ThrowsBeforeFileAccess()
        {
#pragma warning disable IDISP005 // 例外検証用のラムダが返すタスクは生成されても破棄対象ではないため抑止する
            await Assert.ThrowsExceptionAsync<ArgumentNullException>(() => GridCsvParser.CreateAsync(null));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => GridCsvParser.CreateAsync(string.Empty));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => GridCsvParser.CreateAsync("   "));
#pragma warning restore IDISP005
        }

        [TestMethod]
        public async Task CreateAsync_TrailingBlankLines_AreIgnored()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"grid_test_{Guid.NewGuid():N}.csv");
            try
            {
                var content = "# header\r\n1,2,3\r\n4,5,6\r\n\r\n   \r\n\t\r\n";
                File.WriteAllText(tempFile, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                using var p = await GridCsvParser.CreateAsync(tempFile);
                p.XSize.Is(3);
                p.YSize.Is(2);
                Assert.IsTrue(p.Header.Contains("header"));
                p.Data[0, 0].Is(1.0);
                p.Data[1, 0].Is(2.0);
                p.Data[2, 0].Is(3.0);
                p.Data[0, 1].Is(4.0);
                p.Data[1, 1].Is(5.0);
                p.Data[2, 1].Is(6.0);
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [TestMethod]
        public async Task CreateAsync_Utf16_TrailingBlankLines_AreIgnored()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"grid_test_{Guid.NewGuid():N}.csv");
            try
            {
                var content = "# header\r\n1,2,3\r\n4,5,6\r\n\r\n   \r\n";
                File.WriteAllBytes(tempFile, Encoding.Unicode.GetBytes(content));

                using var p = await GridCsvParser.CreateAsync(tempFile);
                p.XSize.Is(3);
                p.YSize.Is(2);
                Assert.IsTrue(p.Header.Contains("header"));
                p.Data[0, 0].Is(1.0);
                p.Data[1, 0].Is(2.0);
                p.Data[2, 0].Is(3.0);
                p.Data[0, 1].Is(4.0);
                p.Data[1, 1].Is(5.0);
                p.Data[2, 1].Is(6.0);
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
            var filePath = TestHelpers.GetTestFilePath("grid_test1.csv");
            var p = await GridCsvParser.CreateAsync(filePath);
            p.XSize.Is(3);
            p.Dispose();

            Assert.ThrowsException<ObjectDisposedException>(() => { var _ = p.Data; });
            Assert.ThrowsException<ObjectDisposedException>(() => p.GetRowMajorBuffer());
            Assert.ThrowsException<ObjectDisposedException>(() => p.ExtractRowMajorBuffer());
#pragma warning restore IDISP005, IDISP016, IDISP017
        }
    }
}
