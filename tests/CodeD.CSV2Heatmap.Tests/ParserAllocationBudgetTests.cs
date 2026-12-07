using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace CodeD.Tests
{
    /// <summary>
    /// The parsers are meant to allocate little beyond the Data[,] they return. That property has been
    /// lost silently before: 369ac34 had to restore the zero-allocation XyzCsvParser after an
    /// unoptimized version replaced it, and nothing failed in between. These budgets make such a
    /// regression a red test instead of a benchmark someone has to remember to run.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class ParserAllocationBudgetTests
    {
        private const int W = 300;
        private const int H = 300;

        private const long DataBytes = (long)W * H * sizeof(double);

        /// <summary>
        /// One re-rent of the pooled row-major buffer (ArrayPool may trim it between runs; the pool rounds
        /// 90,000 doubles up to 1 MiB) plus per-file bookkeeping: encoding probe, header, tasks.
        /// </summary>
        private const long Allowance = 1024 * 1024 + 256 * 1024;

        [TestMethod]
        public async Task GridCsvParser_AllocatesLittleBeyondData()
        {
            var path = WriteFile(GridCsv());
            try
            {
                long allocated = await MeasureSteadyStateAsync(async () =>
                {
                    using var p = await GridCsvParser.CreateAsync(path);
                    p.Data.GetLength(0).Is(W);
                });
                AssertWithinBudget(allocated, "GridCsvParser");
            }
            finally
            {
                File.Delete(path);
            }
        }

        [TestMethod]
        public async Task XyzCsvParser_AllocatesLittleBeyondData()
        {
            var path = WriteFile(XyzCsv());
            try
            {
                long allocated = await MeasureSteadyStateAsync(async () =>
                {
                    using var p = await XyzCsvParser.CreateAsync(path, zColNum: 3);
                    p.Data.GetLength(0).Is(W);
                });
                AssertWithinBudget(allocated, "XyzCsvParser");
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static void AssertWithinBudget(long allocated, string parser)
        {
            long budget = DataBytes + Allowance;
            Console.WriteLine($"{parser}: allocated {allocated:N0} B, budget {budget:N0} B");
            Assert.IsTrue(allocated <= budget,
                $"{parser} allocated {allocated:N0} B for a {W}x{H} file; budget is {budget:N0} B (Data[,] {DataBytes:N0} B + {Allowance:N0} B). " +
                "Rent scratch buffers from ArrayPool and parse UTF-8 spans directly instead of allocating strings per line/field.");
        }

        /// <summary>Runs once to warm JIT and ArrayPool, then reports the bytes allocated by the second run.</summary>
        private static async Task<long> MeasureSteadyStateAsync(Func<Task> parse)
        {
            await parse();
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await parse();
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }

        private static string GridCsv()
        {
            var sb = new StringBuilder();
            var rnd = new Random(1);
            for (int y = 0; y < H; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    if (x > 0) sb.Append(',');
                    sb.Append((rnd.NextDouble() * 1000).ToString("R", CultureInfo.InvariantCulture));
                }
                sb.Append('\n');
            }
            return sb.ToString();
        }

        private static string XyzCsv()
        {
            var sb = new StringBuilder("x,y,z\n");
            var rnd = new Random(2);
            for (int y = 0; y < H; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    sb.Append(x).Append(',').Append(y).Append(',')
                      .Append((rnd.NextDouble() * 1000).ToString("R", CultureInfo.InvariantCulture)).Append('\n');
                }
            }
            return sb.ToString();
        }

        private static string WriteFile(string content)
        {
            var path = Path.Combine(Path.GetTempPath(), $"alloc-budget-{Guid.NewGuid():N}.csv");
            File.WriteAllText(path, content);
            return path;
        }
    }
}
