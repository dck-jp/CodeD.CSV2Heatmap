using BenchmarkDotNet.Attributes;
using CodeD;
using System;
using System.IO;
using System.Threading.Tasks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 1, iterationCount: 5)]
public class XyzCsvParserBenchmarks
{
    private string sampleFilePath = default!;

    [GlobalSetup]
    public void Setup()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? found = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "samples", "xyz_sample_star.csv");
            if (File.Exists(candidate)) { found = candidate; break; }
            dir = dir.Parent;
        }
        sampleFilePath = found ?? throw new FileNotFoundException("Benchmark sample file not found: samples/xyz_sample_star.csv");
    }

    [Benchmark]
    public async Task Parse_XyzSampleStar()
    {
        using var p = await XyzCsvParser.CreateAsync(sampleFilePath, zColNum: 3).ConfigureAwait(false);
        GC.KeepAlive(p);
    }
}