using System;
using System.Buffers;
#if !NET8_0_OR_GREATER
using System.Buffers.Text;
#endif
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using UtfUnknown;

namespace CodeD
{
    internal static class CsvParsingHelpers
    {
        private static readonly double[] Pow10Neg = new double[]
        {
            1.0, 1e-1, 1e-2, 1e-3, 1e-4, 1e-5, 1e-6, 1e-7,
            1e-8, 1e-9, 1e-10, 1e-11, 1e-12, 1e-13, 1e-14, 1e-15
        };

#if !NET8_0_OR_GREATER
        private delegate bool SpanTryParseDelegate(ReadOnlySpan<char> span, NumberStyles style, IFormatProvider provider, out double result);
        private static readonly SpanTryParseDelegate TryParseSpanDelegate;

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
#endif

        internal static Encoding DetectEncodingFast(FileStream stream)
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

                // Pure ASCII avoids CharsetDetector state-machine overhead on typical numeric CSVs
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

        internal static bool IsAsciiCompatibleSingleByteOrUtf8(Encoding encoding)
        {
            int cp = encoding.CodePage;
            return cp == 65001 || cp == 20127;
        }

        internal static void GrowIntBuffer(ref int[] buffer)
        {
            int[] next = ArrayPool<int>.Shared.Rent(buffer.Length * 2);
            Buffer.BlockCopy(buffer, 0, next, 0, buffer.Length * sizeof(int));
            ArrayPool<int>.Shared.Return(buffer);
            buffer = next;
        }

        internal static unsafe void TrimTrailingBlankLineStarts(byte* pBase, int totalBytes, int[] lineStarts, ref int lineCount)
        {
            while (lineCount > 0)
            {
                int st = lineStarts[lineCount - 1];
                int ed = totalBytes;
                while (st < ed && (pBase[st] == (byte)'\r' || pBase[st] == (byte)'\n' || pBase[st] == (byte)' ' || pBase[st] == (byte)'\t')) st++;
                if (st < ed) break;
                lineCount--;
            }
        }

        internal static bool IsBlankSpan(ReadOnlySpan<char> span)
        {
            for (int i = 0; i < span.Length; i++)
            {
                char c = span[i];
                if (c != ' ' && c != '\t' && c != '\r' && c != '\n') return false;
            }
            return true;
        }

        /// <summary>
        /// Ultra-fast inline parser for standard integer and fixed-point ASCII tokens,
        /// with exact fallback to Utf8Parser / double.TryParse for scientific notation or edge cases.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe bool FastTryParseDoubleUtf8(byte* p, int len, out double result)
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

        internal static byte GetSplitByte(ReadOnlySpan<byte> lineSpan)
        {
            if (lineSpan.IndexOf((byte)'\t') >= 0) return (byte)'\t';
            if (lineSpan.IndexOf((byte)',') >= 0) return (byte)',';
            return (byte)' ';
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

        internal static char[] GetSplitChar(string line1)
        {
            if (line1.IndexOf('\t') >= 0) return new[] { '\t' };
            if (line1.IndexOf(',') >= 0) return new[] { ',' };
            return new[] { ' ' };
        }

        internal static bool ContainsString(ReadOnlySpan<char> span)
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

        internal static int CountTokens(ReadOnlySpan<char> span, char[] separators)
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

        internal static bool IsSeparator(char c, char[] separators)
        {
            for (int i = 0; i < separators.Length; i++) if (c == separators[i]) return true;
            return false;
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

        internal static string BuildHeader(List<string> headerData)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < headerData.Count; i++)
            {
                sb.AppendLine(headerData[i]);
            }
            return sb.ToString();
        }

        internal static double[,] CopyRowMajorTo2D(double[] src, int width, int height)
        {
            var data2d = new double[width, height];
            for (int col = 0; col < width; col++)
            {
                for (int row = 0; row < height; row++)
                {
                    data2d[col, row] = src[row * width + col];
                }
            }
            return data2d;
        }

        internal static double[] RentRowMajorFrom2D(double[,] src, int width, int height)
        {
            var buf = ArrayPool<double>.Shared.Rent(width * height);
            for (int col = 0; col < width; col++)
            {
                for (int row = 0; row < height; row++)
                {
                    buf[row * width + col] = src[col, row];
                }
            }
            return buf;
        }
    }
}
