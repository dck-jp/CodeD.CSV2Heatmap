using System.Diagnostics;
using System.Globalization;
using System.Text;
using CodeD;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using SkiaSharp;

namespace CodeD.CSV2Heatmap.Demo.Pages;

public partial class Home : ComponentBase, IAsyncDisposable
{
    private const long MaxBytes = 128L * 1024 * 1024;
    private static readonly string LibraryVersionText =
        typeof(HeatmapRenderer).Assembly.GetName().Version?.ToString(3) ?? "1.2.0";

    [Inject] private HttpClient Http { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private IJSObjectReference? _js;
    private bool _disposed;
    private bool _busy;
    private bool _hasImage;
    private bool _autoScale = true;
    private bool _plane;
    private bool _pixelDirty;
    private int _generation;
    private int _width;
    private int _height;
    private int _zColumn = 3;
    private double _min;
    private double _max;
    private double _shownMin;
    private double _shownMax;
    private double _parsedMin;
    private double _parsedMax;
    private double _pixelSize = 1;
    private double _parseMs;
    private double _renderMs;
    private double _encodeMs;
    private string _format = "auto";
    private string _fileName = "";
    private string _header = "";
    private string _status = "";
    private string _error = "";
    private string _alt = "Heatmap";
    private string? _activeSample;
    private string? _imageUrl;
    private string? _legendUrl;
    private byte[]? _bytes;
    private byte[]? _png;
    private MapKind _kindUsed = MapKind.Grid;
    private HeatmapRenderer.ColorMode _color = HeatmapRenderer.ColorMode.Rainbow;
    private HeatmapRenderer.ConvertMode _convert = HeatmapRenderer.ConvertMode.None;
    private HeatmapRenderer? _map;

    private string _libraryVersion => LibraryVersionText;

    private string DetectionLabel
    {
        get
        {
            if (_bytes is null || _width == 0)
            {
                return "";
            }

            return _format == "auto"
                ? $"Auto · detected {KindName(_kindUsed)}"
                : $"Reading as {KindName(_kindUsed)}";
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            return;
        }

        var js = await JsAsync();
        await js.InvokeVoidAsync("watchDrop", "file-input");
    }

    private string DownloadName
    {
        get
        {
            var stem = Path.GetFileNameWithoutExtension(_fileName);
            if (string.IsNullOrWhiteSpace(stem))
            {
                stem = "heatmap";
            }

            return stem + "-heatmap.png";
        }
    }

    private async Task OnFileSelected(InputFileChangeEventArgs e)
    {
        var file = e.File;
        if (file.Size > MaxBytes)
        {
            _error = "That file is larger than 128 MB.";
            _status = "";
            return;
        }

        try
        {
            await using var stream = file.OpenReadStream(MaxBytes);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            _activeSample = null;
            _format = "auto";
            _autoScale = true;
            _plane = false;
            await LoadBytesAsync(file.Name, buffer.ToArray());
        }
        catch (Exception ex)
        {
            _error = Describe(ex);
            _status = "Could not read that file.";
        }
    }

    private async Task LoadSampleAsync(DemoSample sample)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _error = "";
        _status = "Loading " + sample.Title + "…";
        StateHasChanged();
        try
        {
            var bytes = await Http.GetByteArrayAsync(sample.Href);
            _activeSample = sample.Id;
            _format = sample.Kind == MapKind.Xyz ? "xyz" : "grid";
            _zColumn = sample.ZColumn;
            _color = sample.Color;
            _convert = sample.Convert;
            _autoScale = true;
            _plane = false;
            _busy = false;
            await LoadBytesAsync(sample.FileName, bytes);
        }
        catch (Exception ex)
        {
            _busy = false;
            _error = Describe(ex);
            _status = "Could not load that sample.";
            Refresh();
        }
    }

    private async Task LoadBytesAsync(string fileName, byte[] bytes)
    {
        _bytes = bytes;
        _fileName = fileName;
        await ParseAndRenderAsync(++_generation);
    }

    private async Task OnFormatChanged(ChangeEventArgs e)
    {
        _format = e.Value?.ToString() ?? "auto";
        await ReparseAsync();
    }

    private async Task OnZChanged(ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var z) && z is >= 1 and <= 256)
        {
            _zColumn = z;
            if (_kindUsed == MapKind.Xyz || _format == "xyz")
            {
                await ReparseAsync();
            }
        }
    }

    private async Task OnColorChanged(ChangeEventArgs e)
    {
        if (Enum.TryParse(e.Value?.ToString(), out HeatmapRenderer.ColorMode mode))
        {
            _color = mode;
            await RenderAsync();
        }
    }

    private async Task OnConvertChanged(ChangeEventArgs e)
    {
        if (Enum.TryParse(e.Value?.ToString(), out HeatmapRenderer.ConvertMode mode))
        {
            _convert = mode;
            await RenderAsync();
        }
    }

    private async Task OnAutoChanged(ChangeEventArgs e)
    {
        _autoScale = e.Value is bool value && value;
        if (_autoScale)
        {
            _min = _parsedMin;
            _max = _parsedMax;
        }

        await RenderAsync();
    }

    private async Task OnMinChanged(ChangeEventArgs e)
    {
        if (!TryParseUserNumber(e.Value, out var value))
        {
            return;
        }

        _min = value;
        _autoScale = false;
        await RenderAsync();
    }

    private async Task OnMaxChanged(ChangeEventArgs e)
    {
        if (!TryParseUserNumber(e.Value, out var value))
        {
            return;
        }

        _max = value;
        _autoScale = false;
        await RenderAsync();
    }

    private async Task OnPlaneChanged(ChangeEventArgs e)
    {
        _plane = e.Value is bool value && value;
        if (_pixelDirty)
        {
            await ReparseAsync();
        }
        else
        {
            await RenderAsync();
        }
    }

    private async Task OnPixelChanged(ChangeEventArgs e)
    {
        if (!TryParseUserNumber(e.Value, out var value))
        {
            return;
        }

        _pixelSize = value;
        _pixelDirty = true;
        if (_plane)
        {
            await ReparseAsync();
        }
    }

    private async Task ReparseAsync()
    {
        if (_bytes is null || _busy)
        {
            return;
        }

        await ParseAndRenderAsync(++_generation);
    }

    private async Task RenderAsync()
    {
        if (_map is null || _busy)
        {
            return;
        }

        var generation = _generation;
        _busy = true;
        _error = "";
        Refresh();
        try
        {
            await RenderCoreAsync(generation);
        }
        catch (Exception ex)
        {
            if (generation == _generation)
            {
                _error = Describe(ex);
            }
        }
        finally
        {
            if (generation == _generation)
            {
                _busy = false;
                Refresh();
            }
        }
    }

    private async Task ParseAndRenderAsync(int generation)
    {
        if (_bytes is null)
        {
            return;
        }

        _busy = true;
        _error = "";
        _status = "Reading " + _fileName + "…";
        Refresh();

        HeatmapRenderer? created = null;
        try
        {
            var kind = ResolveKind(_bytes, _fileName);
            var path = WriteTemp(_bytes);
            var sw = Stopwatch.StartNew();
            double min;
            double max;
            string header;
            try
            {
                if (kind == MapKind.Xyz)
                {
                    var parser = await XyzCsvParser.CreateAsync(path, _zColumn);
                    using (parser)
                    {
                        if (generation != _generation)
                        {
                            return;
                        }

                        var data = parser.Data;
                        if (data is null || parser.XSize == 0 || parser.YSize == 0)
                        {
                            throw new InvalidOperationException(
                                "No regular XYZ grid was found. Column 3 is the first Z value. Scattered points are not interpolated.");
                        }

                        created = new HeatmapRenderer(data, _pixelSize, parser.Header ?? "");
                        min = parser.Min;
                        max = parser.Max;
                        header = parser.Header ?? "";
                    }
                }
                else
                {
                    created = await HeatmapRenderer.CreateAsync(path, _pixelSize);
                    if (generation != _generation)
                    {
                        created.Dispose();
                        created = null;
                        return;
                    }

                    if (created.XSize == 0 || created.YSize == 0)
                    {
                        throw new InvalidOperationException(
                            "No numeric grid was found. Lines before the first numeric row are kept as a header.");
                    }

                    min = created.Min;
                    max = created.Max;
                    header = created.Header ?? "";
                }
            }
            finally
            {
                TryDelete(path);
            }

            sw.Stop();
            if (!IsFiniteRange(min, max) && created is not null)
            {
                (min, max) = Scan(created);
            }

            _parseMs = sw.Elapsed.TotalMilliseconds;
            _pixelDirty = false;
            ReplaceMap(created);
            created = null;
            _width = _map!.XSize;
            _height = _map.YSize;
            _header = OneLine(header);
            _kindUsed = kind;
            _parsedMin = min;
            _parsedMax = max;
            if (_autoScale)
            {
                _min = min;
                _max = max;
            }

            await RenderCoreAsync(generation);
            if (generation != _generation)
            {
                return;
            }

            var cells = (long)_width * _height;
            _status = cells >= 2_000_000
                ? "Large grid. This page runs on one core, so give it a moment."
                : "Rendered from " + _fileName + ".";
        }
        catch (Exception ex)
        {
            created?.Dispose();
            if (generation != _generation)
            {
                return;
            }

            ClearFigure();
            _error = Describe(ex);
            _status = "Could not read that file.";
        }
        finally
        {
            if (generation == _generation)
            {
                _busy = false;
                Refresh();
            }
        }
    }

    private async Task RenderCoreAsync(int generation)
    {
        if (_map is null || generation != _generation)
        {
            return;
        }

        if (!_autoScale && _min > _max)
        {
            throw new InvalidOperationException("Minimum is above maximum.");
        }

        HeatmapRenderer? corrected = null;
        try
        {
            var source = _map;
            if (_plane)
            {
                corrected = _map.GetPlaneCorrection();
                source = corrected;
            }

            double? minArg = null;
            double? maxArg = null;
            if (!_autoScale)
            {
                minArg = _min;
                maxArg = _max;
            }

            var sw = Stopwatch.StartNew();
            using var bitmap = source.ToBitmap(minArg, maxArg, _color, _convert);
            sw.Stop();
            if (generation != _generation)
            {
                return;
            }

            _renderMs = sw.Elapsed.TotalMilliseconds;

            var encode = Stopwatch.StartNew();
            var png = EncodePng(bitmap);
            encode.Stop();
            _encodeMs = encode.Elapsed.TotalMilliseconds;

            (double shownMin, double shownMax) = _plane
                ? Scan(source)
                : _autoScale ? (_parsedMin, _parsedMax) : (_min, _max);
            _shownMin = shownMin;
            _shownMax = shownMax;
            _alt = $"Heatmap of {_fileName}, {_width} by {_height}";
            _hasImage = true;

            await ReplaceUrl(png, legend: false);
            if (IsFiniteRange(shownMin, shownMax) && shownMax > shownMin)
            {
                var legend = BuildLegend(shownMin, shownMax);
                await ReplaceUrl(legend, legend: true);
            }
            else if (_legendUrl is not null && _js is not null)
            {
                await _js.InvokeVoidAsync("revokeObjectUrl", _legendUrl);
                _legendUrl = null;
            }
        }
        finally
        {
            corrected?.Dispose();
        }
    }

    private byte[] BuildLegend(double min, double max)
    {
        int width = Math.Max(256, Math.Min(_width, 512));
        var ramp = new double[width, 1];
        double span = max - min;
        bool logScale = _convert != HeatmapRenderer.ConvertMode.None;
        for (int x = 0; x < width; x++)
        {
            double t = x / (double)(width - 1);
            ramp[x, 0] = logScale && span > 1.0
                ? min + Math.Pow(span, t)
                : min + span * t;
        }

        using var renderer = new HeatmapRenderer(ramp, pixelSize: 1);
        using SKBitmap bitmap = renderer.ToBitmap(min, max, _color, _convert);
        return EncodePng(bitmap);
    }

    private async Task DownloadAsync()
    {
        if (_png is null)
        {
            return;
        }

        var js = await JsAsync();
        await js.InvokeVoidAsync("downloadPng", DownloadName, _png);
    }

    private async Task ReplaceUrl(byte[] png, bool legend)
    {
        var js = await JsAsync();
        var url = await js.InvokeAsync<string>("createObjectUrl", png);
        if (legend)
        {
            if (_legendUrl is not null)
            {
                await js.InvokeVoidAsync("revokeObjectUrl", _legendUrl);
            }

            _legendUrl = url;
        }
        else
        {
            if (_imageUrl is not null)
            {
                await js.InvokeVoidAsync("revokeObjectUrl", _imageUrl);
            }

            _imageUrl = url;
            _png = png;
        }
    }

    private async Task<IJSObjectReference> JsAsync()
    {
        _js ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/demo.js");
        return _js;
    }

    private void ReplaceMap(HeatmapRenderer? next)
    {
        _map?.Dispose();
        _map = next;
    }

    private void ClearFigure()
    {
        _hasImage = false;
        _png = null;
        _width = 0;
        _height = 0;
        _ = RevokeUrlsAsync();
    }

    private async Task RevokeUrlsAsync()
    {
        if (_js is null)
        {
            _imageUrl = null;
            _legendUrl = null;
            return;
        }

        if (_imageUrl is not null)
        {
            await _js.InvokeVoidAsync("revokeObjectUrl", _imageUrl);
            _imageUrl = null;
        }

        if (_legendUrl is not null)
        {
            await _js.InvokeVoidAsync("revokeObjectUrl", _legendUrl);
            _legendUrl = null;
        }
    }

    private MapKind ResolveKind(byte[] bytes, string fileName)
    {
        if (_format == "grid")
        {
            return MapKind.Grid;
        }

        if (_format == "xyz")
        {
            return MapKind.Xyz;
        }

        return DetectKind(bytes, fileName);
    }

    private static MapKind DetectKind(byte[] bytes, string fileName)
    {
        if (fileName.Contains("xyz", StringComparison.OrdinalIgnoreCase))
        {
            return MapKind.Xyz;
        }

        int count = Math.Min(bytes.Length, 16384);
        int start = 0;
        if (count >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            start = 3;
        }

        var text = Encoding.UTF8.GetString(bytes, start, count - start);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim('\r', ' ', '\t');
            if (line.Length == 0)
            {
                continue;
            }

            if (LooksNumeric(line))
            {
                break;
            }

            if (HeaderLooksLikeXyz(line))
            {
                return MapKind.Xyz;
            }
        }

        return MapKind.Grid;
    }

    private static bool HeaderLooksLikeXyz(string line)
    {
        var tokens = line.Split(new[] { ',', '\t', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
        bool x = false;
        bool y = false;
        foreach (var token in tokens)
        {
            var name = token.Trim().Trim('"');
            if (IsAxisName(name, 'x'))
            {
                x = true;
            }

            if (IsAxisName(name, 'y'))
            {
                y = true;
            }
        }

        return x && y;
    }

    private static bool IsAxisName(string name, char axis)
    {
        if (name.Length == 0 || char.ToLowerInvariant(name[0]) != axis)
        {
            return false;
        }

        if (name.Length == 1)
        {
            return true;
        }

        char second = name[1];
        return second is '_' or '(' or '[' or '-' or ' ';
    }

    private static bool LooksNumeric(string line)
    {
        foreach (var ch in line)
        {
            if (char.IsLetter(ch) && ch is not ('e' or 'E'))
            {
                return false;
            }
        }

        return line.Any(char.IsDigit);
    }

    private static string WriteTemp(byte[] bytes)
    {
        const string dir = "/csv2heatmap";
        Directory.CreateDirectory(dir);
        var path = dir + "/input.csv";
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    private static (double Min, double Max) Scan(HeatmapRenderer map)
    {
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        int width = map.XSize;
        int height = map.YSize;
        if (width == 0 || height == 0)
        {
            return (double.NaN, double.NaN);
        }

        var data = map.Data;
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++)
            {
                double value = data[x, y];
                if (double.IsNaN(value))
                {
                    continue;
                }

                if (value < min)
                {
                    min = value;
                }

                if (value > max)
                {
                    max = value;
                }
            }
        }

        if (double.IsPositiveInfinity(min))
        {
            return (double.NaN, double.NaN);
        }

        return (min, max);
    }

    private static byte[] EncodePng(SKBitmap bitmap)
    {
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static bool IsFiniteRange(double min, double max) =>
        !double.IsNaN(min) && !double.IsNaN(max) && !double.IsInfinity(min) && !double.IsInfinity(max);

    private static bool TryParseUserNumber(object? value, out double parsed)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed);
    }

    private static string FormatNumber(double value)
    {
        if (!IsFiniteRange(value, value))
        {
            return "—";
        }

        return value.ToString("G6", CultureInfo.InvariantCulture);
    }

    private static string FormatMs(double ms)
    {
        if (ms < 10)
        {
            return ms.ToString("0.0", CultureInfo.InvariantCulture);
        }

        return ms.ToString("0", CultureInfo.InvariantCulture);
    }

    private static string OneLine(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return "";
        }

        var line = header.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (line.Contains("  ", StringComparison.Ordinal))
        {
            line = line.Replace("  ", " ", StringComparison.Ordinal);
        }

        return line.Length <= 180 ? line : line[..180] + "…";
    }

    private static string KindName(MapKind kind) => kind == MapKind.Xyz ? "XYZ" : "grid";

    private static string Describe(Exception ex)
    {
        if (ex.Message.Contains("Set pixel size", StringComparison.Ordinal))
        {
            return "Plane correction needs a non-zero pixel size.";
        }

        if (ex is ApplicationException && ex.Message.StartsWith("Cannot create Bitmap", StringComparison.Ordinal))
        {
            return "The library could not build a bitmap from this grid.";
        }

        return ex.Message;
    }

    private string ChipClass(DemoSample sample) => sample.Id == _activeSample ? "chip on" : "chip";

    private void Refresh()
    {
        if (!_disposed)
        {
            StateHasChanged();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _generation++;
        _map?.Dispose();
        _map = null;
        if (_js is null)
        {
            return;
        }

        try
        {
            await RevokeUrlsAsync();
            await _js.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
        }
    }
}
