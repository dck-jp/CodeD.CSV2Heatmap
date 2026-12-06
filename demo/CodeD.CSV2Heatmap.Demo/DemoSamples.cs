namespace CodeD.CSV2Heatmap.Demo;

internal enum MapKind
{
    Grid,
    Xyz
}

internal sealed record DemoSample(
    string Id,
    string Group,
    string Title,
    string Note,
    string Href,
    string FileName,
    MapKind Kind,
    int ZColumn,
    HeatmapRenderer.ColorMode Color,
    HeatmapRenderer.ConvertMode Convert);

internal static class DemoSamples
{
    public static readonly IReadOnlyList<DemoSample> All =
    [
        new(
            "afm",
            "Gallery",
            "AFM surface",
            "Terraces, island, pit",
            "samples/afm-surface.csv",
            "afm-surface.csv",
            MapKind.Grid,
            3,
            HeatmapRenderer.ColorMode.Rainbow,
            HeatmapRenderer.ConvertMode.None),
        new(
            "profilometer",
            "Gallery",
            "Profilometer",
            "Lay and a wear groove",
            "samples/profilometer-height.csv",
            "profilometer-height.csv",
            MapKind.Grid,
            3,
            HeatmapRenderer.ColorMode.BlackPurpleWhite,
            HeatmapRenderer.ConvertMode.None),
        new(
            "xyz",
            "Gallery",
            "XYZ point cloud",
            "Regular X, Y, Z",
            "samples/xyz-point-cloud.csv",
            "xyz-point-cloud.csv",
            MapKind.Xyz,
            3,
            HeatmapRenderer.ColorMode.Rainbow,
            HeatmapRenderer.ConvertMode.None),
        new(
            "intensity",
            "Gallery",
            "Intensity",
            "Log10 focused spot",
            "samples/intensity-map.csv",
            "intensity-map.csv",
            MapKind.Grid,
            3,
            HeatmapRenderer.ColorMode.Rainbow,
            HeatmapRenderer.ConvertMode.log),
        new(
            "temperature",
            "Repository",
            "Temperature",
            "8×6 sensor grid",
            "samples/grid-temperature.csv",
            "grid-temperature.csv",
            MapKind.Grid,
            3,
            HeatmapRenderer.ColorMode.Rainbow,
            HeatmapRenderer.ConvertMode.None),
        new(
            "simple",
            "Repository",
            "Tiny grid",
            "5×5, tab-separated",
            "samples/grid-simple.txt",
            "grid-simple.txt",
            MapKind.Grid,
            3,
            HeatmapRenderer.ColorMode.Rainbow,
            HeatmapRenderer.ConvertMode.None),
        new(
            "xyz-small",
            "Repository",
            "Small XYZ",
            "Columns x, y, z1, z2",
            "samples/xyz-small.txt",
            "xyz-small.txt",
            MapKind.Xyz,
            3,
            HeatmapRenderer.ColorMode.Rainbow,
            HeatmapRenderer.ConvertMode.None)
    ];
}
