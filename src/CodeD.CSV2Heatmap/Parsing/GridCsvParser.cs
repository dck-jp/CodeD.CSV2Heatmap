using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using UtfUnknown;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace CodeD
{
    public class GridCsvParser : IDisposable
    {
        public string Header { get; private set; }
        private double[,] _data;
        private readonly object _dataLock = new object();
        private double[] _rowMajorBuffer;
        private bool _rowMajorBufferIsFromPool;
        private bool _rowMajorBufferWasExtracted;

        private static readonly double[] Pow10Neg = new double[]
        {
            1.0, 1e-1, 1e-2, 1e-3, 1e-4, 1e-5, 1e-6, 1e-7,
            1e-8, 1e-9, 1e-10, 1e-11, 1e-12, 1e-13, 1e-14, 1e-15
        };

        /// <summary>
        /// Two-dimensional data array. Accessing this property allocates and copies
        /// the internal row-major buffer into `double[,]` and returns the pooled buffer.
        /// </summary>
        public double[,] Data
        {
            get
            {
                if (_rowMajorBufferWasExtracted)
                {
                    throw new InvalidOperationException("Row-major buffer was extracted; Data[,] is not available. Create Data before extracting the buffer or use GetRowMajorBuffer/Create copy.");
                }
                if (_data == null)
                {
                    lock (_dataLock)
                    {
                        if (_data == null)
                        {
                            if (_rowMajorBuffer == null)
                            {
                                _data = new double[XSize, YSize];
                            }
                            else
                            {
                                var data2d = new double[XSize, YSize];
                                int w = XSize;
                                int h = YSize;
                                var src = _rowMajorBuffer;
                                for (int col = 0; col < w; col++)
                                {
                                    for (int row = 0; row < h; row++)
                                    {
                                        data2d[col, row] = src[row * w + col];
                                    }
                                }
                                _data = data2d;
                                if (_rowMajorBufferIsFromPool)
                                {
                                    ArrayPool<double>.Shared.Return(_rowMajorBuffer, clearArray: false);
                                }
                                _rowMajorBuffer = null;
                                _rowMajorBufferIsFromPool = false;
                            }
                        }
                    }
                }
                return _data;
            }
            private set => _data = value;
        }

        private bool _disposed;

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;
            if (_rowMajorBuffer != null && _rowMajorBufferIsFromPool)
            {
                ArrayPool<double>.Shared.Return(_rowMajorBuffer, clearArray: false);
                _rowMajorBuffer = null;
                _rowMajorBufferIsFromPool = false;
            }
        }

        ~GridCsvParser()
        {
            Dispose(false);
        }

        public ReadOnlyMemory<double> GetRowMajorBuffer(bool createIfMissing = false)
        {
            if (_rowMajorBuffer != null) return new ReadOnlyMemory<double>(_rowMajorBuffer, 0, XSize * YSize);
            if (!createIfMissing) return ReadOnlyMemory<double>.Empty;
            if (_data == null) return ReadOnlyMemory<double>.Empty;

            var pool = ArrayPool<double>.Shared;
            var buf = pool.Rent(XSize * YSize);
            int w = XSize;
            int h = YSize;
            for (int col = 0; col < w; col++)
            {
                for (int row = 0; row < h; row++)
                {
                    buf[row * w + col] = _data[col, row];
                }
            }
            _rowMajorBuffer = buf;
            _rowMajorBufferIsFromPool = true;
            _rowMajorBufferWasExtracted = false;
            return new ReadOnlyMemory<double>(_rowMajorBuffer, 0, w * h);
        }

        public double[] ExtractRowMajorBuffer(bool createIfMissing = false)
        {
            if (_rowMajorBuffer == null)
            {
                if (!createIfMissing) throw new InvalidOperationException("No row-major buffer available; call GetRowMajorBuffer(true) to create one or pass createIfMissing=true.");
                if (_data == null) throw new InvalidOperationException("Data is not available to create a row-major buffer.");
                var pool = ArrayPool<double>.Shared;
                var buf = pool.Rent(XSize * YSize);
                int w = XSize;
                int h = YSize;
                for (int col = 0; col < w; col++)
                {
                    for (int row = 0; row < h; row++)
                    {
                        buf[row * w + col] = _data[col, row];
                    }
                }
                _rowMajorBuffer = buf;
                _rowMajorBufferIsFromPool = true;
            }
            var ret = _rowMajorBuffer;
            _rowMajorBuffer = null;
            _rowMajorBufferIsFromPool = false;
            _rowMajorBufferWasExtracted = true;
            return ret;
        }

        public int XSize { get; private set; }
        public int YSize { get; private set; }
        public double Max { get; private set; }
        public double Min { get; private set; }

        private GridCsvParser()
        {
        }

        private delegate bool SpanTryParseDelegate(ReadOnlySpan<char> span, NumberStyles style, IFormatProvider provider, out double result);
        private static readonly SpanTryParseDelegate TryParseSpanDelegate;

        static GridCsvParser()
        {
            try
            {
                var readOnlySpanType = typeof(ReadOnlySpan<char>);
                var method = typeof(double).GetMethod("TryParse", new Type[] { readOnlySpanType, typeof(NumberStyles), typeof(IFormatProvider), typeof(double).MakeByRefType() });
                if (method != null)
                {
                    TryParseSpanDelegate = (SpanTryParseDelegate)Delegate.CreateDelegate(typeof(SpanTryParseDelegate), method);
                }
            }
            catch
            {
                TryParseSpanDelegate = null;
            }
        }

        public static async Task<GridCsvParser> CreateAsync(string filename)
        {
            var parser = new GridCsvParser();
            await parser.ParseZMapFileAsync(filename).ConfigureAwait(false);
            return parser;
        }

        private static Encoding DetectEncodingFast(Stream stream)
        {
            // Sample at most 64KB instead of reading the entire multi-MB file
            long origPos = stream.Position;
            int sampleSize = (int)Math.Min(65536L, stream.Length - origPos);
            if (sampleSize <= 0) return Encoding.UTF8;

            // Quick BOM check first
            byte[] sample = ArrayPool<byte>.Shared.Rent(sampleSize);
            try
            {
                int read = 0;
                while (read < sampleSize)
                {
                    int n = stream.Read(sample, read, sampleSize - read);
                    if (n == 0) break;
                    read += n;
                }
                stream.Position = origPos;

                if (read >= 3 && sample[0] == 0xEF && sample[1] == 0xBB && sample[2] == 0xBF)
                    return Encoding.UTF8;

                // Pure ASCII check (very common in numeric CSVs; avoids CharsetDetector state machine cost)
                bool pureAscii = true;
                for (int i = 0; i < read; i++)
                {
                    if (sample[i] >= 0x80) { pureAscii = false; break; }
                }
                if (pureAscii) return Encoding.UTF8;

                using (var ms = new MemoryStream(sample, 0, read, writable: false))
                {
                    var result = CharsetDetector.DetectFromStream(ms);
                    return result.Detected?.Encoding ?? Encoding.UTF8;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(sample);
            }
        }

        private static bool IsAsciiCompatibleSingleByteOrUtf8(Encoding encoding)
        {
            int cp = encoding.CodePage;
            // UTF-8 (65001) and US-ASCII (20127) keep ASCII digits, '.', '-', '+', '\t', ',', ' ', '\r', '\n' identical in bytes
            return cp == 65001 || cp == 20127;
        }

        private async Task ParseZMapFileAsync(string filename)
        {
            using (var fs = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 65536, useAsync: true))
            {
                long fileLenLong = fs.Length;
                if (fileLenLong == 0)
                {
                    Header = string.Empty;
                    return;
                }

                Encoding encoding = DetectEncodingFast(fs);

                // Fast single-read UTF-8 / ASCII direct byte path(0x7FFFFFC7 = max byte[] length in .NET)
                if (IsAsciiCompatibleSingleByteOrUtf8(encoding) && fileLenLong <= 0x7FFFFFC7L)
                {
                    int fileLen = (int)fileLenLong;
                    byte[] rawBytes = ArrayPool<byte>.Shared.Rent(fileLen);
                    try
                    {
                        int totalRead = 0;
                        while (totalRead < fileLen)
                        {
#if NET8_0_OR_GREATER
                            int n = await fs.ReadAsync(rawBytes.AsMemory(totalRead, fileLen - totalRead)).ConfigureAwait(false);
#else
                            int n = await fs.ReadAsync(rawBytes, totalRead, fileLen - totalRead).ConfigureAwait(false);
#endif
                            if (n == 0) break;
                            totalRead += n;
                        }

                        ParseFromUtf8Bytes(rawBytes, totalRead, encoding);
                        return;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rawBytes);
                    }
                }
            }

            // Fallback path for non-UTF8 encodings (e.g. Shift_JIS / UTF-16)
            await ParseNonUtf8FallbackAsync(filename).ConfigureAwait(false);
        }

        private unsafe void ParseFromUtf8Bytes(byte[] rawBytes, int totalBytes, Encoding encoding)
        {
            int pos = 0;
            if (totalBytes >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
            {
                pos = 3;
            }

            // Trim trailing empty newline at EOF (consistent with StreamReader.ReadLine behavior)
            var headerBuilder = new StringBuilder();
            byte sep = (byte)',';
            int xSize = 0;
            int bodyStartOffset = -1;

            ReadOnlySpan<byte> fullSpan = new ReadOnlySpan<byte>(rawBytes, 0, totalBytes);

            while (pos < totalBytes)
            {
                int lineStart = pos;
                int relNl = fullSpan.Slice(pos).IndexOf((byte)'\n');
                int nlPos = relNl >= 0 ? (pos + relNl) : totalBytes;
                int lineEnd = nlPos;
                if (lineEnd > lineStart && rawBytes[lineEnd - 1] == (byte)'\r') lineEnd--;

                ReadOnlySpan<byte> lineSpan = fullSpan.Slice(lineStart, lineEnd - lineStart);
                if (ContainsStringUtf8(lineSpan))
                {
                    headerBuilder.Append(encoding.GetString(rawBytes, lineStart, lineEnd - lineStart));
                    headerBuilder.Append(Environment.NewLine);
                    pos = nlPos < totalBytes ? nlPos + 1 : totalBytes;
                    continue;
                }

                bodyStartOffset = lineStart;
                sep = GetSplitByte(lineSpan);
                xSize = CountTokensUtf8(lineSpan, sep);
                break;
            }

            Header = headerBuilder.ToString();

            if (bodyStartOffset < 0 || xSize == 0)
            {
                return;
            }

            // Build row start/end offset list in a single SIMD pass over the in-memory byte buffer
            int estRows = Math.Max(16, (totalBytes - bodyStartOffset) / Math.Max(1, xSize * 2) + 8);
            int[] rowStarts = ArrayPool<int>.Shared.Rent(estRows);
            int ySize = 0;

            try
            {
                fixed (byte* pBase = rawBytes)
                {
                    rowStarts[ySize++] = bodyStartOffset;
                    int idx = bodyStartOffset;

#if NET8_0_OR_GREATER
                    if (Avx2.IsSupported && totalBytes - idx >= 32)
                    {
                        Vector256<byte> nlVec = Vector256.Create((byte)'\n');
                        for (; idx <= totalBytes - 32; idx += 32)
                        {
                            Vector256<byte> chunk = Avx.LoadVector256(pBase + idx);
                            uint mask = (uint)Avx2.MoveMask(Avx2.CompareEqual(chunk, nlVec));
                            while (mask != 0)
                            {
                                int bit = BitOperations.TrailingZeroCount(mask);
                                int nextStart = idx + bit + 1;
                                if (nextStart < totalBytes)
                                {
                                    if (ySize == rowStarts.Length) GrowIntBuffer(ref rowStarts);
                                    rowStarts[ySize++] = nextStart;
                                }
                                mask &= mask - 1;
                            }
                        }
                    }
#endif
                    for (; idx < totalBytes; idx++)
                    {
                        if (pBase[idx] == (byte)'\n' && idx + 1 < totalBytes)
                        {
                            if (ySize == rowStarts.Length) GrowIntBuffer(ref rowStarts);
                            rowStarts[ySize++] = idx + 1;
                        }
                    }

                    // Ignore a trailing empty line at the very end if present (e.g. "\n\r" or blank)
                    while (ySize > 0)
                    {
                        int st = rowStarts[ySize - 1];
                        int ed = (ySize < rowStarts.Length && false) ? 0 : totalBytes;
                        if (st < ed) break;
                        ySize--;
                    }

                    if (ySize == 0) return;

                    XSize = xSize;
                    YSize = ySize;

                    var pool = ArrayPool<double>.Shared;
                    double[] rentedBuffer = pool.Rent(xSize * ySize);
                    bool keepBuffer = false;

                    try
                    {
                        fixed (double* dstBase = rentedBuffer)
                        fixed (int* pRowStarts = rowStarts)
                        {
                            nint bytesAddr = (nint)pBase;
                            nint dstAddr = (nint)dstBase;
                            nint startsAddr = (nint)pRowStarts;

                            // Parallelize only when enough cells exist to amortize thread dispatch
                            if ((long)xSize * ySize >= 16384 && ySize >= 4)
                            {
                                int workerCount = Math.Min(Environment.ProcessorCount, Math.Max(1, ySize / 16));
                                if (workerCount <= 1)
                                {
                                    ParseRowRangeUtf8((byte*)bytesAddr, totalBytes, (int*)startsAddr, 0, ySize, xSize, sep, (double*)dstAddr, out double sMin, out double sMax);
                                    Min = double.IsPositiveInfinity(sMin) ? double.NaN : sMin;
                                    Max = double.IsNegativeInfinity(sMax) ? double.NaN : sMax;
                                }
                                else
                                {
                                    double[] workerMins = new double[workerCount];
                                    double[] workerMaxs = new double[workerCount];
                                    int rowsPerWorker = (ySize + workerCount - 1) / workerCount;

                                    Parallel.For(0, workerCount, w =>
                                    {
                                        int rStart = w * rowsPerWorker;
                                        int rEnd = Math.Min(rStart + rowsPerWorker, ySize);
                                        if (rStart >= rEnd)
                                        {
                                            workerMins[w] = double.PositiveInfinity;
                                            workerMaxs[w] = double.NegativeInfinity;
                                            return;
                                        }
                                        // Local min/max stay in CPU registers inside ParseRowRangeUtf8 -> ZERO false sharing!
                                        ParseRowRangeUtf8((byte*)bytesAddr, totalBytes, (int*)startsAddr, rStart, rEnd, xSize, sep, (double*)dstAddr, out double lMin, out double lMax);
                                        workerMins[w] = lMin;
                                        workerMaxs[w] = lMax;
                                    });

                                    double gMin = double.PositiveInfinity;
                                    double gMax = double.NegativeInfinity;
                                    for (int w = 0; w < workerCount; w++)
                                    {
                                        if (workerMins[w] < gMin) gMin = workerMins[w];
                                        if (workerMaxs[w] > gMax) gMax = workerMaxs[w];
                                    }
                                    Min = double.IsPositiveInfinity(gMin) ? double.NaN : gMin;
                                    Max = double.IsNegativeInfinity(gMax) ? double.NaN : gMax;
                                }
                            }
                            else
                            {
                                ParseRowRangeUtf8(pBase, totalBytes, pRowStarts, 0, ySize, xSize, sep, dstBase, out double sMin, out double sMax);
                                Min = double.IsPositiveInfinity(sMin) ? double.NaN : sMin;
                                Max = double.IsNegativeInfinity(sMax) ? double.NaN : sMax;
                            }
                        }

                        _rowMajorBuffer = rentedBuffer;
                        _rowMajorBufferIsFromPool = true;
                        keepBuffer = true;
                    }
                    finally
                    {
                        if (!keepBuffer)
                        {
                            pool.Return(rentedBuffer, clearArray: false);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(rowStarts);
            }
        }

        private static void GrowIntBuffer(ref int[] buffer)
        {
            int[] next = ArrayPool<int>.Shared.Rent(buffer.Length * 2);
            Buffer.BlockCopy(buffer, 0, next, 0, buffer.Length * sizeof(int));
            ArrayPool<int>.Shared.Return(buffer);
            buffer = next;
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
        private static unsafe void ParseRowRangeUtf8(
            byte* pBase, int totalBytes, int* rowStarts,
            int rStart, int rEnd, int xSize, byte sep, double* dstBase,
            out double outMin, out double outMax)
        {
            double localMin = double.PositiveInfinity;
            double localMax = double.NegativeInfinity;

#if NET8_0_OR_GREATER
            bool useAvx2 = Avx2.IsSupported;
            Vector256<byte> sepVec = useAvx2 ? Vector256.Create(sep) : default;
#endif

            for (int r = rStart; r < rEnd; r++)
            {
                int start = rowStarts[r];
                // Next row starts right after '\n', so current line ends at nextStart - 1 (or totalBytes for last row)
                // Note: r + 1 is valid whenever r < total YSize - 1, even across worker boundaries!
                int end = (r + 1 < rEnd) ? (rowStarts[r + 1] - 1) : FindLineEnd(pBase, start, totalBytes);
                if (end > start && pBase[end - 1] == (byte)'\r') end--;

                double* rowOut = dstBase + (long)r * xSize;
                int col = 0;
                int cur = start;

#if NET8_0_OR_GREATER
                if (useAvx2 && sep != (byte)' ')
                {
                    // Fast SIMD bitmask tokenizer for single-delimiter CSV/TSV (',' or '\t')
                    while (cur + 32 <= end && col < xSize)
                    {
                        Vector256<byte> v = Avx.LoadVector256(pBase + cur);
                        uint mask = (uint)Avx2.MoveMask(Avx2.CompareEqual(v, sepVec));
                        if (mask == 0)
                        {
                            // Token is longer than 32 bytes; fall through to scalar advance for this token
                            int tokStart = cur;
                            cur += 32;
                            while (cur < end && pBase[cur] != sep) cur++;
                            int tokLen = cur - tokStart;
                            if (tokLen > 0)
                            {
                                if (FastTryParseDoubleUtf8(pBase + tokStart, tokLen, out double parsed) && !double.IsNaN(parsed))
                                {
                                    rowOut[col] = parsed;
                                    if (parsed < localMin) localMin = parsed;
                                    if (parsed > localMax) localMax = parsed;
                                }
                                else
                                {
                                    rowOut[col] = double.NaN;
                                }
                                col++;
                            }
                            cur++;
                            continue;
                        }

                        // Process all complete tokens contained inside this 32-byte window!
                        int windowBase = cur;
                        int tokBegin = cur;
                        while (mask != 0 && col < xSize)
                        {
                            int bit = BitOperations.TrailingZeroCount(mask);
                            int sepPos = windowBase + bit;
                            int tokLen = sepPos - tokBegin;
                            if (tokLen > 0)
                            {
                                if (FastTryParseDoubleUtf8(pBase + tokBegin, tokLen, out double parsed) && !double.IsNaN(parsed))
                                {
                                    rowOut[col] = parsed;
                                    if (parsed < localMin) localMin = parsed;
                                    if (parsed > localMax) localMax = parsed;
                                }
                                else
                                {
                                    rowOut[col] = double.NaN;
                                }
                                col++;
                            }
                            tokBegin = sepPos + 1;
                            mask &= mask - 1;
                        }
                        // Resume scanning right from the start of the unfinished trailing token!
                        cur = tokBegin;
                    }
                }
#endif
                // Scalar tail (or space-delimited rows)
                while (cur < end && col < xSize)
                {
                    while (cur < end && pBase[cur] == sep) cur++;
                    if (cur >= end) break;
                    int tokStart = cur;
                    while (cur < end && pBase[cur] != sep) cur++;

                    if (FastTryParseDoubleUtf8(pBase + tokStart, cur - tokStart, out double parsed) && !double.IsNaN(parsed))
                    {
                        rowOut[col] = parsed;
                        if (parsed < localMin) localMin = parsed;
                        if (parsed > localMax) localMax = parsed;
                    }
                    else
                    {
                        rowOut[col] = double.NaN;
                    }
                    col++;
                    cur++;
                }

                for (; col < xSize; col++)
                {
                    rowOut[col] = double.NaN;
                }
            }

            outMin = localMin;
            outMax = localMax;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe int FindLineEnd(byte* pBase, int start, int totalBytes)
        {
            var span = new ReadOnlySpan<byte>(pBase + start, totalBytes - start);
            int nl = span.IndexOf((byte)'\n');
            return nl >= 0 ? (start + nl) : totalBytes;
        }

        /// <summary>
        /// Ultra-fast inline parser for standard integer and fixed-point ASCII tokens,
        /// with exact fallback to Utf8Parser / double.TryParse for scientific notation or edge cases.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe bool FastTryParseDoubleUtf8(byte* p, int len, out double result)
        {
            // Trim optional spaces around token (e.g. "0.1, 0.1, 0.1")
            while (len > 0 && *p == (byte)' ') { p++; len--; }
            while (len > 0 && p[len - 1] == (byte)' ') { len--; }

            if (len <= 0)
            {
                result = 0;
                return false;
            }

            int idx = 0;
            bool neg = false;
            byte first = p[0];
            if (first == (byte)'-')
            {
                neg = true;
                idx = 1;
                if (len == 1) { result = 0; return false; }
            }
            else if (first == (byte)'+')
            {
                idx = 1;
                if (len == 1) { result = 0; return false; }
            }

            ulong mantissa = 0;
            int digits = 0;
            int fracDigits = 0;
            bool seenDot = false;

            for (; idx < len; idx++)
            {
                byte ch = p[idx];
                uint d = (uint)ch - '0';
                if (d <= 9)
                {
                    mantissa = mantissa * 10 + d;
                    digits++;
                    if (seenDot) fracDigits++;
                }
                else if (ch == (byte)'.' && !seenDot)
                {
                    seenDot = true;
                }
                else
                {
                    return TryParseFallbackUtf8(new ReadOnlySpan<byte>(p, len), out result);
                }
            }

            if (digits == 0)
            {
                result = 0;
                return false;
            }

            if (digits <= 15 && fracDigits <= 15)
            {
                double val = fracDigits == 0 ? (double)mantissa : ((double)mantissa * Pow10Neg[fracDigits]);
                result = neg ? -val : val;
                return true;
            }

            return TryParseFallbackUtf8(new ReadOnlySpan<byte>(p, len), out result);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryParseFallbackUtf8(ReadOnlySpan<byte> utf8Token, out double result)
        {
#if NET8_0_OR_GREATER
            return double.TryParse(utf8Token, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out result);
#else
            if (Utf8Parser.TryParse(utf8Token, out result, out int consumed) && consumed == utf8Token.Length)
            {
                return true;
            }
            string s = Encoding.UTF8.GetString(utf8Token.ToArray());
            return double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out result);
#endif
        }

        private static bool ContainsStringUtf8(ReadOnlySpan<byte> lineSpan)
        {
            int i = 0;
            bool foundToken = false;
            unsafe
            {
                fixed (byte* p = lineSpan)
                {
                    int len = lineSpan.Length;
                    while (i < len)
                    {
                        while (i < len && (p[i] == (byte)'\t' || p[i] == (byte)',' || p[i] == (byte)' ')) i++;
                        if (i >= len) break;
                        int start = i;
                        while (i < len && p[i] != (byte)'\t' && p[i] != (byte)',' && p[i] != (byte)' ') i++;
                        if (!FastTryParseDoubleUtf8(p + start, i - start, out _))
                        {
                            return true;
                        }
                        foundToken = true;
                    }
                }
            }
            return !foundToken;
        }

        private static byte GetSplitByte(ReadOnlySpan<byte> lineSpan)
        {
            if (lineSpan.IndexOf((byte)'\t') >= 0) return (byte)'\t';
            if (lineSpan.IndexOf((byte)',') >= 0) return (byte)',';
            return (byte)' ';
        }

        private static int CountTokensUtf8(ReadOnlySpan<byte> span, byte sep)
        {
            int count = 0;
            int i = 0;
            while (i < span.Length)
            {
                while (i < span.Length && span[i] == sep) i++;
                if (i >= span.Length) break;
                count++;
                while (i < span.Length && span[i] != sep) i++;
            }
            return count;
        }

        private async Task ParseNonUtf8FallbackAsync(string filename)
        {
            Encoding encoding;
            using (var fs = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                encoding = DetectEncodingFast(fs);
            }

            string text;
            using (var sr = new StreamReader(filename, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 65536))
            {
                text = await sr.ReadToEndAsync().ConfigureAwait(false);
            }

            var headerLines = new List<string>();
            var rowRanges = new List<(int start, int length)>();
            char sep = ',';
            int xSize = 0;
            bool bodyStarted = false;

            int pos = 0;
            int totalLen = text.Length;
            while (pos < totalLen)
            {
                int nl = text.IndexOf('\n', pos);
                int nlPos = nl >= 0 ? nl : totalLen;
                int lineEnd = nlPos;
                if (lineEnd > pos && text[lineEnd - 1] == '\r') lineEnd--;
                int len = lineEnd - pos;

                if (!bodyStarted)
                {
                    string line = text.Substring(pos, len);
                    if (ContainsString(line))
                    {
                        headerLines.Add(line);
                        pos = nlPos < totalLen ? nlPos + 1 : totalLen;
                        continue;
                    }
                    bodyStarted = true;
                    sep = GetSplitChar(line)[0];
                    xSize = CountTokens(line.AsSpan(), new[] { sep });
                }

                rowRanges.Add((pos, len));
                pos = nlPos < totalLen ? nlPos + 1 : totalLen;
            }

            SetHeader(headerLines);
            if (rowRanges.Count == 0 || xSize == 0) return;

            XSize = xSize;
            YSize = rowRanges.Count;
            var pool = ArrayPool<double>.Shared;
            var rented = pool.Rent(XSize * YSize);
            char[] sepArr = new[] { sep };

            double localMin = double.PositiveInfinity;
            double localMax = double.NegativeInfinity;
            for (int r = 0; r < YSize; r++)
            {
                var (st, ln) = rowRanges[r];
                ParseTokensToRow(text.AsSpan(st, ln), sepArr, r, rented, XSize, ref localMin, ref localMax);
            }

            _rowMajorBuffer = rented;
            _rowMajorBufferIsFromPool = true;
            Min = double.IsPositiveInfinity(localMin) ? double.NaN : localMin;
            Max = double.IsNegativeInfinity(localMax) ? double.NaN : localMax;
        }

        #region Legacy / Reflection Test Compatibility Helpers

        private string[] CreateRawData(string filename)
        {
            Encoding encoding;
            using (var fs = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                encoding = DetectEncodingFast(fs);
            }

            var rawDataLines = File.ReadAllLines(filename, encoding);
            if (rawDataLines.Length > 0 && rawDataLines[rawDataLines.Length - 1] == "")
            {
                Array.Resize(ref rawDataLines, rawDataLines.Length - 1);
            }
            return rawDataLines;
        }

        private char[] GetSplitChar(string line1)
        {
            if (line1.Contains("\t")) return new[] { '\t' };
            if (line1.Contains(",")) return new[] { ',' };
            return new[] { ' ' };
        }

        private static int CountTokens(ReadOnlySpan<char> span, char[] separators)
        {
            int count = 0;
            int i = 0;
            while (i < span.Length)
            {
                while (i < span.Length && IsSeparator(span[i], separators)) i++;
                if (i >= span.Length) break;
                count++;
                while (i < span.Length && !IsSeparator(span[i], separators)) i++;
            }
            return count;
        }

        private static bool IsSeparator(char c, char[] separators)
        {
            for (int i = 0; i < separators.Length; i++) if (c == separators[i]) return true;
            return false;
        }

        private static bool TryParseToken(ReadOnlySpan<char> tokenSpan, out double parsed)
        {
#if NET8_0_OR_GREATER
            return double.TryParse(tokenSpan, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out parsed);
#else
            if (TryParseSpanDelegate != null)
            {
                return TryParseSpanDelegate(tokenSpan, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out parsed);
            }
            return double.TryParse(tokenSpan.ToString(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out parsed);
#endif
        }

        private static void ParseTokensToRow(ReadOnlySpan<char> span, char[] separators, int rowIndex, double[] buffer, int xSize, ref double localMin, ref double localMax)
        {
            int i = 0;
            int col = 0;
            while (i < span.Length && col < xSize)
            {
                while (i < span.Length && IsSeparator(span[i], separators)) i++;
                if (i >= span.Length) break;
                int start = i;
                while (i < span.Length && !IsSeparator(span[i], separators)) i++;
                var tokenSpan = span.Slice(start, i - start);
                if (TryParseToken(tokenSpan, out double parsed) && !double.IsNaN(parsed))
                {
                    buffer[rowIndex * xSize + col] = parsed;
                    if (parsed < localMin) localMin = parsed;
                    if (parsed > localMax) localMax = parsed;
                }
                else
                {
                    buffer[rowIndex * xSize + col] = double.NaN;
                }
                col++;
            }
            for (; col < xSize; col++) buffer[rowIndex * xSize + col] = double.NaN;
        }

        private string[] SplitHeader(string[] data)
        {
            var bodyDataBeginLine = SearchBodyBeginLine(data);
            if (bodyDataBeginLine == -1)
            {
                SetHeader(data.ToList());
                return Array.Empty<string>();
            }
            SetHeader(data.Take(bodyDataBeginLine - 1).ToList());
            return data.Skip(bodyDataBeginLine - 1).ToArray();
        }

        private int SearchBodyBeginLine(string[] data)
        {
            int i = 0;
            while (ContainsString(data[i]))
            {
                if (i == data.Length - 1)
                {
                    i = -1;
                    break;
                }
                i++;
            }
            return i;
        }

        private void SetHeader(List<string> headerData)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < headerData.Count; i++)
            {
                sb.AppendLine(headerData[i]);
            }
            Header = sb.ToString();
        }

        private bool ContainsString(string v)
        {
            var separators = new char[] { '\t', ',', ' ' };
            var span = v.AsSpan();
            int i = 0;
            bool foundToken = false;
            while (i < span.Length)
            {
                while (i < span.Length && IsSeparator(span[i], separators)) i++;
                if (i >= span.Length) break;
                int start = i;
                while (i < span.Length && !IsSeparator(span[i], separators)) i++;
                var token = span.Slice(start, i - start);
                if (!TryParseToken(token, out _)) return true;
                foundToken = true;
            }
            return !foundToken;
        }

        #endregion
    }
}