using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

namespace CodeD
{
    public class XyzCsvParser : IDisposable
    {
        public string Header { get; private set; }
        private double[,] _data;
        private readonly object _dataLock = new object();
        private double[] _rowMajorBuffer;
        private bool _rowMajorBufferIsFromPool;
        private bool _rowMajorBufferWasExtracted;

        public double[,] Data
        {
            get
            {
                lock (_dataLock)
                {
                    if (_disposed)
                    {
                        throw new ObjectDisposedException(nameof(XyzCsvParser));
                    }
                    if (!_loadingSuccess) return null;
                    if (_rowMajorBufferWasExtracted)
                    {
                        throw new InvalidOperationException("Row-major buffer was extracted; Data[,] is not available. Create Data before extracting or use GetRowMajorBuffer/ExtractRowMajorBuffer.");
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

        public int XSize { get; private set; }
        public int YSize { get; private set; }
        public double Max { get; private set; }
        public double Min { get; private set; }

        private bool _loadingSuccess;
        private bool _disposed;

        private XyzCsvParser()
        {
        }

        public ReadOnlyMemory<double> GetRowMajorBuffer(bool createIfMissing = false)
        {
            lock (_dataLock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(XyzCsvParser));
                }
                if (!_loadingSuccess) return ReadOnlyMemory<double>.Empty;
                if (XSize == 0 || YSize == 0) return ReadOnlyMemory<double>.Empty;
                if (_rowMajorBuffer != null) return new ReadOnlyMemory<double>(_rowMajorBuffer, 0, (int)((long)XSize * YSize));
                if (!createIfMissing) return ReadOnlyMemory<double>.Empty;
                if (_data == null) return ReadOnlyMemory<double>.Empty;

                var pool = ArrayPool<double>.Shared;
                double[] buf = null;
                bool keepBuffer = false;
                try
                {
                    buf = pool.Rent((int)((long)XSize * YSize));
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
                return new ReadOnlyMemory<double>(_rowMajorBuffer, 0, (int)((long)XSize * YSize));
            }
        }

        public double[] ExtractRowMajorBuffer(bool createIfMissing = false)
        {
            lock (_dataLock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(XyzCsvParser));
                }
                if (!_loadingSuccess) throw new InvalidOperationException("Data failed to load; no buffer available.");
                if (XSize == 0 || YSize == 0) return Array.Empty<double>();
                if (_rowMajorBuffer == null)
                {
                    if (!createIfMissing) throw new InvalidOperationException("No row-major buffer available; call GetRowMajorBuffer(true) or ExtractRowMajorBuffer(true) to create one.");
                    if (_data == null) throw new InvalidOperationException("Data is not available to create a row-major buffer.");
                    var pool = ArrayPool<double>.Shared;
                    double[] buf = null;
                    bool keepBuffer = false;
                    try
                    {
                        buf = pool.Rent((int)((long)XSize * YSize));
                        int w = XSize;
                        int h = YSize;
                        for (int col = 0; col < w; col++)
                        {
                            for (int row = 0; row < h; row++) buf[row * w + col] = _data[col, row];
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

        public static async Task<XyzCsvParser> CreateAsync(string filePath, int zColNum)
        {
            if (filePath == null)
            {
                throw new ArgumentNullException(nameof(filePath));
            }
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path must not be empty or whitespace.", nameof(filePath));
            }
            var parser = new XyzCsvParser();
            await parser.ParseXyzFileAsync(filePath, zColNum).ConfigureAwait(false);
            return parser;
        }

        private struct AxisStats
        {
            public double Min1;
            public double Min2;
            public double Max;

            public static AxisStats CreateEmpty() => new AxisStats
            {
                Min1 = double.PositiveInfinity,
                Min2 = double.PositiveInfinity,
                Max = double.NegativeInfinity
            };

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Add(double v)
            {
                if (double.IsNaN(v)) return;
                if (v < Min1)
                {
                    Min2 = Min1;
                    Min1 = v;
                }
                else if (v > Min1 && v < Min2)
                {
                    Min2 = v;
                }
                if (v > Max)
                {
                    Max = v;
                }
            }

            public void Merge(in AxisStats other)
            {
                if (other.Min1 < double.PositiveInfinity) Add(other.Min1);
                if (other.Min2 < double.PositiveInfinity) Add(other.Min2);
                if (other.Max > double.NegativeInfinity) Add(other.Max);
            }
        }

        private async Task ParseXyzFileAsync(string filePath, int zColNum)
        {
            if (zColNum < 1)
            {
                Header = string.Empty;
                _loadingSuccess = false;
                return;
            }

            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 65536, useAsync: true))
            {
                long fileLenLong = fs.Length;
                if (fileLenLong == 0)
                {
                    Header = string.Empty;
                    _loadingSuccess = false;
                    return;
                }
                if (fileLenLong > CsvParsingHelpers.MaxCsvFileBytes)
                {
                    throw new InvalidDataException($"CSV file exceeds the maximum supported size ({CsvParsingHelpers.MaxCsvFileBytes} bytes): {fileLenLong} bytes.");
                }

                Encoding encoding = CsvParsingHelpers.DetectEncodingFast(fs);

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

                        ParseFromUtf8Bytes(rawBytes, totalRead, zColNum, encoding);
                        return;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rawBytes);
                    }
                }

                // Non-UTF-8 fallback reuses the open stream and the already detected encoding.
                fs.Position = 0;
                await ParseNonUtf8FallbackAsync(fs, encoding, zColNum).ConfigureAwait(false);
            }
        }

        private unsafe void ParseFromUtf8Bytes(byte[] rawBytes, int totalBytes, int zColNum, Encoding encoding)
        {
            int pos = 0;
            if (totalBytes >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
            {
                pos = 3;
            }

            var headerBuilder = new StringBuilder();
            byte sep = (byte)',';
            int bodyStartOffset = -1;
            int maxZColNum = 0;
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
                maxZColNum = CsvParsingHelpers.CountTokensUtf8(lineSpan, sep);
                break;
            }

            Header = headerBuilder.ToString();

            if (bodyStartOffset < 0 || maxZColNum < zColNum)
            {
                _loadingSuccess = false;
                return;
            }

            // Count rows only. A full line-start index is a ~1 MiB int[] and the sole buffer of
            // that ArrayPool bucket, so the next await continuation allocates it again.
            fixed (byte* pBase = rawBytes)
            {
                int lineCount = CountDataLinesUtf8(pBase, totalBytes, bodyStartOffset);

                if (lineCount == 0)
                {
                    _loadingSuccess = false;
                    return;
                }

                var dblPool = ArrayPool<double>.Shared;
                double[] xArr = dblPool.Rent(lineCount);
                double[] yArr = dblPool.Rent(lineCount);
                double[] zArr = dblPool.Rent(lineCount);

                try
                {
                    AxisStats globalX = AxisStats.CreateEmpty();
                    AxisStats globalY = AxisStats.CreateEmpty();
                    double globalZMin = double.PositiveInfinity;
                    double globalZMax = double.NegativeInfinity;
                    int zColIndex = zColNum - 1;

                    fixed (double* px = xArr)
                    fixed (double* py = yArr)
                    fixed (double* pz = zArr)
                    {
                        nint bytesAddr = (nint)pBase;
                        nint xAddr = (nint)px;
                        nint yAddr = (nint)py;
                        nint zAddr = (nint)pz;

                        if (lineCount >= 4096)
                        {
                            int workerCount = Math.Min(Environment.ProcessorCount, Math.Max(1, lineCount / 2048));
                            var workerX = new AxisStats[workerCount];
                            var workerY = new AxisStats[workerCount];
                            var workerZMin = new double[workerCount];
                            var workerZMax = new double[workerCount];
                            int linesPerWorker = (lineCount + workerCount - 1) / workerCount;
                            int* workerStarts = stackalloc int[workerCount];
                            FillWorkerLineStarts(pBase, totalBytes, bodyStartOffset, linesPerWorker, workerCount, workerStarts);
                            nint startsAddr = (nint)workerStarts;

                            Parallel.For(0, workerCount, w =>
                            {
                                int r0 = w * linesPerWorker;
                                int r1 = Math.Min(r0 + linesPerWorker, lineCount);
                                if (r0 >= r1)
                                {
                                    workerX[w] = AxisStats.CreateEmpty();
                                    workerY[w] = AxisStats.CreateEmpty();
                                    workerZMin[w] = double.PositiveInfinity;
                                    workerZMax[w] = double.NegativeInfinity;
                                    return;
                                }
                                ParseXyzByteRangeUtf8(
                                    (byte*)bytesAddr, totalBytes, ((int*)startsAddr)[w], r1 - r0, r0,
                                    sep, zColIndex,
                                    (double*)xAddr, (double*)yAddr, (double*)zAddr,
                                    out AxisStats lx, out AxisStats ly, out double lzMin, out double lzMax);
                                workerX[w] = lx;
                                workerY[w] = ly;
                                workerZMin[w] = lzMin;
                                workerZMax[w] = lzMax;
                            });

                            for (int w = 0; w < workerCount; w++)
                            {
                                globalX.Merge(in workerX[w]);
                                globalY.Merge(in workerY[w]);
                                if (workerZMin[w] < globalZMin) globalZMin = workerZMin[w];
                                if (workerZMax[w] > globalZMax) globalZMax = workerZMax[w];
                            }
                        }
                        else
                        {
                            ParseXyzByteRangeUtf8(
                                pBase, totalBytes, bodyStartOffset, lineCount, 0,
                                sep, zColIndex,
                                px, py, pz,
                                out globalX, out globalY, out globalZMin, out globalZMax);
                        }

                        BuildRowMajorGridFromPoints(px, py, pz, lineCount, in globalX, in globalY, globalZMin, globalZMax);
                    }
                }
                finally
                {
                    dblPool.Return(xArr, clearArray: false);
                    dblPool.Return(yArr, clearArray: false);
                    dblPool.Return(zArr, clearArray: false);
                }
            }
        }

        private unsafe void BuildRowMajorGridFromPoints(
            double* px, double* py, double* pz, int count,
            in AxisStats xStats, in AxisStats yStats, double zMin, double zMax)
        {
            // No valid X/Y point: empty stats keep the +Inf/-Inf sentinels (or Min1 > Max).
            if (double.IsInfinity(xStats.Min1) || double.IsNaN(xStats.Min1) ||
                double.IsInfinity(xStats.Max) || double.IsNaN(xStats.Max) ||
                double.IsInfinity(yStats.Min1) || double.IsNaN(yStats.Min1) ||
                double.IsInfinity(yStats.Max) || double.IsNaN(yStats.Max) ||
                xStats.Min1 > xStats.Max || yStats.Min1 > yStats.Max)
            {
                _loadingSuccess = false;
                Min = double.NaN;
                Max = double.NaN;
                return;
            }

            double xDelta = (xStats.Min2 < double.PositiveInfinity) ? (xStats.Min2 - xStats.Min1) : 1.0;
            double yDelta = (yStats.Min2 < double.PositiveInfinity) ? (yStats.Min2 - yStats.Min1) : 1.0;
            if (xDelta <= 0.0) xDelta = 1.0;
            if (yDelta <= 0.0) yDelta = 1.0;

            double invXDelta = 1.0 / xDelta;
            double invYDelta = 1.0 / yDelta;
            double xMin = xStats.Min1;
            double yMin = yStats.Min1;

            // Add tiny epsilon (1e-9) before truncation to guard against IEEE754 rounding like 2.9999999999999996
            double rawXSize = Math.Floor((xStats.Max - xMin) * invXDelta + 1e-9) + 1.0;
            double rawYSize = Math.Floor((yStats.Max - yMin) * invYDelta + 1e-9) + 1.0;

            if (rawXSize < 1.0 || rawYSize < 1.0 ||
                double.IsInfinity(rawXSize) || double.IsNaN(rawXSize) ||
                double.IsInfinity(rawYSize) || double.IsNaN(rawYSize) ||
                rawXSize > CsvParsingHelpers.MaxGridCells || rawYSize > CsvParsingHelpers.MaxGridCells)
            {
                throw new InvalidDataException($"CSV grid exceeds the maximum supported cell count ({CsvParsingHelpers.MaxGridCells}): {rawXSize} x {rawYSize} cells.");
            }

            int xSize = (int)rawXSize;
            int ySize = (int)rawYSize;
            if ((long)xSize * ySize > CsvParsingHelpers.MaxGridCells)
            {
                throw new InvalidDataException($"CSV grid exceeds the maximum supported cell count ({CsvParsingHelpers.MaxGridCells}): {(long)xSize * ySize} cells.");
            }

            XSize = xSize;
            YSize = ySize;
            int totalCells = (int)((long)xSize * ySize);

            var pool = ArrayPool<double>.Shared;
            double[] gridBuf = pool.Rent(totalCells);
            bool keep = false;

            try
            {
                // Initialize grid to NaN for missing scatter coordinates
                gridBuf.AsSpan(0, totalCells).Fill(double.NaN);

                fixed (double* dstBase = gridBuf)
                {
                    if (count >= 16384)
                    {
                        nint pxAddr = (nint)px;
                        nint pyAddr = (nint)py;
                        nint pzAddr = (nint)pz;
                        nint dstAddr = (nint)dstBase;

                        int workerCount = Math.Min(Environment.ProcessorCount, Math.Max(1, count / 8192));
                        int perWorker = (count + workerCount - 1) / workerCount;

                        Parallel.For(0, workerCount, w =>
                        {
                            int i0 = w * perWorker;
                            int i1 = Math.Min(i0 + perWorker, count);
                            double* lx = (double*)pxAddr;
                            double* ly = (double*)pyAddr;
                            double* lz = (double*)pzAddr;
                            double* dst = (double*)dstAddr;

                            for (int i = i0; i < i1; i++)
                            {
                                double xv = lx[i];
                                double yv = ly[i];
                                if (double.IsNaN(xv) || double.IsNaN(yv)) continue;
                                int xPos = (int)((xv - xMin) * invXDelta + 1e-9);
                                int yPos = (int)((yv - yMin) * invYDelta + 1e-9);
                                if ((uint)xPos < (uint)xSize && (uint)yPos < (uint)ySize)
                                {
                                    dst[(long)yPos * xSize + xPos] = lz[i];
                                }
                            }
                        });
                    }
                    else
                    {
                        for (int i = 0; i < count; i++)
                        {
                            double xv = px[i];
                            double yv = py[i];
                            if (double.IsNaN(xv) || double.IsNaN(yv)) continue;
                            int xPos = (int)((xv - xMin) * invXDelta + 1e-9);
                            int yPos = (int)((yv - yMin) * invYDelta + 1e-9);
                            if ((uint)xPos < (uint)xSize && (uint)yPos < (uint)ySize)
                            {
                                dstBase[(long)yPos * xSize + xPos] = pz[i];
                            }
                        }
                    }
                }

                _rowMajorBuffer = gridBuf;
                _rowMajorBufferIsFromPool = true;
                _loadingSuccess = true;
                Min = double.IsPositiveInfinity(zMin) ? double.NaN : zMin;
                Max = double.IsNegativeInfinity(zMax) ? double.NaN : zMax;
                keep = true;
            }
            finally
            {
                if (!keep)
                {
                    pool.Return(gridBuf, clearArray: false);
                }
            }
        }

        /// <summary>
        /// Same row count as <see cref="CsvParsingHelpers.ScanLineStartsUtf8"/> after trailing
        /// lines that contain only CR, LF, space, or tab are dropped.
        /// </summary>
        private static unsafe int CountDataLinesUtf8(byte* pBase, int totalBytes, int bodyStart)
        {
            if (bodyStart < 0 || bodyStart >= totalBytes) return 0;

            int lastContent = -1;
            for (int i = bodyStart; i < totalBytes; i++)
            {
                byte c = pBase[i];
                if (c != (byte)'\r' && c != (byte)'\n' && c != (byte)' ' && c != (byte)'\t')
                    lastContent = i;
            }
            if (lastContent < 0) return 0;

            int contentLineStart = bodyStart;
            for (int i = lastContent; i > bodyStart; i--)
            {
                if (pBase[i - 1] == (byte)'\n')
                {
                    contentLineStart = i;
                    break;
                }
            }

            // bodyStart is line 0. Each '\n' whose next byte is still inside the file begins another line.
            // Lines that start after the last non-blank line are the trailing blanks ScanLineStartsUtf8 trims.
            int count = 1;
            ReadOnlySpan<byte> span = new ReadOnlySpan<byte>(pBase, totalBytes);
            int idx = bodyStart;
            while (idx < contentLineStart)
            {
                int rel = span.Slice(idx, contentLineStart - idx).IndexOf((byte)'\n');
                if (rel < 0) break;
                int nl = idx + rel;
                if (nl + 1 < totalBytes) count++;
                idx = nl + 1;
            }
            return count;
        }

        private static unsafe void FillWorkerLineStarts(
            byte* pBase, int totalBytes, int bodyStart, int linesPerWorker, int workerCount, int* starts)
        {
            for (int w = 0; w < workerCount; w++) starts[w] = totalBytes;
            if (workerCount <= 0) return;
            starts[0] = bodyStart;
            if (workerCount == 1 || linesPerWorker <= 0) return;

            ReadOnlySpan<byte> span = new ReadOnlySpan<byte>(pBase, totalBytes);
            int nextWorker = 1;
            long nextLine = linesPerWorker;
            int line = 0;
            int idx = bodyStart;
            while (idx < totalBytes && nextWorker < workerCount)
            {
                int rel = span.Slice(idx).IndexOf((byte)'\n');
                if (rel < 0) break;
                int nl = idx + rel;
                if (nl + 1 >= totalBytes) break;
                line++;
                idx = nl + 1;
                if (line == nextLine)
                {
                    starts[nextWorker++] = idx;
                    nextLine += linesPerWorker;
                }
            }
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
        private static unsafe void ParseXyzByteRangeUtf8(
            byte* pBase, int totalBytes, int byteStart, int lineCount, int rStart,
            byte sep, int zColIndex,
            double* px, double* py, double* pz,
            out AxisStats outX, out AxisStats outY, out double outZMin, out double outZMax)
        {
            AxisStats lx = AxisStats.CreateEmpty();
            AxisStats ly = AxisStats.CreateEmpty();
            double lzMin = double.PositiveInfinity;
            double lzMax = double.NegativeInfinity;
            int maxNeededCol = zColIndex > 1 ? zColIndex : 1;

            int r = rStart;
            int cur = byteStart;
            for (int n = 0; n < lineCount; n++, r++)
            {
                int start = cur;
                // FindLineEnd returns the '\n' index, or totalBytes when the row has no newline.
                // That matches the old lineStarts[r + 1] - 1 end for every row that is not past EOF.
                int end = CsvParsingHelpers.FindLineEnd(pBase, start, totalBytes);
                int next = end < totalBytes ? end + 1 : totalBytes;
                if (end > start && pBase[end - 1] == (byte)'\r') end--;

                double xv = double.NaN;
                double yv = double.NaN;
                double zv = double.NaN;

                int tok = start;
                int col = 0;
                // Stop scanning the line immediately once X (0), Y (1), and Z (zColIndex) have been extracted!
                while (tok < end && col <= maxNeededCol)
                {
                    while (tok < end && pBase[tok] == sep) tok++;
                    if (tok >= end) break;
                    int tokStart = tok;
                    while (tok < end && pBase[tok] != sep) tok++;
                    int tokLen = tok - tokStart;

                    if (col == 0)
                    {
                        if (CsvParsingHelpers.FastTryParseDoubleUtf8(pBase + tokStart, tokLen, out xv))
                        {
                            lx.Add(xv);
                        }
                        if (zColIndex == 0) zv = xv;
                    }
                    else if (col == 1)
                    {
                        if (CsvParsingHelpers.FastTryParseDoubleUtf8(pBase + tokStart, tokLen, out yv))
                        {
                            ly.Add(yv);
                        }
                        if (zColIndex == 1) zv = yv;
                    }
                    else if (col == zColIndex)
                    {
                        CsvParsingHelpers.FastTryParseDoubleUtf8(pBase + tokStart, tokLen, out zv);
                    }

                    col++;
                    tok++;
                }

                px[r] = xv;
                py[r] = yv;
                pz[r] = zv;
                cur = next;

                if (!double.IsNaN(zv))
                {
                    if (zv < lzMin) lzMin = zv;
                    if (zv > lzMax) lzMax = zv;
                }
            }

            outX = lx;
            outY = ly;
            outZMin = lzMin;
            outZMax = lzMax;
        }

        private async Task ParseNonUtf8FallbackAsync(Stream stream, Encoding encoding, int zColNum)
        {
            string text;
            using (var sr = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true))
            {
                text = await sr.ReadToEndAsync().ConfigureAwait(false);
            }

            var headerLines = new List<string>();
            var lineSpans = new List<(int start, int length)>();
            char splitter = ',';
            int maxZColNum = 0;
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
                    ReadOnlySpan<char> span = text.AsSpan(pos, len);
                    if (CsvParsingHelpers.ContainsString(span))
                    {
                        headerLines.Add(text.Substring(pos, len));
                        pos = nlPos < totalLen ? nlPos + 1 : totalLen;
                        continue;
                    }
                    bodyStarted = true;
                    splitter = CsvParsingHelpers.GetSplitChar(span);
                    maxZColNum = CsvParsingHelpers.CountTokens(span, splitter);
                    if (maxZColNum < zColNum)
                    {
                        Header = CsvParsingHelpers.BuildHeaderString(headerLines);
                        _loadingSuccess = false;
                        return;
                    }
                }

                if (len > 0)
                {
                    lineSpans.Add((pos, len));
                }
                pos = nlPos < totalLen ? nlPos + 1 : totalLen;
            }

            // Exclude trailing blank-only lines, matching the UTF-8 path.
            while (lineSpans.Count > 0)
            {
                var last = lineSpans[lineSpans.Count - 1];
                if (!CsvParsingHelpers.IsBlankSpan(text.AsSpan(last.start, last.length))) break;
                lineSpans.RemoveAt(lineSpans.Count - 1);
            }

            Header = CsvParsingHelpers.BuildHeaderString(headerLines);
            int count = lineSpans.Count;
            if (count == 0)
            {
                _loadingSuccess = false;
                return;
            }

            var pool = ArrayPool<double>.Shared;
            double[] xArr = pool.Rent(count);
            double[] yArr = pool.Rent(count);
            double[] zArr = pool.Rent(count);
            try
            {
                AxisStats xStats = AxisStats.CreateEmpty();
                AxisStats yStats = AxisStats.CreateEmpty();
                double zMin = double.PositiveInfinity;
                double zMax = double.NegativeInfinity;

                for (int i = 0; i < count; i++)
                {
                    var (st, ln) = lineSpans[i];
                    ParseLineToXYZ(text.AsSpan(st, ln), splitter, zColNum, out double xv, out double yv, out double zv);
                    xArr[i] = xv;
                    yArr[i] = yv;
                    zArr[i] = zv;
                    xStats.Add(xv);
                    yStats.Add(yv);
                    if (!double.IsNaN(zv))
                    {
                        if (zv < zMin) zMin = zv;
                        if (zv > zMax) zMax = zv;
                    }
                }

                unsafe
                {
                    fixed (double* px = xArr)
                    fixed (double* py = yArr)
                    fixed (double* pz = zArr)
                    {
                        BuildRowMajorGridFromPoints(px, py, pz, count, in xStats, in yStats, zMin, zMax);
                    }
                }
            }
            finally
            {
                pool.Return(xArr, clearArray: false);
                pool.Return(yArr, clearArray: false);
                pool.Return(zArr, clearArray: false);
            }
        }

        private static void ParseLineToXYZ(ReadOnlySpan<char> span, char separator, int zColNum, out double x, out double y, out double z)
        {
            x = double.NaN; y = double.NaN; z = double.NaN;
            int i = 0; int col = 0;
            int maxNeeded = Math.Max(1, zColNum - 1);
            while (i < span.Length && col <= maxNeeded)
            {
                while (i < span.Length && span[i] == separator) i++;
                if (i >= span.Length) break;
                int start = i;
                while (i < span.Length && span[i] != separator) i++;
                var token = span.Slice(start, i - start);
                if (col == 0) CsvParsingHelpers.TryParseToken(token, out x);
                else if (col == 1) CsvParsingHelpers.TryParseToken(token, out y);
                if (col == zColNum - 1) CsvParsingHelpers.TryParseToken(token, out z);
                col++;
            }
        }

    }
}