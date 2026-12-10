using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
#if NET8_0_OR_GREATER
using System.Numerics;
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
        private bool _disposed;

        /// <summary>
        /// Two-dimensional data array. Accessing this property allocates and copies
        /// the internal row-major buffer into `double[,]` and returns the pooled buffer.
        /// </summary>
        public double[,] Data
        {
            get
            {
                lock (_dataLock)
                {
                    if (_disposed)
                    {
                        throw new ObjectDisposedException(nameof(GridCsvParser));
                    }
                    if (_rowMajorBufferWasExtracted)
                    {
                        throw new InvalidOperationException("Row-major buffer was extracted; Data[,] is not available. Create Data before extracting the buffer or use GetRowMajorBuffer/Create copy.");
                    }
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
                    return _data;
                }
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

#pragma warning disable IDISP023 // _disposed must be marked atomically under lock even when disposing is false.
        protected virtual void Dispose(bool disposing)
        {
            lock (_dataLock)
            {
                if (_disposed) return;
                _disposed = true;
                if (disposing && _rowMajorBuffer != null && _rowMajorBufferIsFromPool)
                {
                    ArrayPool<double>.Shared.Return(_rowMajorBuffer, clearArray: false);
                    _rowMajorBuffer = null;
                    _rowMajorBufferIsFromPool = false;
                }
            }
        }
#pragma warning restore IDISP023

        public ReadOnlyMemory<double> GetRowMajorBuffer(bool createIfMissing = false)
        {
            lock (_dataLock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(GridCsvParser));
                }
                if (XSize == 0 || YSize == 0) return ReadOnlyMemory<double>.Empty;
                if (_rowMajorBuffer != null) return new ReadOnlyMemory<double>(_rowMajorBuffer, 0, XSize * YSize);
                if (!createIfMissing) return ReadOnlyMemory<double>.Empty;
                if (_data == null) return ReadOnlyMemory<double>.Empty;

                var pool = ArrayPool<double>.Shared;
                double[] buf = null;
                bool keepBuffer = false;
                try
                {
                    buf = pool.Rent(XSize * YSize);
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
                    keepBuffer = true;
                }
                finally
                {
                    if (!keepBuffer && buf != null)
                    {
                        pool.Return(buf, clearArray: false);
                    }
                }
                return new ReadOnlyMemory<double>(_rowMajorBuffer, 0, XSize * YSize);
            }
        }

        public double[] ExtractRowMajorBuffer(bool createIfMissing = false)
        {
            lock (_dataLock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(GridCsvParser));
                }
                if (XSize == 0 || YSize == 0) return Array.Empty<double>();
                if (_rowMajorBuffer == null)
                {
                    if (!createIfMissing) throw new InvalidOperationException("No row-major buffer available; call GetRowMajorBuffer(true) to create one or pass createIfMissing=true.");
                    if (_data == null) throw new InvalidOperationException("Data is not available to create a row-major buffer.");
                    var pool = ArrayPool<double>.Shared;
                    double[] buf = null;
                    bool keepBuffer = false;
                    try
                    {
                        buf = pool.Rent(XSize * YSize);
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
                        keepBuffer = true;
                    }
                    finally
                    {
                        if (!keepBuffer && buf != null)
                        {
                            pool.Return(buf, clearArray: false);
                        }
                    }
                }
                var ret = _rowMajorBuffer;
                _rowMajorBuffer = null;
                _rowMajorBufferIsFromPool = false;
                _rowMajorBufferWasExtracted = true;
                return ret;
            }
        }

        public int XSize { get; private set; }
        public int YSize { get; private set; }
        public double Max { get; private set; }
        public double Min { get; private set; }

        private GridCsvParser()
        {
        }

        public static async Task<GridCsvParser> CreateAsync(string filename)
        {
            if (filename == null)
            {
                throw new ArgumentNullException(nameof(filename));
            }
            if (string.IsNullOrWhiteSpace(filename))
            {
                throw new ArgumentException("Filename must not be empty or whitespace.", nameof(filename));
            }
            var parser = new GridCsvParser();
            await parser.ParseZMapFileAsync(filename).ConfigureAwait(false);
            return parser;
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
                if (fileLenLong > CsvParsingHelpers.MaxCsvFileBytes)
                {
                    throw new InvalidDataException($"CSV file exceeds the maximum supported size ({CsvParsingHelpers.MaxCsvFileBytes} bytes): {fileLenLong} bytes.");
                }

                Encoding encoding = CsvParsingHelpers.DetectEncodingFast(fs);

                // Fast single-read UTF-8 / ASCII direct byte path
                if (CsvParsingHelpers.IsAsciiCompatibleSingleByteOrUtf8(encoding))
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

                // Non-UTF-8 fallback reuses the open stream and the already detected encoding.
                fs.Position = 0;
                await ParseNonUtf8FallbackAsync(fs, encoding).ConfigureAwait(false);
            }
        }

        private unsafe void ParseFromUtf8Bytes(byte[] rawBytes, int totalBytes, Encoding encoding)
        {
            int pos = 0;
            if (totalBytes >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
            {
                pos = 3;
            }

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
                if (CsvParsingHelpers.ContainsStringUtf8(lineSpan))
                {
                    headerBuilder.Append(encoding.GetString(rawBytes, lineStart, lineEnd - lineStart));
                    headerBuilder.Append(Environment.NewLine);
                    pos = nlPos < totalBytes ? nlPos + 1 : totalBytes;
                    continue;
                }

                bodyStartOffset = lineStart;
                sep = CsvParsingHelpers.GetSplitByte(lineSpan);
                xSize = CsvParsingHelpers.CountTokensUtf8(lineSpan, sep);
                break;
            }

            Header = headerBuilder.ToString();

            if (bodyStartOffset < 0 || xSize == 0)
            {
                return;
            }

            int estRows = Math.Max(16, (totalBytes - bodyStartOffset) / Math.Max(1, xSize * 2) + 8);
            int[] rowStarts = ArrayPool<int>.Shared.Rent(estRows);
            try
            {
                fixed (byte* pBase = rawBytes)
                {
                    int ySize = CsvParsingHelpers.ScanLineStartsUtf8(pBase, totalBytes, bodyStartOffset, ref rowStarts);

                    if (ySize == 0) return;
                    if ((long)xSize * ySize > CsvParsingHelpers.MaxGridCells)
                    {
                        throw new InvalidDataException($"CSV grid exceeds the maximum supported cell count ({CsvParsingHelpers.MaxGridCells}): {(long)xSize * ySize} cells.");
                    }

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
                                    ParseRowRangeUtf8((byte*)bytesAddr, totalBytes, (int*)startsAddr, 0, ySize, ySize, xSize, sep, (double*)dstAddr, out double sMin, out double sMax);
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
                                        ParseRowRangeUtf8((byte*)bytesAddr, totalBytes, (int*)startsAddr, rStart, rEnd, ySize, xSize, sep, (double*)dstAddr, out double lMin, out double lMax);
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
                                ParseRowRangeUtf8(pBase, totalBytes, pRowStarts, 0, ySize, ySize, xSize, sep, dstBase, out double sMin, out double sMax);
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

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
        private static unsafe void ParseRowRangeUtf8(
            byte* pBase, int totalBytes, int* rowStarts,
            int rStart, int rEnd, int totalRows, int xSize, byte sep, double* dstBase,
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
                // Next row starts right after '\n', so this line ends at nextStart - 1.
                // Use totalRows (not the worker-local rEnd) so chunk-last rows still use the next row offset.
                int end = (r + 1 < totalRows) ? (rowStarts[r + 1] - 1) : CsvParsingHelpers.FindLineEnd(pBase, start, totalBytes);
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
                                if (CsvParsingHelpers.FastTryParseDoubleUtf8(pBase + tokStart, tokLen, out double parsed) && !double.IsNaN(parsed))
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
                                if (CsvParsingHelpers.FastTryParseDoubleUtf8(pBase + tokBegin, tokLen, out double parsed) && !double.IsNaN(parsed))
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

                    if (CsvParsingHelpers.FastTryParseDoubleUtf8(pBase + tokStart, cur - tokStart, out double parsed) && !double.IsNaN(parsed))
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

        private async Task ParseNonUtf8FallbackAsync(Stream stream, Encoding encoding)
        {
            string text;
            using (var sr = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true))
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
                    if (CsvParsingHelpers.ContainsString(line.AsSpan()))
                    {
                        headerLines.Add(line);
                        pos = nlPos < totalLen ? nlPos + 1 : totalLen;
                        continue;
                    }
                    bodyStarted = true;
                    sep = CsvParsingHelpers.GetSplitChar(line.AsSpan());
                    xSize = CsvParsingHelpers.CountTokens(line.AsSpan(), sep);
                }

                rowRanges.Add((pos, len));
                pos = nlPos < totalLen ? nlPos + 1 : totalLen;
            }

            // Exclude trailing blank-only lines, matching the UTF-8 path.
            while (rowRanges.Count > 0)
            {
                var last = rowRanges[rowRanges.Count - 1];
                if (!CsvParsingHelpers.IsBlankSpan(text.AsSpan(last.start, last.length))) break;
                rowRanges.RemoveAt(rowRanges.Count - 1);
            }

            Header = CsvParsingHelpers.BuildHeaderString(headerLines);
            if (rowRanges.Count == 0 || xSize == 0) return;
            if ((long)xSize * rowRanges.Count > CsvParsingHelpers.MaxGridCells)
            {
                throw new InvalidDataException($"CSV grid exceeds the maximum supported cell count ({CsvParsingHelpers.MaxGridCells}): {(long)xSize * rowRanges.Count} cells.");
            }

            XSize = xSize;
            YSize = rowRanges.Count;
            var pool = ArrayPool<double>.Shared;
            double[] rented = null;
            bool keepBuffer = false;
            try
            {
                rented = pool.Rent(XSize * YSize);
                double localMin = double.PositiveInfinity;
                double localMax = double.NegativeInfinity;
                for (int r = 0; r < YSize; r++)
                {
                    var (st, ln) = rowRanges[r];
                    ParseTokensToRow(text.AsSpan(st, ln), sep, r, rented, XSize, ref localMin, ref localMax);
                }

                _rowMajorBuffer = rented;
                _rowMajorBufferIsFromPool = true;
                keepBuffer = true;
                Min = double.IsPositiveInfinity(localMin) ? double.NaN : localMin;
                Max = double.IsNegativeInfinity(localMax) ? double.NaN : localMax;
            }
            finally
            {
                if (!keepBuffer && rented != null)
                {
                    pool.Return(rented, clearArray: false);
                }
            }
        }

        private static void ParseTokensToRow(ReadOnlySpan<char> span, char separator, int rowIndex, double[] buffer, int xSize, ref double localMin, ref double localMax)
        {
            int i = 0;
            int col = 0;
            while (i < span.Length && col < xSize)
            {
                while (i < span.Length && span[i] == separator) i++;
                if (i >= span.Length) break;
                int start = i;
                while (i < span.Length && span[i] != separator) i++;
                var tokenSpan = span.Slice(start, i - start);
                if (CsvParsingHelpers.TryParseToken(tokenSpan, out double parsed) && !double.IsNaN(parsed))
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
    }
}