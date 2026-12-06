namespace CodeD.CSV2Heatmap.Comparison;

/// <summary>
/// Shared synthetic grid. The Python script uses the same formula
/// (see matplotlib_bench.py) so both sides color a comparable image.
/// </summary>
internal static class GridData
{
    public static double[,] Create(int size)
    {
        var data = new double[size, size];
        Parallel.For(0, size, x =>
        {
            for (int y = 0; y < size; y++)
            {
                data[x, y] = Math.Sin(x * 0.01) * Math.Cos(y * 0.013) + 0.25 * Math.Sin((x + y) * 0.002);
            }
        });
        return data;
    }
}
