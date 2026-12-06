using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
    public class XyzCsvParser : IDisposable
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

        public double[,] Data
        {
            get
            {
                if (!_LoadingSuccess) return null;
                if (_rowMajorBufferWasExtracted)
                {
                    throw new InvalidOperationException("Row-major buffer was extracted; Data[,] is not available. Create Data before extracting or use GetRowMajorBuffer/ExtractRowMajorBuffer.");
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

        public int XSize { get; private set; }
        public int YSize { get; private set; }
        public double Max { get; private set; }
        public double Min { get; private set; }

        private int _MaxZColNum;
        private bool _LoadingSuccess;
        private bool _disposed;

        private XyzCsvParser()
        {
        }

        public ReadOnlyMemory<double> GetRowMajorBuffer(bool createIfMissing = false)
        {
            if (!_LoadingSuccess) return ReadOnlyMemory<double>.Empty;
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
            if (!_LoadingSuccess) throw new InvalidOperationException("Data failed to load; no buffer available.");
            if (_rowMajorBuffer == null)
            {
                if (!createIfMissing) throw new InvalidOperationException("No row-major buffer available; call GetRowMajorBuffer(true) or ExtractRowMajorBuffer(true) to create one.");
                if (_data == null) throw new InvalidOperationException("Data is not available to create a row-major buffer.");
                var pool = ArrayPool<double>.Shared;
                var buf = pool.Rent(XSize * YSize);
                int w = XSize;
                int h = YSize;
                for (int col = 0; col < w; col++)
                {
                    for (int row = 0; row < h; row++) buf[row * w + col] = _data[col, row];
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

        ~XyzCsvParser()
        {
            Dispose(false);
        }

        private delegate bool SpanTryParseDelegate(ReadOnlySpan<char> span, NumberStyles style, IFormatProvider provider, out double result);
        private static readonly SpanTryParseDelegate TryParseSpanDelegate;

        static XyzCsvParser()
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

        public static async Task<XyzCsvParser> CreateAsync(string filePath, int zColNum)
        {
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

        private static Encoding DetectEncodingFast(Stream stream)
        {
            long origPos = stream.Position;
            int sampleSize = (int)Math.Min(65536L, stream.Length - origPos);
            if (sampleSize <= 0) return Encoding.UTF8;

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
            return cp == 65001 || cp == 20127;
        }

        private async Task ParseXyzFileAsync(string filePath, int zColNum)
        {
            if (zColNum < 1)
            {
                Header = string.Empty;
                _LoadingSuccess = false;
                return;
            }

            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 65536, useAsync: true))
            {
                long fileLenLong = fs.Length;
                if (fileLenLong == 0)
                {
                    Header = string.Empty;
                    _LoadingSuccess = false;
                    return;
                }

                Encoding encoding = DetectEncodingFast(fs);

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

                        ParseFromUtf8Bytes(rawBytes, totalRead, zColNum, encoding);
                        return;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rawBytes);
                    }
                }
            }

            await ParseNonUtf8FallbackAsync(filePath, zColNum).ConfigureAwait(false);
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
                _MaxZColNum = CountTokensUtf8(lineSpan, sep);
                break;
            }

            Header = headerBuilder.ToString();

            if (bodyStartOffset < 0 || _MaxZColNum < zColNum)
            {
                _LoadingSuccess = false;
                return;
            }

            // Build line start offsets using AVX2 '\n' scan
            int estLines = Math.Max(64, (totalBytes - bodyStartOffset) / 10 + 16);
            int[] lineStarts = ArrayPool<int>.Shared.Rent(estLines);
            int lineCount = 0;

            try
            {
                fixed (byte* pBase = rawBytes)
                {
                    lineStarts[lineCount++] = bodyStartOffset;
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
                                    if (lineCount == lineStarts.Length) GrowIntBuffer(ref lineStarts);
                                    lineStarts[lineCount++] = nextStart;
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
                            if (lineCount == lineStarts.Length) GrowIntBuffer(ref lineStarts);
                            lineStarts[lineCount++] = idx + 1;
                        }
                    }

                    // Trim trailing blank lines at EOF
                    while (lineCount > 0)
                    {
                        int st = lineStarts[lineCount - 1];
                        int ed = totalBytes;
                        while (st < ed && (pBase[st] == (byte)'\r' || pBase[st] == (byte)'\n' || pBase[st] == (byte)' ' || pBase[st] == (byte)'\t')) st++;
                        if (st < ed) break;
                        lineCount--;
                    }

                    if (lineCount == 0)
                    {
                        _LoadingSuccess = false;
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

                        fixed (int* pStarts = lineStarts)
                        fixed (double* px = xArr)
                        fixed (double* py = yArr)
                        fixed (double* pz = zArr)
                        {
                            nint bytesAddr = (nint)pBase;
                            nint startsAddr = (nint)pStarts;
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
                                    ParseXyzRangeUtf8(
                                        (byte*)bytesAddr, totalBytes, (int*)startsAddr, lineCount,
                                        r0, r1, sep, zColIndex,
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
                                ParseXyzRangeUtf8(
                                    pBase, totalBytes, pStarts, lineCount,
                                    0, lineCount, sep, zColIndex,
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
            finally
            {
                ArrayPool<int>.Shared.Return(lineStarts);
            }
        }

        private unsafe void BuildRowMajorGridFromPoints(
            double* px, double* py, double* pz, int count,
            in AxisStats xStats, in AxisStats yStats, double zMin, double zMax)
        {
            double xDelta = (xStats.Min2 < double.PositiveInfinity) ? (xStats.Min2 - xStats.Min1) : 1.0;
            double yDelta = (yStats.Min2 < double.PositiveInfinity) ? (yStats.Min2 - yStats.Min1) : 1.0;
            if (xDelta <= 0.0) xDelta = 1.0;
            if (yDelta <= 0.0) yDelta = 1.0;

            double invXDelta = 1.0 / xDelta;
            double invYDelta = 1.0 / yDelta;
            double xMin = xStats.Min1;
            double yMin = yStats.Min1;

            // Add tiny epsilon (1e-9) before int truncation to guard against IEEE754 rounding like 2.9999999999999996
            int xSize = (int)((xStats.Max - xMin) * invXDelta + 1e-9) + 1;
            int ySize = (int)((yStats.Max - yMin) * invYDelta + 1e-9) + 1;

            XSize = xSize;
            YSize = ySize;
            int totalCells = xSize * ySize;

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
                _LoadingSuccess = true;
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

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
        private static unsafe void ParseXyzRangeUtf8(
            byte* pBase, int totalBytes, int* lineStarts, int totalLines,
            int rStart, int rEnd, byte sep, int zColIndex,
            double* px, double* py, double* pz,
            out AxisStats outX, out AxisStats outY, out double outZMin, out double outZMax)
        {
            AxisStats lx = AxisStats.CreateEmpty();
            AxisStats ly = AxisStats.CreateEmpty();
            double lzMin = double.PositiveInfinity;
            double lzMax = double.NegativeInfinity;
            int maxNeededCol = zColIndex > 1 ? zColIndex : 1;

            for (int r = rStart; r < rEnd; r++)
            {
                int start = lineStarts[r];
                int end = (r + 1 < totalLines) ? (lineStarts[r + 1] - 1) : totalBytes;
                if (end > start && pBase[end - 1] == (byte)'\n') end--;
                if (end > start && pBase[end - 1] == (byte)'\r') end--;

                double xv = double.NaN;
                double yv = double.NaN;
                double zv = double.NaN;

                int cur = start;
                int col = 0;
                // Stop scanning the line immediately once X (0), Y (1), and Z (zColIndex) have been extracted!
                while (cur < end && col <= maxNeededCol)
                {
                    while (cur < end && pBase[cur] == sep) cur++;
                    if (cur >= end) break;
                    int tokStart = cur;
                    while (cur < end && pBase[cur] != sep) cur++;
                    int tokLen = cur - tokStart;

                    if (col == 0)
                    {
                        if (FastTryParseDoubleUtf8(pBase + tokStart, tokLen, out xv))
                        {
                            lx.Add(xv);
                        }
                        if (zColIndex == 0) zv = xv;
                    }
                    else if (col == 1)
                    {
                        if (FastTryParseDoubleUtf8(pBase + tokStart, tokLen, out yv))
                        {
                            ly.Add(yv);
                        }
                        if (zColIndex == 1) zv = yv;
                    }
                    else if (col == zColIndex)
                    {
                        FastTryParseDoubleUtf8(pBase + tokStart, tokLen, out zv);
                    }

                    col++;
                    cur++;
                }

                px[r] = xv;
                py[r] = yv;
                pz[r] = zv;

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

        private static void GrowIntBuffer(ref int[] buffer)
        {
            int[] next = ArrayPool<int>.Shared.Rent(buffer.Length * 2);
            Buffer.BlockCopy(buffer, 0, next, 0, buffer.Length * sizeof(int));
            ArrayPool<int>.Shared.Return(buffer);
            buffer = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe bool FastTryParseDoubleUtf8(byte* p, int len, out double result)
        {
            while (len > 0 && *p == (byte)' ') { p++; len--; }
            while (len > 0 && p[len - 1] == (byte)' ') { len--; }

            if (len <= 0)
            {
                result = double.NaN;
                return false;
            }

            int idx = 0;
            bool neg = false;
            byte first = p[0];
            if (first == (byte)'-')
            {
                neg = true;
                idx = 1;
                if (len == 1) { result = double.NaN; return false; }
            }
            else if (first == (byte)'+')
            {
                idx = 1;
                if (len == 1) { result = double.NaN; return false; }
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
                result = double.NaN;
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
            if (double.TryParse(utf8Token, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out result))
            {
                return true;
            }
            result = double.NaN;
            return false;
#else
            if (Utf8Parser.TryParse(utf8Token, out result, out int consumed) && consumed == utf8Token.Length)
            {
                return true;
            }
            string s = Encoding.UTF8.GetString(utf8Token.ToArray());
            if (double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out result))
            {
                return true;
            }
            result = double.NaN;
            return false;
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

private async Task ParseNonUtf8FallbackAsync(string filePath, int zColNum)
        {
            Encoding encoding;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                encoding = DetectEncodingFast(fs);
            }

            string text;
            using (var sr = new StreamReader(filePath, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 65536))
            {
                text = await sr.ReadToEndAsync().ConfigureAwait(false);
            }

            var headerLines = new List<string>();
            var lineSpans = new List<(int start, int length)>();
            char[] splitter = null;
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
                    if (ContainsString(span))
                    {
                        headerLines.Add(text.Substring(pos, len));
                        pos = nlPos < totalLen ? nlPos + 1 : totalLen;
                        continue;
                    }
                    bodyStarted = true;
                    string firstLine = text.Substring(pos, len);
                    splitter = GetSplitChar(firstLine);
                    _MaxZColNum = CountTokens(span, splitter);
                    if (_MaxZColNum < zColNum)
                    {
                        SetHeader(headerLines);
                        _LoadingSuccess = false;
                        return;
                    }
                }

                if (len > 0)
                {
                    lineSpans.Add((pos, len));
                }
                pos = nlPos < totalLen ? nlPos + 1 : totalLen;
            }

            SetHeader(headerLines);
            int count = lineSpans.Count;
            if (count == 0)
            {
                _LoadingSuccess = false;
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

        private static bool ContainsString(ReadOnlySpan<char> span)
        {
            var separators = new char[] { '\t', ',', ' ' };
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

        private static bool ParseLineToXYZ(ReadOnlySpan<char> span, char[] separators, int zColNum, out double x, out double y, out double z)
        {
            x = double.NaN; y = double.NaN; z = double.NaN;
            int i = 0; int col = 0;
            int maxNeeded = Math.Max(1, zColNum - 1);
            while (i < span.Length && col <= maxNeeded)
            {
                while (i < span.Length && IsSeparator(span[i], separators)) i++;
                if (i >= span.Length) break;
                int start = i;
                while (i < span.Length && !IsSeparator(span[i], separators)) i++;
                var token = span.Slice(start, i - start);
                if (col == 0) TryParseToken(token, out x);
                else if (col == 1) TryParseToken(token, out y);
                if (col == zColNum - 1) TryParseToken(token, out z);
                col++;
            }
            return true;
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

        private char[] GetSplitChar(string line1)
        {
            if (line1.Contains("\t")) return new[] { '\t' };
            if (line1.Contains(",")) return new[] { ',' };
            return new[] { ' ' };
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
    }
}