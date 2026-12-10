using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using UtfUnknown;
#if NET8_0_OR_GREATER
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace CodeD
{
    internal static class CsvParsingHelpers
    {
        internal const int MaxGridCells = 100_000_000;
        internal const long MaxCsvFileBytes = 0x7FFFFFC7L;

        private static readonly double[] Pow10Neg = new double[]
        {
            1.0, 1e-1, 1e-2, 1e-3, 1e-4, 1e-5, 1e-6, 1e-7,
            1e-8, 1e-9, 1e-10, 1e-11, 1e-12, 1e-13, 1e-14, 1e-15
        };

        internal delegate bool SpanTryParseDelegate(ReadOnlySpan<char> span, NumberStyles style, IFormatProvider provider, out double result);
        internal static readonly SpanTryParseDelegate TryParseSpanDelegate;

        static CsvParsingHelpers()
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

        internal static Encoding DetectEncodingFast(Stream stream)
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

                // Pure ASCII check (very common in numeric CSVs; avoids CharsetDetector state machine cost).
                // NUL (0x00) is also treated as non-ASCII so BOM-less UTF-16 is not
                // mistaken for UTF-8/ASCII and sent down the fast byte path.
                // NUL positions are counted as well: UTF-16 ASCII text interleaves
                // one NUL per character in a single byte lane (odd indexes for
                // little-endian, even indexes for big-endian).
                bool pureAscii = true;
                int nulAtOddIndex = 0;
                int nulAtEvenIndex = 0;
                for (int i = 0; i < read; i++)
                {
                    byte b = sample[i];
                    if (b >= 0x80)
                    {
                        pureAscii = false;
                    }
                    else if (b == 0x00)
                    {
                        pureAscii = false;
                        if ((i & 1) != 0) nulAtOddIndex++; else nulAtEvenIndex++;
                    }
                }
                if (pureAscii) return Encoding.UTF8;

                using (var ms = new MemoryStream(sample, 0, read, writable: false))
                {
                    var result = CharsetDetector.DetectFromStream(ms);
                    Encoding detected = result.Detected?.Encoding ?? Encoding.UTF8;
                    // CharsetDetector can still report an ASCII-compatible or other
                    // single-byte encoding for BOM-less UTF-16 (it tolerates the
                    // interleaved NULs), which would send the file down the UTF-8
                    // fast path again. When NULs systematically occupy one byte
                    // lane, the sample is UTF-16LE/BE regardless of that verdict.
                    if (detected.CodePage != 1200 && detected.CodePage != 1201)
                    {
                        if (nulAtOddIndex >= 4 && nulAtOddIndex > nulAtEvenIndex * 4) return Encoding.Unicode;
                        if (nulAtEvenIndex >= 4 && nulAtEvenIndex > nulAtOddIndex * 4) return Encoding.BigEndianUnicode;
                    }
                    return detected;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(sample);
            }
        }

        internal static bool IsAsciiCompatibleSingleByteOrUtf8(Encoding encoding)
        {
            int cp = encoding.CodePage;
            // UTF-8 (65001) and US-ASCII (20127) keep ASCII digits, '.', '-', '+', '\t', ',', ' ', '\r', '\n' identical in bytes
            return cp == 65001 || cp == 20127;
        }

        /// <summary>
        /// Ultra-fast inline parser for standard integer and fixed-point ASCII tokens,
        /// with exact fallback to Utf8Parser / double.TryParse for scientific notation or edge cases.
        /// On failure, <paramref name="result"/> is always <see cref="double.NaN"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe bool FastTryParseDoubleUtf8(byte* p, int len, out double result)
        {
            // Trim optional spaces around token (e.g. "0.1, 0.1, 0.1")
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

        internal static bool TryParseToken(ReadOnlySpan<char> tokenSpan, out double parsed)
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

        internal static byte GetSplitByte(ReadOnlySpan<byte> lineSpan)
        {
            if (lineSpan.IndexOf((byte)'\t') >= 0) return (byte)'\t';
            if (lineSpan.IndexOf((byte)',') >= 0) return (byte)',';
            return (byte)' ';
        }

        internal static char GetSplitChar(ReadOnlySpan<char> line)
        {
            for (int i = 0; i < line.Length; i++)
            {
                if (line[i] == '\t') return '\t';
            }
            for (int i = 0; i < line.Length; i++)
            {
                if (line[i] == ',') return ',';
            }
            return ' ';
        }

        internal static int CountTokensUtf8(ReadOnlySpan<byte> span, byte sep)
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

        internal static int CountTokens(ReadOnlySpan<char> span, char separator)
        {
            int count = 0;
            int i = 0;
            while (i < span.Length)
            {
                while (i < span.Length && span[i] == separator) i++;
                if (i >= span.Length) break;
                count++;
                while (i < span.Length && span[i] != separator) i++;
            }
            return count;
        }

        internal static bool ContainsStringUtf8(ReadOnlySpan<byte> lineSpan)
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

        internal static bool ContainsString(ReadOnlySpan<char> span)
        {
            int i = 0;
            bool foundToken = false;
            while (i < span.Length)
            {
                while (i < span.Length && (span[i] == '\t' || span[i] == ',' || span[i] == ' ')) i++;
                if (i >= span.Length) break;
                int start = i;
                while (i < span.Length && span[i] != '\t' && span[i] != ',' && span[i] != ' ') i++;
                var token = span.Slice(start, i - start);
                if (!TryParseToken(token, out _)) return true;
                foundToken = true;
            }
            return !foundToken;
        }

        internal static bool IsBlankSpan(ReadOnlySpan<byte> span)
        {
            for (int i = 0; i < span.Length; i++)
            {
                byte c = span[i];
                if (c != (byte)'\r' && c != (byte)'\n' && c != (byte)' ' && c != (byte)'\t') return false;
            }
            return true;
        }

        internal static bool IsBlankSpan(ReadOnlySpan<char> span)
        {
            for (int i = 0; i < span.Length; i++)
            {
                char c = span[i];
                if (c != '\r' && c != '\n' && c != ' ' && c != '\t') return false;
            }
            return true;
        }

        internal static string BuildHeaderString(List<string> headerData)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < headerData.Count; i++)
            {
                sb.AppendLine(headerData[i]);
            }
            return sb.ToString();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe int FindLineEnd(byte* pBase, int start, int totalBytes)
        {
            var span = new ReadOnlySpan<byte>(pBase + start, totalBytes - start);
            int nl = span.IndexOf((byte)'\n');
            return nl >= 0 ? (start + nl) : totalBytes;
        }

        internal static void GrowIntBuffer(ref int[] buffer)
        {
            long desiredLength = (long)buffer.Length * 2L;
            if (desiredLength > MaxCsvFileBytes) desiredLength = MaxCsvFileBytes;
            if (desiredLength <= buffer.Length)
            {
                throw new InvalidDataException("Row-start buffer cannot be grown further.");
            }
            int[] next = ArrayPool<int>.Shared.Rent((int)desiredLength);
            Buffer.BlockCopy(buffer, 0, next, 0, buffer.Length * sizeof(int));
            ArrayPool<int>.Shared.Return(buffer);
            buffer = next;
        }

        /// <summary>
        /// Scans line-start offsets from <paramref name="bodyStartOffset"/> to the end of the
        /// buffer (AVX2 when available, scalar otherwise), growing
        /// <paramref name="rowStarts"/> as needed, then trims trailing lines that consist
        /// only of '\r', '\n', ' ' or '\t'. Returns the number of valid rows.
        /// </summary>
        internal static unsafe int ScanLineStartsUtf8(byte* pBase, int totalBytes, int bodyStartOffset, ref int[] rowStarts)
        {
            if (bodyStartOffset < 0 || bodyStartOffset >= totalBytes) return 0;
            if (rowStarts == null || rowStarts.Length == 0)
            {
                rowStarts = ArrayPool<int>.Shared.Rent(16);
            }

            int count = 0;
            rowStarts[count++] = bodyStartOffset;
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
                            if (count == rowStarts.Length) GrowIntBuffer(ref rowStarts);
                            rowStarts[count++] = nextStart;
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
                    if (count == rowStarts.Length) GrowIntBuffer(ref rowStarts);
                    rowStarts[count++] = idx + 1;
                }
            }

            // Trim trailing blank lines at EOF (only '\r', '\n', ' ' or '\t').
            while (count > 0)
            {
                int st = rowStarts[count - 1];
                if (!IsBlankSpan(new ReadOnlySpan<byte>(pBase + st, totalBytes - st))) break;
                count--;
            }

            return count;
        }
    }
}
