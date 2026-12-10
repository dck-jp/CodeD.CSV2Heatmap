using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace CodeD
{
    /// <summary>
    /// (Two-dimensional array data visualization and simple image processing class)
    /// </summary>
    public class HeatmapRenderer : IDisposable
    {
        // Thread-safe lazy color map caches
        private static uint[] _rainbowPackedCache;
        private static uint[] _monochromePackedCache;
        private static uint[] _blackPurpleWhitePackedCache;

        private static readonly int VectorSize = Vector<double>.Count;
        private const int ParallelPixelThreshold = 32768; // 181x181+ (avoids ThreadPool overhead on Medium 64x64)

        public enum ColorMode { Monochorome, Rainbow, BlackPurpleWhite };

        public enum ConvertMode { None, ln, log };

        public SKColor OutOfRangeColor { get; set; }
        public bool EnablesOutOfRangeColor { get; set; }

        public int XSize { get; private set; }
        public int YSize { get; private set; }

        public double PixelSize { get; private set; }

        private double[,] _data;
        private readonly object _dataLock = new object();
        private double[] _rowMajorBuffer;
        private bool _rowMajorBufferFromPool;
        private bool _hasCachedRange;
        private bool _disposed;
        private int _activeUsers;

        public double[,] Data
        {
            get
            {
                EnterOperation();
                try
                {
                    if (_data == null && _rowMajorBuffer != null)
                    {
                        lock (_dataLock)
                        {
                            if (_data == null && _rowMajorBuffer != null)
                            {
                                var d = new double[XSize, YSize];
                                int w = XSize;
                                int h = YSize;
                                var src = _rowMajorBuffer;
                                for (int col = 0; col < w; col++)
                                {
                                    for (int row = 0; row < h; row++)
                                    {
                                        d[col, row] = src[row * w + col];
                                    }
                                }
                                _data = d;
                            }
                        }
                    }
                    return _data;
                }
                finally
                {
                    ExitOperation();
                }
            }
        }

        public string Header { get; private set; }
        public double Max { get; private set; }
        public double Min { get; private set; }

        public HeatmapRenderer(double[,] data, double pixelSize = 0, string header = "")
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (pixelSize < 0 || double.IsNaN(pixelSize) || double.IsInfinity(pixelSize))
                throw new ArgumentOutOfRangeException(nameof(pixelSize));
            if ((long)data.GetLength(0) * data.GetLength(1) > int.MaxValue)
                throw new ArgumentException("Data size exceeds the maximum supported number of elements.", nameof(data));
            _data = data;
            XSize = data.GetLength(0);
            YSize = data.GetLength(1);
            PixelSize = pixelSize;
            Header = header ?? string.Empty;
            EnablesOutOfRangeColor = false;
            _hasCachedRange = false;
        }

        private HeatmapRenderer()
        {
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void EnterOperation()
        {
            lock (_dataLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(HeatmapRenderer));
                _activeUsers++;
            }
        }

        private void ExitOperation()
        {
            lock (_dataLock)
            {
                _activeUsers--;
                if (_disposed && _activeUsers == 0)
                {
                    var buf = _rowMajorBuffer;
                    if (buf != null && _rowMajorBufferFromPool)
                    {
                        _rowMajorBuffer = null;
                        _rowMajorBufferFromPool = false;
                        ArrayPool<double>.Shared.Return(buf, clearArray: false);
                    }
                }
            }
        }

#pragma warning disable IDISP023 // _disposed must be marked atomically under lock even when disposing is false.
        protected virtual void Dispose(bool disposing)
        {
            lock (_dataLock)
            {
                if (_disposed) return;
                _disposed = true;
                if (disposing && _activeUsers == 0)
                {
                    var buf = _rowMajorBuffer;
                    if (buf != null && _rowMajorBufferFromPool)
                    {
                        _rowMajorBuffer = null;
                        _rowMajorBufferFromPool = false;
                        ArrayPool<double>.Shared.Return(buf, clearArray: false);
                    }
                }
            }
        }
#pragma warning restore IDISP023

        public static async Task<HeatmapRenderer> CreateAsync(string filename, double pixelSize = 0)
        {
            if (filename == null) throw new ArgumentNullException(nameof(filename));
            if (string.IsNullOrWhiteSpace(filename))
                throw new ArgumentException("Filename must not be empty or whitespace.", nameof(filename));
            if (pixelSize < 0 || double.IsNaN(pixelSize) || double.IsInfinity(pixelSize))
                throw new ArgumentOutOfRangeException(nameof(pixelSize));
            var renderer = new HeatmapRenderer();
            await renderer.InitializeAsync(filename, pixelSize).ConfigureAwait(false);
            return renderer;
        }

        private async Task InitializeAsync(string filename, double pixelSize)
        {
            using (var parser = await GridCsvParser.CreateAsync(filename).ConfigureAwait(false))
            {
                Header = parser.Header;
                XSize = parser.XSize;
                YSize = parser.YSize;
                Max = parser.Max;
                Min = parser.Min;
                _hasCachedRange = XSize > 0 && YSize > 0;
                PixelSize = pixelSize;
                EnablesOutOfRangeColor = false;

                if (XSize > 0 && YSize > 0)
                {
                    _rowMajorBuffer = parser.ExtractRowMajorBuffer(createIfMissing: true);
                    _rowMajorBufferFromPool = true;
                }
                else
                {
                    _data = new double[0, 0];
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe void GetDataRange(out double minValue, out double maxValue)
        {
            if (Volatile.Read(ref _hasCachedRange))
            {
                minValue = Min;
                maxValue = Max;
                return;
            }

            int total = XSize * YSize;
            double computedMin;
            double computedMax;
            if (total == 0)
            {
                computedMin = double.NaN;
                computedMax = double.NaN;
            }
            else if (_rowMajorBuffer != null)
            {
                fixed (double* ptr = _rowMajorBuffer)
                {
                    ComputeRangePtr(ptr, total, out computedMin, out computedMax);
                }
            }
            else
            {
                fixed (double* ptr = &_data[0, 0])
                {
                    ComputeRangePtr(ptr, total, out computedMin, out computedMax);
                }
            }

            lock (_dataLock)
            {
                if (!Volatile.Read(ref _hasCachedRange))
                {
                    Min = computedMin;
                    Max = computedMax;
                    Volatile.Write(ref _hasCachedRange, true);
                    minValue = computedMin;
                    maxValue = computedMax;
                }
                else
                {
                    minValue = Min;
                    maxValue = Max;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void ComputeRangePtr(double* ptr, int length, out double minValue, out double maxValue)
        {
            int i = 0;
            double minScalar = double.PositiveInfinity;
            double maxScalar = double.NegativeInfinity;

#if NET8_0_OR_GREATER
            if (Avx.IsSupported && length >= 8)
            {
                Vector256<double> vMin = Vector256.Create(double.PositiveInfinity);
                Vector256<double> vMax = Vector256.Create(double.NegativeInfinity);
                for (; i <= length - 4; i += 4)
                {
                    Vector256<double> v = Avx.LoadVector256(ptr + i);
                    // Ignore NaN lanes by putting vMin/vMax as second operand in Avx.Min/Max
                    vMin = Avx.Min(v, vMin);
                    vMax = Avx.Max(v, vMax);
                }
                for (int k = 0; k < 4; k++)
                {
                    double a = vMin.GetElement(k);
                    double b = vMax.GetElement(k);
                    if (a < minScalar) minScalar = a;
                    if (b > maxScalar) maxScalar = b;
                }
            }
#endif
            for (; i < length; i++)
            {
                double v = ptr[i];
                if (v < minScalar) minScalar = v;
                if (v > maxScalar) maxScalar = v;
            }
            if (minScalar > maxScalar)
            {
                minValue = double.NaN;
                maxValue = double.NaN;
            }
            else
            {
                minValue = minScalar;
                maxValue = maxScalar;
            }
        }

        public SKBitmap ToBitmap(double? min = null, double? max = null, ColorMode colorMode = ColorMode.Rainbow, ConvertMode convertMode = ConvertMode.None)
        {
            EnterOperation();
            try
            {
                uint[] packed = GetPackedColorMap(colorMode);

                double minVal;
                double maxVal;
                if (min.HasValue && max.HasValue)
                {
                    minVal = min.Value;
                    maxVal = max.Value;
                }
                else
                {
                    GetDataRange(out minVal, out maxVal);
                    if (min.HasValue) minVal = min.Value;
                    if (max.HasValue) maxVal = max.Value;
                }

                try
                {
                    if (EnablesOutOfRangeColor)
                    {
                        return CreateBitmapWithOutOfRangeColor(minVal, maxVal, convertMode, packed);
                    }

                    var bitmap = new SKBitmap(XSize, YSize, SKColorType.Rgba8888, SKAlphaType.Opaque);
                    try
                    {
                        if (XSize == 0 || YSize == 0) return bitmap;

                        if (XSize > 0 && YSize > 0 && bitmap.GetPixels() == IntPtr.Zero)
                            throw new InvalidOperationException("SKBitmap pixel buffer is unavailable.");

                        if (_rowMajorBuffer != null)
                        {
                            ProcessBitmapRowMajor(bitmap, _rowMajorBuffer, minVal, maxVal, convertMode, packed);
                        }
                        else if (Vector.IsHardwareAccelerated && (XSize * YSize) >= 16)
                        {
                            ProcessBitmapColMajorOptimized(bitmap, minVal, maxVal, convertMode, packed);
                        }
                        else
                        {
                            ProcessBitmapScalar(bitmap, minVal, maxVal, convertMode, packed);
                        }

                        return bitmap;
                    }
                    catch
                    {
                        bitmap.Dispose();
                        throw;
                    }
                }
                catch (Exception e)
                {
                    throw new ApplicationException($"Cannot create Bitmap: {e.Message}", e);
                }
            }
            finally
            {
                ExitOperation();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint[] GetPackedColorMap(ColorMode colorMode)
        {
            switch (colorMode)
            {
                case ColorMode.Rainbow:
                {
                    var cached = Volatile.Read(ref _rainbowPackedCache);
                    if (cached != null) return cached;
                    var built = BuildRainbowPacked();
                    var winner = Interlocked.CompareExchange(ref _rainbowPackedCache, built, null);
                    return winner ?? built;
                }
                case ColorMode.Monochorome:
                {
                    var cached = Volatile.Read(ref _monochromePackedCache);
                    if (cached != null) return cached;
                    var built = BuildMonochromePacked();
                    var winner = Interlocked.CompareExchange(ref _monochromePackedCache, built, null);
                    return winner ?? built;
                }
                case ColorMode.BlackPurpleWhite:
                {
                    var cached = Volatile.Read(ref _blackPurpleWhitePackedCache);
                    if (cached != null) return cached;
                    var built = BuildBlackPurpleWhitePacked();
                    var winner = Interlocked.CompareExchange(ref _blackPurpleWhitePackedCache, built, null);
                    return winner ?? built;
                }
                default:
                    throw new ApplicationException("Illegal ColorMode");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint PackRgba(byte r, byte g, byte b, byte a = 255)
        {
            return (uint)((a << 24) | (b << 16) | (g << 8) | r);
        }

        private static uint[] BuildRainbowPacked()
        {
            var packed = new uint[765];
            for (int i = 0; i < 255; i++)
            {
                packed[i] = PackRgba(0, (byte)i, 255);
            }
            for (int i = 255; i < 510; i++)
            {
                packed[i] = PackRgba((byte)(i - 255), 255, (byte)(510 - i));
            }
            for (int i = 510; i < 765; i++)
            {
                packed[i] = PackRgba(255, (byte)(765 - i), 0);
            }
            return packed;
        }

        private static uint[] BuildMonochromePacked()
        {
            var packed = new uint[765];
            for (int i = 0; i < 765; i++)
            {
                int visibility = (i + 1) / 3;
                packed[i] = PackRgba((byte)visibility, (byte)visibility, (byte)visibility);
            }
            return packed;
        }

        private static uint[] BuildBlackPurpleWhitePacked()
        {
            var packed = new uint[765];
            for (int i = 0; i < 510; i++)
            {
                int visibility = (i + 1) / 2;
                packed[i] = PackRgba((byte)(visibility / 2), 0, (byte)visibility);
            }
            for (int i = 510; i < 765; i++)
            {
                int visibility = i - 510;
                packed[i] = PackRgba(255, (byte)visibility, 255);
            }
            return packed;
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector128<uint> Lookup4Colors(uint* packedPtr, Vector128<int> idx4)
        {
            uint c0 = packedPtr[(uint)idx4.GetElement(0)];
            uint c1 = packedPtr[(uint)idx4.GetElement(1)];
            uint c2 = packedPtr[(uint)idx4.GetElement(2)];
            uint c3 = packedPtr[(uint)idx4.GetElement(3)];
            return Vector128.Create(c0, c1, c2, c3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Transpose4x4(
            Vector128<uint> r0, Vector128<uint> r1, Vector128<uint> r2, Vector128<uint> r3,
            out Vector128<uint> c0, out Vector128<uint> c1, out Vector128<uint> c2, out Vector128<uint> c3)
        {
            Vector128<uint> t0 = Sse2.UnpackLow(r0, r1);
            Vector128<uint> t1 = Sse2.UnpackLow(r2, r3);
            Vector128<uint> t2 = Sse2.UnpackHigh(r0, r1);
            Vector128<uint> t3 = Sse2.UnpackHigh(r2, r3);

            c0 = Sse2.UnpackLow(t0.AsUInt64(), t1.AsUInt64()).AsUInt32();
            c1 = Sse2.UnpackHigh(t0.AsUInt64(), t1.AsUInt64()).AsUInt32();
            c2 = Sse2.UnpackLow(t2.AsUInt64(), t3.AsUInt64()).AsUInt32();
            c3 = Sse2.UnpackHigh(t2.AsUInt64(), t3.AsUInt64()).AsUInt32();
        }

        /// <summary>
        /// High-precision AVX2 natural logarithm on 4 doubles simultaneously.
        /// Exact across [0..764] color index quantization.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<double> FastLogAvx2(Vector256<double> x)
        {
            Vector256<ulong> expMask = Vector256.Create(0x7FF0000000000000UL);
            Vector256<ulong> mantMask = Vector256.Create(0x000FFFFFFFFFFFFFUL);
            Vector256<ulong> oneBits = Vector256.Create(0x3FF0000000000000UL);
            Vector256<double> one = Vector256.Create(1.0);
            Vector256<double> two = Vector256.Create(2.0);
            Vector256<double> half = Vector256.Create(0.5);
            Vector256<double> sqrtTwo = Vector256.Create(1.41421356237309504880);
            Vector256<double> ln2 = Vector256.Create(0.69314718055994530942);

            Vector256<ulong> xi = x.AsUInt64();
            Vector256<long> exp64 = Avx2.Subtract(Avx2.ShiftRightLogical(Avx2.And(xi, expMask), 52).AsInt64(), Vector256.Create(1023L));
            Vector256<int> shuf = Avx2.PermuteVar8x32(exp64.AsInt32(), Vector256.Create(0, 2, 4, 6, 0, 0, 0, 0));
            Vector256<double> e = Avx.ConvertToVector256Double(shuf.GetLower());

            Vector256<double> m = Avx2.Or(Avx2.And(xi, mantMask), oneBits).AsDouble();
            Vector256<double> cmp = Avx.Compare(m, sqrtTwo, FloatComparisonMode.OrderedGreaterThanOrEqualNonSignaling);
            m = Avx.BlendVariable(m, Avx.Multiply(m, half), cmp);
            e = Avx.BlendVariable(e, Avx.Add(e, one), cmp);

            Vector256<double> t = Avx.Divide(Avx.Subtract(m, one), Avx.Add(m, one));
            Vector256<double> t2 = Avx.Multiply(t, t);

            Vector256<double> p = Vector256.Create(1.0 / 13.0);
            if (Fma.IsSupported)
            {
                p = Fma.MultiplyAdd(p, t2, Vector256.Create(1.0 / 11.0));
                p = Fma.MultiplyAdd(p, t2, Vector256.Create(1.0 / 9.0));
                p = Fma.MultiplyAdd(p, t2, Vector256.Create(1.0 / 7.0));
                p = Fma.MultiplyAdd(p, t2, Vector256.Create(1.0 / 5.0));
                p = Fma.MultiplyAdd(p, t2, Vector256.Create(1.0 / 3.0));
                p = Fma.MultiplyAdd(p, t2, one);
                Vector256<double> lnm = Avx.Multiply(two, Avx.Multiply(t, p));
                Vector256<double> res = Fma.MultiplyAdd(e, ln2, lnm);
                Vector256<double> valid = Avx.Compare(x, Vector256<double>.Zero, FloatComparisonMode.OrderedGreaterThanNonSignaling);
                return Avx.BlendVariable(Vector256.Create(-1e300), res, valid);
            }
            else
            {
                p = Avx.Add(Avx.Multiply(p, t2), Vector256.Create(1.0 / 11.0));
                p = Avx.Add(Avx.Multiply(p, t2), Vector256.Create(1.0 / 9.0));
                p = Avx.Add(Avx.Multiply(p, t2), Vector256.Create(1.0 / 7.0));
                p = Avx.Add(Avx.Multiply(p, t2), Vector256.Create(1.0 / 5.0));
                p = Avx.Add(Avx.Multiply(p, t2), Vector256.Create(1.0 / 3.0));
                p = Avx.Add(Avx.Multiply(p, t2), one);
                Vector256<double> lnm = Avx.Multiply(two, Avx.Multiply(t, p));
                Vector256<double> res = Avx.Add(Avx.Multiply(e, ln2), lnm);
                Vector256<double> valid = Avx.Compare(x, Vector256<double>.Zero, FloatComparisonMode.OrderedGreaterThanNonSignaling);
                return Avx.BlendVariable(Vector256.Create(-1e300), res, valid);
            }
        }
#endif

        private readonly struct ColorScaleParams
        {
            public readonly double Range;
            public readonly double Scale;
            public readonly double InvScaleLn;
            public readonly double InvScaleLog10;
            public readonly double LogOffset;

            private ColorScaleParams(double range, double scale, double invScaleLn, double invScaleLog10, double logOffset)
            {
                Range = range;
                Scale = scale;
                InvScaleLn = invScaleLn;
                InvScaleLog10 = invScaleLog10;
                LogOffset = logOffset;
            }

            public static ColorScaleParams From(double min, double max)
            {
                double range = max - min;
                double scale = !double.IsNaN(range) && range != 0.0 ? 764.0 / range : 0.0;
                double invScaleLn = range > 0.0 ? 764.0 / Math.Log(range) : 0.0;
                double invScaleLog10 = range > 0.0 ? 764.0 / Math.Log10(range) : 0.0;
                double logOffset = -min + double.Epsilon;
                return new ColorScaleParams(range, scale, invScaleLn, invScaleLog10, logOffset);
            }
        }

        /// <summary>
        /// Zero-transpose direct contiguous rendering when backed by a row-major buffer (CreateAsync path)
        /// </summary>
        private unsafe void ProcessBitmapRowMajor(SKBitmap bitmap, double[] rowMajor, double min, double max, ConvertMode convertMode, uint[] packed)
        {
            int width = XSize;
            int height = YSize;
            var colorScale = ColorScaleParams.From(min, max);
            double scale = colorScale.Scale;
            double invScaleLn = colorScale.InvScaleLn;
            double invScaleLog10 = colorScale.InvScaleLog10;
            double logOffset = colorScale.LogOffset;

            var pixelPtr = (uint*)bitmap.GetPixels().ToPointer();
            int stride = bitmap.RowBytes >> 2;

            fixed (double* srcBase = rowMajor)
            fixed (uint* packedBase = packed)
            {
                nint srcAddr = (nint)srcBase;
                nint dstAddr = (nint)pixelPtr;
                nint packedAddr = (nint)packedBase;

                void RenderRowStrip(int yStart, int yEnd)
                {
                    double* sBase = (double*)srcAddr;
                    uint* dBase = (uint*)dstAddr;
                    uint* pTable = (uint*)packedAddr;

#if NET8_0_OR_GREATER
                    if (Avx2.IsSupported)
                    {
                        Vector256<double> zeroVec = Vector256<double>.Zero;
                        Vector256<double> maxIdxVec = Vector256.Create(764.0);
                        Vector256<double> minVec = Vector256.Create(min);
                        Vector256<double> scaleVec = Vector256.Create(scale);
                        Vector256<double> offsetVec = Vector256.Create(logOffset);
                        double logMul = convertMode == ConvertMode.log ? (invScaleLog10 * 0.43429448190325182765) : invScaleLn;
                        Vector256<double> logMulVec = Vector256.Create(logMul);

                        for (int y = yStart; y < yEnd; y++)
                        {
                            double* srcRow = sBase + (long)y * width;
                            uint* dstRow = dBase + (long)y * stride;
                            int x = 0;

                            if (convertMode == ConvertMode.None)
                            {
                                for (; x <= width - 4; x += 4)
                                {
                                    Vector256<double> v = Avx.LoadVector256(srcRow + x);
                                    v = Avx.Multiply(Avx.Subtract(v, minVec), scaleVec);
                                    v = Avx.Min(Avx.Max(v, zeroVec), maxIdxVec);
                                    Vector128<int> idx = Avx.ConvertToVector128Int32WithTruncation(v);
                                    Sse2.Store(dstRow + x, Lookup4Colors(pTable, idx));
                                }
                            }
                            else
                            {
                                for (; x <= width - 4; x += 4)
                                {
                                    Vector256<double> v = Avx.Add(Avx.LoadVector256(srcRow + x), offsetVec);
                                    v = Avx.Multiply(FastLogAvx2(v), logMulVec);
                                    v = Avx.Min(Avx.Max(v, zeroVec), maxIdxVec);
                                    Vector128<int> idx = Avx.ConvertToVector128Int32WithTruncation(v);
                                    Sse2.Store(dstRow + x, Lookup4Colors(pTable, idx));
                                }
                            }

                            RenderRowTailScalar(srcRow, dstRow, x, width, min, scale, logOffset, invScaleLog10, invScaleLn, convertMode, pTable);
                        }
                        return;
                    }
#endif
                    for (int y = yStart; y < yEnd; y++)
                    {
                        double* srcRow = sBase + (long)y * width;
                        uint* dstRow = dBase + (long)y * stride;
                        RenderRowTailScalar(srcRow, dstRow, 0, width, min, scale, logOffset, invScaleLog10, invScaleLn, convertMode, pTable);
                    }
                }

                if ((long)width * height >= ParallelPixelThreshold)
                {
                    const int RowBlock = 32;
                    int blocks = (height + RowBlock - 1) / RowBlock;
                    Parallel.For(0, blocks, b =>
                    {
                        int y0 = b * RowBlock;
                        int yEnd = Math.Min(y0 + RowBlock, height);
                        RenderRowStrip(y0, yEnd);
                    });
                }
                else
                {
                    RenderRowStrip(0, height);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void RenderRowTailScalar(
            double* srcRow, uint* dstRow, int startX, int width,
            double min, double scale, double logOffset, double invScaleLog10, double invScaleLn,
            ConvertMode convertMode, uint* pTable)
        {
            if (convertMode == ConvertMode.None)
            {
                for (int x = startX; x < width; x++)
                {
                    int n = (int)((srcRow[x] - min) * scale);
                    if (n > 764) n = 764; else if (n < 0) n = 0;
                    dstRow[x] = pTable[n];
                }
            }
            else if (convertMode == ConvertMode.log)
            {
                for (int x = startX; x < width; x++)
                {
                    int n = (int)(Math.Log10(srcRow[x] + logOffset) * invScaleLog10);
                    if (n > 764) n = 764; else if (n < 0) n = 0;
                    dstRow[x] = pTable[n];
                }
            }
            else
            {
                for (int x = startX; x < width; x++)
                {
                    int n = (int)(Math.Log(srcRow[x] + logOffset) * invScaleLn);
                    if (n > 764) n = 764; else if (n < 0) n = 0;
                    dstRow[x] = pTable[n];
                }
            }
        }

        /// <summary>
        /// Cache-blocked 4x4 register-transposed SIMD rendering for column-major Data[x, y]
        /// </summary>
        private unsafe void ProcessBitmapColMajorOptimized(SKBitmap bitmap, double min, double max, ConvertMode convertMode, uint[] packed)
        {
            int width = XSize;
            int height = YSize;
            var colorScale = ColorScaleParams.From(min, max);
            double scale = colorScale.Scale;
            double invScaleLn = colorScale.InvScaleLn;
            double invScaleLog10 = colorScale.InvScaleLog10;
            double logOffset = colorScale.LogOffset;

            var pixelPtr = (uint*)bitmap.GetPixels().ToPointer();
            int stride = bitmap.RowBytes >> 2;

            fixed (double* dataBase = &_data[0, 0])
            fixed (uint* packedBase = packed)
            {
                nint dataAddr = (nint)dataBase;
                nint dstAddr = (nint)pixelPtr;
                nint packedAddr = (nint)packedBase;

                void ProcessTile(int x0, int xEnd, int y0, int yEnd)
                {
                    double* dPtr = (double*)dataAddr;
                    uint* pDst = (uint*)dstAddr;
                    uint* pTable = (uint*)packedAddr;

#if NET8_0_OR_GREATER
                    if (Avx2.IsSupported)
                    {
                        Vector256<double> zeroVec = Vector256<double>.Zero;
                        Vector256<double> maxIdxVec = Vector256.Create(764.0);
                        Vector256<double> minVec = Vector256.Create(min);
                        Vector256<double> scaleVec = Vector256.Create(scale);
                        Vector256<double> offsetVec = Vector256.Create(logOffset);
                        double logMul = convertMode == ConvertMode.log ? (invScaleLog10 * 0.43429448190325182765) : invScaleLn;
                        Vector256<double> logMulVec = Vector256.Create(logMul);

                        int x = x0;
                        for (; x <= xEnd - 4; x += 4)
                        {
                            double* col0 = dPtr + (long)(x + 0) * height;
                            double* col1 = dPtr + (long)(x + 1) * height;
                            double* col2 = dPtr + (long)(x + 2) * height;
                            double* col3 = dPtr + (long)(x + 3) * height;

                            int y = y0;
                            if (convertMode == ConvertMode.None)
                            {
                                for (; y <= yEnd - 4; y += 4)
                                {
                                    Vector256<double> v0 = Avx.Min(Avx.Max(Avx.Multiply(Avx.Subtract(Avx.LoadVector256(col0 + y), minVec), scaleVec), zeroVec), maxIdxVec);
                                    Vector256<double> v1 = Avx.Min(Avx.Max(Avx.Multiply(Avx.Subtract(Avx.LoadVector256(col1 + y), minVec), scaleVec), zeroVec), maxIdxVec);
                                    Vector256<double> v2 = Avx.Min(Avx.Max(Avx.Multiply(Avx.Subtract(Avx.LoadVector256(col2 + y), minVec), scaleVec), zeroVec), maxIdxVec);
                                    Vector256<double> v3 = Avx.Min(Avx.Max(Avx.Multiply(Avx.Subtract(Avx.LoadVector256(col3 + y), minVec), scaleVec), zeroVec), maxIdxVec);

                                    Vector128<uint> r0 = Lookup4Colors(pTable, Avx.ConvertToVector128Int32WithTruncation(v0));
                                    Vector128<uint> r1 = Lookup4Colors(pTable, Avx.ConvertToVector128Int32WithTruncation(v1));
                                    Vector128<uint> r2 = Lookup4Colors(pTable, Avx.ConvertToVector128Int32WithTruncation(v2));
                                    Vector128<uint> r3 = Lookup4Colors(pTable, Avx.ConvertToVector128Int32WithTruncation(v3));

                                    Transpose4x4(r0, r1, r2, r3, out var row0, out var row1, out var row2, out var row3);

                                    Sse2.Store(pDst + (long)(y + 0) * stride + x, row0);
                                    Sse2.Store(pDst + (long)(y + 1) * stride + x, row1);
                                    Sse2.Store(pDst + (long)(y + 2) * stride + x, row2);
                                    Sse2.Store(pDst + (long)(y + 3) * stride + x, row3);
                                }
                            }
                            else
                            {
                                for (; y <= yEnd - 4; y += 4)
                                {
                                    Vector256<double> v0 = Avx.Min(Avx.Max(Avx.Multiply(FastLogAvx2(Avx.Add(Avx.LoadVector256(col0 + y), offsetVec)), logMulVec), zeroVec), maxIdxVec);
                                    Vector256<double> v1 = Avx.Min(Avx.Max(Avx.Multiply(FastLogAvx2(Avx.Add(Avx.LoadVector256(col1 + y), offsetVec)), logMulVec), zeroVec), maxIdxVec);
                                    Vector256<double> v2 = Avx.Min(Avx.Max(Avx.Multiply(FastLogAvx2(Avx.Add(Avx.LoadVector256(col2 + y), offsetVec)), logMulVec), zeroVec), maxIdxVec);
                                    Vector256<double> v3 = Avx.Min(Avx.Max(Avx.Multiply(FastLogAvx2(Avx.Add(Avx.LoadVector256(col3 + y), offsetVec)), logMulVec), zeroVec), maxIdxVec);

                                    Vector128<uint> r0 = Lookup4Colors(pTable, Avx.ConvertToVector128Int32WithTruncation(v0));
                                    Vector128<uint> r1 = Lookup4Colors(pTable, Avx.ConvertToVector128Int32WithTruncation(v1));
                                    Vector128<uint> r2 = Lookup4Colors(pTable, Avx.ConvertToVector128Int32WithTruncation(v2));
                                    Vector128<uint> r3 = Lookup4Colors(pTable, Avx.ConvertToVector128Int32WithTruncation(v3));

                                    Transpose4x4(r0, r1, r2, r3, out var row0, out var row1, out var row2, out var row3);

                                    Sse2.Store(pDst + (long)(y + 0) * stride + x, row0);
                                    Sse2.Store(pDst + (long)(y + 1) * stride + x, row1);
                                    Sse2.Store(pDst + (long)(y + 2) * stride + x, row2);
                                    Sse2.Store(pDst + (long)(y + 3) * stride + x, row3);
                                }
                            }

                            for (; y < yEnd; y++)
                            {
                                uint* dstRow = pDst + (long)y * stride + x;
                                dstRow[0] = MapSingleScalar(col0[y], min, scale, logOffset, invScaleLog10, invScaleLn, convertMode, pTable);
                                dstRow[1] = MapSingleScalar(col1[y], min, scale, logOffset, invScaleLog10, invScaleLn, convertMode, pTable);
                                dstRow[2] = MapSingleScalar(col2[y], min, scale, logOffset, invScaleLog10, invScaleLn, convertMode, pTable);
                                dstRow[3] = MapSingleScalar(col3[y], min, scale, logOffset, invScaleLog10, invScaleLn, convertMode, pTable);
                            }
                        }

                        for (; x < xEnd; x++)
                        {
                            double* col = dPtr + (long)x * height;
                            for (int y = y0; y < yEnd; y++)
                            {
                                pDst[(long)y * stride + x] = MapSingleScalar(col[y], min, scale, logOffset, invScaleLog10, invScaleLn, convertMode, pTable);
                            }
                        }
                        return;
                    }
#endif
                    var maxIdxV = new Vector<double>(764.0);
                    var zeroV = Vector<double>.Zero;
                    var scaleV = new Vector<double>(scale);
                    var minV = new Vector<double>(min);

                    for (int x = x0; x < xEnd; x++)
                    {
                        double* col = dPtr + (long)x * height;
                        int y = y0;
                        if (VectorSize > 1 && convertMode == ConvertMode.None)
                        {
                            for (; y <= yEnd - VectorSize; y += VectorSize)
                            {
                                var vec = Unsafe.Read<Vector<double>>(col + y);
                                vec = Vector.Min(Vector.Max((vec - minV) * scaleV, zeroV), maxIdxV);
                                for (int v = 0; v < VectorSize; v++)
                                {
                                    int idx = (int)vec[v];
                                    if ((uint)idx > 764u) idx = idx < 0 ? 0 : 764;
                                    pDst[(long)(y + v) * stride + x] = pTable[idx];
                                }
                            }
                        }
                        for (; y < yEnd; y++)
                        {
                            pDst[(long)y * stride + x] = MapSingleScalar(col[y], min, scale, logOffset, invScaleLog10, invScaleLn, convertMode, pTable);
                        }
                    }
                }

                if ((long)width * height >= ParallelPixelThreshold)
                {
                    const int XTile = 32; // 32 * 4B = 128B (2 full cache lines -> zero false sharing)
                    const int YTile = 256;
                    int xTiles = (width + XTile - 1) / XTile;
                    int yTiles = (height + YTile - 1) / YTile;
                    int totalTiles = xTiles * yTiles;

                    Parallel.For(0, totalTiles, t =>
                    {
                        int yt = t / xTiles;
                        int xt = t % xTiles;
                        int x0 = xt * XTile;
                        int y0 = yt * YTile;
                        ProcessTile(x0, Math.Min(x0 + XTile, width), y0, Math.Min(y0 + YTile, height));
                    });
                }
                else
                {
                    ProcessTile(0, width, 0, height);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe uint MapSingleScalar(
            double v, double min, double scale, double logOffset, double invScaleLog10, double invScaleLn,
            ConvertMode convertMode, uint* pTable)
        {
            int n;
            if (convertMode == ConvertMode.None)
                n = (int)((v - min) * scale);
            else if (convertMode == ConvertMode.log)
                n = (int)(Math.Log10(v + logOffset) * invScaleLog10);
            else
                n = (int)(Math.Log(v + logOffset) * invScaleLn);

            if (n > 764) n = 764;
            else if (n < 0) n = 0;
            return pTable[n];
        }

        private unsafe SKBitmap CreateBitmapWithOutOfRangeColor(double min, double max, ConvertMode convertMode, uint[] packed)
        {
            var bitmap = new SKBitmap(XSize, YSize, SKColorType.Rgba8888, SKAlphaType.Opaque);
            try
            {
                if (XSize > 0 && YSize > 0 && bitmap.GetPixels() == IntPtr.Zero)
                    throw new InvalidOperationException("SKBitmap pixel buffer is unavailable.");

                int width = XSize;
                int height = YSize;
                if (width == 0 || height == 0) return bitmap;

                var colorScale = ColorScaleParams.From(min, max);
                double invScaleLn = colorScale.InvScaleLn;
                double invScaleLog10 = colorScale.InvScaleLog10;
                double scale = colorScale.Scale;
                uint outOfRangePacked = PackRgba(OutOfRangeColor.Red, OutOfRangeColor.Green, OutOfRangeColor.Blue, OutOfRangeColor.Alpha);
                double logOffset = colorScale.LogOffset;

                var data = Data;
                var pixelPtr = (uint*)bitmap.GetPixels().ToPointer();
                int stride = bitmap.RowBytes >> 2;

                fixed (uint* packedBase = packed)
                {
                    nint dstAddr = (nint)pixelPtr;
                    nint packedAddr = (nint)packedBase;

                    void ProcessRows(int yStart, int yEnd)
                    {
                        uint* pDst = (uint*)dstAddr;
                        uint* pTable = (uint*)packedAddr;
                        for (int y = yStart; y < yEnd; y++)
                        {
                            uint* rowPtr = pDst + (long)y * stride;
                            for (int x = 0; x < width; x++)
                            {
                                double value = data[x, y];
                                if (value > max || value < min || double.IsNaN(value))
                                {
                                    rowPtr[x] = outOfRangePacked;
                                }
                                else
                                {
                                    rowPtr[x] = MapSingleScalar(value, min, scale, logOffset, invScaleLog10, invScaleLn, convertMode, pTable);
                                }
                            }
                        }
                    }

                    if ((long)width * height >= ParallelPixelThreshold)
                    {
                        Parallel.For(0, height, y => ProcessRows(y, y + 1));
                    }
                    else
                    {
                        ProcessRows(0, height);
                    }
                }

                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        private unsafe void ProcessBitmapScalar(SKBitmap bitmap, double min, double max, ConvertMode convertMode, uint[] packed)
        {
            int width = XSize;
            int height = YSize;
            var colorScale = ColorScaleParams.From(min, max);
            double invScaleLn = colorScale.InvScaleLn;
            double invScaleLog10 = colorScale.InvScaleLog10;
            double scale = colorScale.Scale;
            double logOffset = colorScale.LogOffset;

            var data = Data;
            var pixelPtr = (uint*)bitmap.GetPixels().ToPointer();
            int stride = bitmap.RowBytes >> 2;

            fixed (uint* pTable = packed)
            {
                for (int x = 0; x < width; x++)
                {
                    uint* columnPtr = pixelPtr + x;
                    for (int y = 0; y < height; y++)
                    {
                        columnPtr[(long)y * stride] = MapSingleScalar(data[x, y], min, scale, logOffset, invScaleLog10, invScaleLn, convertMode, pTable);
                    }
                }
            }
        }

        public void SaveAs(string filename)
        {
            EnterOperation();
            try
            {
                if (filename == null) throw new ArgumentNullException(nameof(filename));
                if (string.IsNullOrWhiteSpace(filename))
                    throw new ArgumentException("Filename must not be empty or whitespace.", nameof(filename));
                var data = Data;
                using (var sw = new StreamWriter(filename, append: false, Encoding.UTF8, bufferSize: 65536))
                {
                    for (int j = 0; j < YSize; j++)
                    {
                        for (int i = 0; i < XSize; i++)
                        {
                            sw.Write(data[i, j].ToString(CultureInfo.InvariantCulture));
                            sw.Write('\t');
                        }
                        sw.WriteLine();
                    }
                }
            }
            finally
            {
                ExitOperation();
            }
        }

        public double[] GetColumnData(int columnNumber)
        {
            EnterOperation();
            try
            {
                if ((uint)columnNumber >= (uint)XSize)
                    throw new ArgumentOutOfRangeException(nameof(columnNumber));
                double[] columnData = new double[YSize];
                if (_data != null)
                {
                    if ((long)XSize * YSize * sizeof(double) > int.MaxValue)
                    {
                        for (int j = 0; j < YSize; j++)
                        {
                            columnData[j] = _data[columnNumber, j];
                        }
                    }
                    else
                    {
                        Buffer.BlockCopy(_data, columnNumber * YSize * sizeof(double), columnData, 0, YSize * sizeof(double));
                    }
                }
                else
                {
                    var rowBuf = _rowMajorBuffer;
                    int w = XSize;
                    for (int j = 0; j < YSize; j++)
                    {
                        columnData[j] = rowBuf[j * w + columnNumber];
                    }
                }
                return columnData;
            }
            finally
            {
                ExitOperation();
            }
        }

        public double[] GetRowData(int rowNumber)
        {
            EnterOperation();
            try
            {
                if ((uint)rowNumber >= (uint)YSize)
                    throw new ArgumentOutOfRangeException(nameof(rowNumber));
                double[] rowData = new double[XSize];
                if (_rowMajorBuffer != null)
                {
                    var rowBuf = _rowMajorBuffer;
                    if ((long)rowNumber * XSize * sizeof(double) > int.MaxValue)
                    {
                        for (int i = 0; i < XSize; i++)
                        {
                            rowData[i] = rowBuf[(int)((long)rowNumber * XSize + i)];
                        }
                    }
                    else
                    {
                        Buffer.BlockCopy(rowBuf, rowNumber * XSize * sizeof(double), rowData, 0, XSize * sizeof(double));
                    }
                }
                else
                {
                    var data = Data;
                    for (int i = 0; i < XSize; i++)
                    {
                        rowData[i] = data[i, rowNumber];
                    }
                }
                return rowData;
            }
            finally
            {
                ExitOperation();
            }
        }

        #region Image Processing

        public unsafe HeatmapRenderer GetPlaneCorrection()
        {
            EnterOperation();
            try
            {
            if (PixelSize == 0) throw new ApplicationException("Set pixel size");
            if (PixelSize < 0 || double.IsNaN(PixelSize) || double.IsInfinity(PixelSize))
                throw new InvalidOperationException("PixelSize must be positive and finite.");

            var srcData = Data;
            int width = XSize;
            int height = YSize;
            double[,] corrected = new double[width, height];
            if (width == 0 || height == 0) return new HeatmapRenderer(corrected, PixelSize);

            // Closed-form O(1) normal equation matrix coefficients
            double nx = width;
            double ny = height;
            double sf = nx * ny;
            double sumI = nx * (nx - 1.0) * 0.5;
            double sumJ = ny * (ny - 1.0) * 0.5;
            double sumI2 = nx * (nx - 1.0) * (2.0 * nx - 1.0) / 6.0;
            double sumJ2 = ny * (ny - 1.0) * (2.0 * ny - 1.0) / 6.0;
            double p2 = PixelSize * PixelSize;

            double sa = ny * sumI2 * p2;
            double sb = sumI * sumJ * p2;
            double sc = ny * sumI * PixelSize;
            double sd = nx * sumJ2 * p2;
            double se = nx * sumJ * PixelSize;

            double sg = 0.0, sh = 0.0, si = 0.0;

            fixed (double* srcBase = &srcData[0, 0])
            fixed (double* dstBase = &corrected[0, 0])
            {
                for (int i = 0; i < width; i++)
                {
                    double* col = srcBase + (long)i * height;
                    double colSum = 0.0;
                    double colJSum = 0.0;
                    int j = 0;

#if NET8_0_OR_GREATER
                    if (Avx.IsSupported && height >= 4)
                    {
                        Vector256<double> vSum = Vector256<double>.Zero;
                        Vector256<double> vJSum = Vector256<double>.Zero;
                        Vector256<double> jVec = Vector256.Create(0.0, 1.0, 2.0, 3.0);
                        Vector256<double> jStep = Vector256.Create(4.0);

                        for (; j <= height - 4; j += 4)
                        {
                            Vector256<double> v = Avx.LoadVector256(col + j);
                            vSum = Avx.Add(vSum, v);
                            vJSum = Fma.IsSupported
                                ? Fma.MultiplyAdd(jVec, v, vJSum)
                                : Avx.Add(vJSum, Avx.Multiply(jVec, v));
                            jVec = Avx.Add(jVec, jStep);
                        }
                        colSum = (vSum.GetElement(0) + vSum.GetElement(1)) + (vSum.GetElement(2) + vSum.GetElement(3));
                        colJSum = (vJSum.GetElement(0) + vJSum.GetElement(1)) + (vJSum.GetElement(2) + vJSum.GetElement(3));
                    }
#endif
                    for (; j < height; j++)
                    {
                        double v = col[j];
                        colSum += v;
                        colJSum += j * v;
                    }

                    si += colSum;
                    sg += i * colSum;
                    sh += colJSum;
                }

                sg *= PixelSize;
                sh *= PixelSize;

                double d11 = sd * sf - se * se;
                double d12 = se * sc - sb * sf;
                double d13 = sb * se - sc * sd;
                double d22 = sa * sf - sc * sc;
                double d23 = sb * sc - sa * se;
                double d33 = sa * sd - sb * sb;
                double det = sa * d11 + sb * d12 + sc * d13;
                double invDet = det != 0.0 ? 1.0 / det : 0.0;

                double aStep = (d11 * sg + d12 * sh + d13 * si) * invDet * PixelSize;
                double bStep = (d12 * sg + d22 * sh + d23 * si) * invDet * PixelSize;
                double c = (d13 * sg + d23 * sh + d33 * si) * invDet;

                for (int i = 0; i < width; i++)
                {
                    double* col = srcBase + (long)i * height;
                    double* dst = dstBase + (long)i * height;
                    double basePlane = aStep * i + c;
                    int j = 0;

#if NET8_0_OR_GREATER
                    if (Avx.IsSupported && height >= 4)
                    {
                        Vector256<double> planeVec = Vector256.Create(
                            basePlane,
                            basePlane + bStep,
                            basePlane + 2.0 * bStep,
                            basePlane + 3.0 * bStep);
                        Vector256<double> bStep4 = Vector256.Create(4.0 * bStep);

                        for (; j <= height - 4; j += 4)
                        {
                            Vector256<double> v = Avx.LoadVector256(col + j);
                            Avx.Store(dst + j, Avx.Subtract(v, planeVec));
                            planeVec = Avx.Add(planeVec, bStep4);
                        }
                    }
#endif
                    for (; j < height; j++)
                    {
                        dst[j] = col[j] - (basePlane + bStep * j);
                    }
                }
            }

            return new HeatmapRenderer(corrected, PixelSize);
            }
            finally
            {
                ExitOperation();
            }
        }

        public HeatmapRenderer GetTrim(int x0, int y0, int xSizeNew, int ySizeNew)
        {
            EnterOperation();
            try
            {
                if (x0 < 0) throw new ArgumentOutOfRangeException(nameof(x0));
                if (y0 < 0) throw new ArgumentOutOfRangeException(nameof(y0));
                if (xSizeNew < 0) throw new ArgumentOutOfRangeException(nameof(xSizeNew));
                if (ySizeNew < 0) throw new ArgumentOutOfRangeException(nameof(ySizeNew));
                if ((long)x0 + xSizeNew > XSize)
                    throw new ArgumentOutOfRangeException(x0 > XSize ? nameof(x0) : nameof(xSizeNew));
                if ((long)y0 + ySizeNew > YSize)
                    throw new ArgumentOutOfRangeException(y0 > YSize ? nameof(y0) : nameof(ySizeNew));
                if (xSizeNew == 0 || ySizeNew == 0)
                    return new HeatmapRenderer(new double[0, 0], PixelSize);

                var srcData = Data;
                double[,] trimming = new double[xSizeNew, ySizeNew];
                int rowBytes = ySizeNew * sizeof(double);
                for (int i = 0; i < xSizeNew; i++)
                {
                    Buffer.BlockCopy(
                        srcData,
                        ((x0 + i) * YSize + y0) * sizeof(double),
                        trimming,
                        (i * ySizeNew) * sizeof(double),
                        rowBytes);
                }

                return new HeatmapRenderer(trimming, PixelSize);
            }
            finally
            {
                ExitOperation();
            }
        }

        public unsafe HeatmapRenderer GetRotateCCW()
        {
            EnterOperation();
            try
            {
            var srcData = Data;
            int w = XSize;
            int h = YSize;
            double[,] rotated = new double[h, w];
            if (w == 0 || h == 0) return new HeatmapRenderer(rotated, PixelSize);

            fixed (double* src = &srcData[0, 0])
            fixed (double* dst = &rotated[0, 0])
            {
                const int Tile = 32;
                for (int i0 = 0; i0 < w; i0 += Tile)
                {
                    int iEnd = Math.Min(i0 + Tile, w);
                    for (int j0 = 0; j0 < h; j0 += Tile)
                    {
                        int jEnd = Math.Min(j0 + Tile, h);
                        for (int i = i0; i < iEnd; i++)
                        {
                            double* srcCol = src + (long)(w - 1 - i) * h;
                            for (int j = j0; j < jEnd; j++)
                            {
                                dst[(long)j * w + i] = srcCol[j];
                            }
                        }
                    }
                }
            }

            return new HeatmapRenderer(rotated, PixelSize);
            }
            finally
            {
                ExitOperation();
            }
        }

        public unsafe HeatmapRenderer GetRotateCW()
        {
            EnterOperation();
            try
            {
            var srcData = Data;
            int w = XSize;
            int h = YSize;
            double[,] rotated = new double[h, w];
            if (w == 0 || h == 0) return new HeatmapRenderer(rotated, PixelSize);

            fixed (double* src = &srcData[0, 0])
            fixed (double* dst = &rotated[0, 0])
            {
                const int Tile = 32;
                for (int i0 = 0; i0 < w; i0 += Tile)
                {
                    int iEnd = Math.Min(i0 + Tile, w);
                    for (int j0 = 0; j0 < h; j0 += Tile)
                    {
                        int jEnd = Math.Min(j0 + Tile, h);
                        for (int i = i0; i < iEnd; i++)
                        {
                            double* srcCol = src + (long)i * h;
                            for (int j = j0; j < jEnd; j++)
                            {
                                dst[(long)j * w + i] = srcCol[h - 1 - j];
                            }
                        }
                    }
                }
            }

            return new HeatmapRenderer(rotated, PixelSize);
            }
            finally
            {
                ExitOperation();
            }
        }

        public HeatmapRenderer GetRotate(double rad)
        {
            EnterOperation();
            try
            {
                if (double.IsNaN(rad) || double.IsInfinity(rad))
                    throw new ArgumentOutOfRangeException(nameof(rad));
                if (XSize == 0 || YSize == 0)
                    return new HeatmapRenderer(new double[0, 0], PixelSize);

                var srcData = Data;
                double cos = Math.Cos(rad);
                double sin = Math.Sin(rad);

                int int_cos = (int)(cos * 1024);
                int int_sin = (int)(sin * 1024);

                int dw = (int)(Math.Abs(XSize * cos) + Math.Abs(YSize * sin) + 0.5);
                int dh = (int)(Math.Abs(XSize * sin) + Math.Abs(YSize * cos) + 0.5);

                int sCX = XSize / 2;
                int sCY = YSize / 2;
                int dCX = dw / 2;
                int dCY = dh / 2;

                double[,] newZMap = new double[dw, dh];
                for (int x2 = 0; x2 < dw; x2++)
                {
                    int dxCos = (x2 - dCX) * int_cos;
                    int dxSin = (x2 - dCX) * int_sin;
                    for (int y2 = 0; y2 < dh; y2++)
                    {
                        int dy = y2 - dCY;
                        int x1 = ((dxCos - dy * int_sin) >> 10) + sCX;
                        int y1 = ((dxSin + dy * int_cos) >> 10) + sCY;

                        if ((uint)x1 < (uint)XSize && (uint)y1 < (uint)YSize)
                        {
                            newZMap[x2, y2] = srcData[x1, y1];
                        }
                    }
                }

                return new HeatmapRenderer(newZMap, PixelSize);
            }
            finally
            {
                ExitOperation();
            }
        }

        #endregion Image Processing
    }
}