using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using NE.ChatAI.Import;

namespace NE.ChatAI.Characters;

/// <summary>Zero-dependency PNG downsampler producing compact premultiplied-alpha thumbnails for list and chat avatars.</summary>
public static class PngThumbnails
{
    private const int SignatureLength = 8;
    private const int IhdrLength = 13;
    private const int MaxSourceDimension = 8192;

    private static readonly uint[] CrcTable = CreateCrcTable();

    private readonly record struct PngHeader(int Width, int Height, byte BitDepth, byte ColorType);

    /// <summary>Downscales <paramref name="png"/> to fit within <paramref name="maxDimension"/> pixels, or returns <c>null</c> when already small or unsupported.</summary>
    public static byte[]? TryCreate(ReadOnlySpan<byte> png, int maxDimension)
    {
        if (maxDimension <= 0 || !TryParsePng(png, out PngHeader header, out ReadOnlySpan<byte> palette, out ReadOnlySpan<byte> transparency, out var compressed) || compressed is null)
            return null;

        if (header.Width <= maxDimension && header.Height <= maxDimension)
            return null;

        var rowBytes = GetRowBytes(header);

        if (rowBytes <= 0)
            return null;

        var expectedScanlineBytes = checked((rowBytes + 1) * header.Height);
        var scanlines = TryInflateScanlines(compressed, expectedScanlineBytes);

        if (scanlines is null)
            return null;

        var sourceRgba = new byte[checked(header.Width * header.Height * 4)];

        if (!TryUnfilterAndDecodeRgba(scanlines, header, rowBytes, palette, transparency, sourceRgba, out var hasTransparency))
            return null;

        (var dstWidth, var dstHeight) = ComputeTargetSize(header.Width, header.Height, maxDimension);
        var resizedRgba = DownsamplePremultipliedArea(sourceRgba, header.Width, header.Height, dstWidth, dstHeight, ref hasTransparency);
        var encoded = EncodePng(resizedRgba, dstWidth, dstHeight, hasTransparency);

        return encoded.Length < png.Length ? encoded : null;
    }

    private static bool TryParsePng(ReadOnlySpan<byte> png, out PngHeader header, out ReadOnlySpan<byte> palette, out ReadOnlySpan<byte> transparency, out byte[]? compressedData)
    {
        header = default;
        palette = default;
        transparency = default;
        compressedData = null;

        if (!PngText.IsPng(png) || png.Length < SignatureLength + 25)
            return false;

        var sawHeader = false;
        var sawEnd = false;
        var offset = SignatureLength;
        ReadOnlySpan<byte> singleIdat = default;
        var idatCount = 0;
        MemoryStream? multiIdat = null;

        while (offset + 12 <= png.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png[offset..]);

            if (length > (uint)(png.Length - offset - 12))
                return false;

            ReadOnlySpan<byte> type = png.Slice(offset + 4, 4);
            ReadOnlySpan<byte> data = png.Slice(offset + 8, (int)length);

            if (type.SequenceEqual("IHDR"u8))
            {
                if (sawHeader || data.Length != IhdrLength)
                    return false;

                var width = BinaryPrimitives.ReadInt32BigEndian(data[..4]);
                var height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4));
                var bitDepth = data[8];
                var colorType = data[9];
                var compression = data[10];
                var filter = data[11];
                var interlace = data[12];

                if (width is <= 0 or > MaxSourceDimension
                    || height is <= 0 or > MaxSourceDimension
                    || compression != 0
                    || filter != 0
                    || interlace != 0
                    || !IsSupportedFormat(colorType, bitDepth))
                {
                    return false;
                }

                header = new PngHeader(width, height, bitDepth, colorType);
                sawHeader = true;
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (data.Length == 0 || data.Length % 3 != 0)
                    return false;

                palette = data;
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                transparency = data;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (data.Length > 0)
                {
                    if (idatCount == 0)
                    {
                        singleIdat = data;
                    }
                    else
                    {
                        if (multiIdat is null)
                        {
                            multiIdat = new MemoryStream(singleIdat.Length + data.Length);
                            multiIdat.Write(singleIdat);
                        }

                        multiIdat.Write(data);
                    }

                    idatCount++;
                }
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                sawEnd = true;
                break;
            }

            offset += 12 + (int)length;
        }

        if (!sawHeader || !sawEnd || idatCount == 0)
            return false;

        if (header.ColorType == 3 && palette.IsEmpty)
            return false;

        compressedData = multiIdat is not null ? multiIdat.ToArray() : singleIdat.ToArray();
        multiIdat?.Dispose();
        return true;
    }

    private static bool IsSupportedFormat(byte colorType, byte bitDepth)
        => (colorType, bitDepth) switch
        {
            (0, 8 or 16) => true,
            (2, 8 or 16) => true,
            (3, 8) => true,
            (4, 8 or 16) => true,
            (6, 8 or 16) => true,
            _ => false
        };

    private static int GetRowBytes(PngHeader header)
        => checked(header.Width * GetFilterStride(header));

    private static int GetFilterStride(PngHeader header)
    {
        var sampleBytes = header.BitDepth == 16 ? 2 : 1;

        return header.ColorType switch
        {
            0 => sampleBytes,
            2 => 3 * sampleBytes,
            3 => 1,
            4 => 2 * sampleBytes,
            6 => 4 * sampleBytes,
            _ => 0
        };
    }

    private static byte[]? TryInflateScanlines(byte[] compressedData, int expectedLength)
    {
        try
        {
            using MemoryStream input = new(compressedData, writable: false);
            using ZLibStream zlib = new(input, CompressionMode.Decompress);
            var output = new byte[expectedLength];
            var totalRead = 0;

            while (totalRead < expectedLength)
            {
                var read = zlib.Read(output, totalRead, expectedLength - totalRead);

                if (read == 0)
                    return null;

                totalRead += read;
            }

            return output;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static bool TryUnfilterAndDecodeRgba(ReadOnlySpan<byte> scanlines, PngHeader header, int rowBytes, ReadOnlySpan<byte> palette, ReadOnlySpan<byte> transparency, byte[] rgba, out bool hasTransparency)
    {
        hasTransparency = false;
        var bpp = GetFilterStride(header);
        var previousRow = new byte[rowBytes];
        var currentRow = new byte[rowBytes];
        var srcOffset = 0;
        var dstStride = header.Width * 4;

        for (var y = 0; y < header.Height; y++)
        {
            var filterType = scanlines[srcOffset];
            ReadOnlySpan<byte> filtered = scanlines.Slice(srcOffset + 1, rowBytes);
            srcOffset += 1 + rowBytes;

            switch (filterType)
            {
                case 0:
                    filtered.CopyTo(currentRow);
                    break;

                case 1:
                    for (var i = 0; i < rowBytes; i++)
                    {
                        var left = i >= bpp ? currentRow[i - bpp] : 0;
                        currentRow[i] = (byte)(filtered[i] + left);
                    }

                    break;

                case 2:
                    for (var i = 0; i < rowBytes; i++)
                        currentRow[i] = (byte)(filtered[i] + previousRow[i]);

                    break;

                case 3:
                    for (var i = 0; i < rowBytes; i++)
                    {
                        var left = i >= bpp ? currentRow[i - bpp] : 0;
                        var up = previousRow[i];
                        currentRow[i] = (byte)(filtered[i] + ((left + up) >> 1));
                    }

                    break;

                case 4:
                    for (var i = 0; i < rowBytes; i++)
                    {
                        var left = i >= bpp ? currentRow[i - bpp] : 0;
                        var up = previousRow[i];
                        var upLeft = i >= bpp ? previousRow[i - bpp] : 0;
                        currentRow[i] = (byte)(filtered[i] + PaethPredictor(left, up, upLeft));
                    }

                    break;

                default:
                    return false;
            }

            DecodeScanlineToRgba(currentRow, header, palette, transparency, rgba.AsSpan(y * dstStride, dstStride), ref hasTransparency);
            (previousRow, currentRow) = (currentRow, previousRow);
        }

        return true;
    }

    private static int PaethPredictor(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);

        if (pa <= pb && pa <= pc)
            return a;

        return pb <= pc ? b : c;
    }

    private static void DecodeScanlineToRgba(ReadOnlySpan<byte> row, PngHeader header, ReadOnlySpan<byte> palette, ReadOnlySpan<byte> transparency, Span<byte> dst, ref bool hasTransparency)
    {
        var step = header.BitDepth == 16 ? 2 : 1;
        var srcIndex = 0;
        var dstIndex = 0;

        switch (header.ColorType)
        {
            case 6:
                for (var x = 0; x < header.Width; x++)
                {
                    var a = row[srcIndex + (3 * step)];
                    dst[dstIndex] = row[srcIndex];
                    dst[dstIndex + 1] = row[srcIndex + step];
                    dst[dstIndex + 2] = row[srcIndex + (2 * step)];
                    dst[dstIndex + 3] = a;
                    hasTransparency |= a < 255;
                    srcIndex += 4 * step;
                    dstIndex += 4;
                }

                break;

            case 2:
                var hasRgbKey = transparency.Length >= 6;
                var keyR = hasRgbKey ? (header.BitDepth == 16 ? transparency[0] : transparency[1]) : -1;
                var keyG = hasRgbKey ? (header.BitDepth == 16 ? transparency[2] : transparency[3]) : -1;
                var keyB = hasRgbKey ? (header.BitDepth == 16 ? transparency[4] : transparency[5]) : -1;

                for (var x = 0; x < header.Width; x++)
                {
                    var r = row[srcIndex];
                    var g = row[srcIndex + step];
                    var b = row[srcIndex + (2 * step)];
                    var a = hasRgbKey && r == keyR && g == keyG && b == keyB ? (byte)0 : (byte)255;
                    dst[dstIndex] = r;
                    dst[dstIndex + 1] = g;
                    dst[dstIndex + 2] = b;
                    dst[dstIndex + 3] = a;
                    hasTransparency |= a < 255;
                    srcIndex += 3 * step;
                    dstIndex += 4;
                }

                break;

            case 3:
                var paletteEntries = palette.Length / 3;

                for (var x = 0; x < header.Width; x++)
                {
                    var idx = row[srcIndex++];

                    if (idx < paletteEntries)
                    {
                        var p = idx * 3;
                        var a = idx < transparency.Length ? transparency[idx] : (byte)255;
                        dst[dstIndex] = palette[p];
                        dst[dstIndex + 1] = palette[p + 1];
                        dst[dstIndex + 2] = palette[p + 2];
                        dst[dstIndex + 3] = a;
                        hasTransparency |= a < 255;
                    }
                    else
                    {
                        dst.Slice(dstIndex, 4).Clear();
                        hasTransparency = true;
                    }

                    dstIndex += 4;
                }

                break;

            case 4:
                for (var x = 0; x < header.Width; x++)
                {
                    var v = row[srcIndex];
                    var a = row[srcIndex + step];
                    dst[dstIndex] = v;
                    dst[dstIndex + 1] = v;
                    dst[dstIndex + 2] = v;
                    dst[dstIndex + 3] = a;
                    hasTransparency |= a < 255;
                    srcIndex += 2 * step;
                    dstIndex += 4;
                }

                break;

            case 0:
                var hasGrayKey = transparency.Length >= 2;
                var keyGray = hasGrayKey ? (header.BitDepth == 16 ? transparency[0] : transparency[1]) : -1;

                for (var x = 0; x < header.Width; x++)
                {
                    var v = row[srcIndex];
                    var a = hasGrayKey && v == keyGray ? (byte)0 : (byte)255;
                    dst[dstIndex] = v;
                    dst[dstIndex + 1] = v;
                    dst[dstIndex + 2] = v;
                    dst[dstIndex + 3] = a;
                    hasTransparency |= a < 255;
                    srcIndex += step;
                    dstIndex += 4;
                }

                break;

            default:
                break;
        }
    }

    private static (int Width, int Height) ComputeTargetSize(int width, int height, int maxDimension)
    {
        if (width >= height)
        {
            var scaledHeight = Math.Max(1, (int)Math.Round((double)height * maxDimension / width));
            return (maxDimension, scaledHeight);
        }

        var scaledWidth = Math.Max(1, (int)Math.Round((double)width * maxDimension / height));
        return (scaledWidth, maxDimension);
    }

    private static byte[] DownsamplePremultipliedArea(byte[] srcRgba, int srcWidth, int srcHeight, int dstWidth, int dstHeight, ref bool hasTransparency)
    {
        var dst = new byte[dstWidth * dstHeight * 4];
        var scaleX = (double)srcWidth / dstWidth;
        var scaleY = (double)srcHeight / dstHeight;
        var outputTransparent = false;

        for (var dy = 0; dy < dstHeight; dy++)
        {
            var sy0 = dy * scaleY;
            var sy1 = Math.Min(srcHeight, (dy + 1) * scaleY);
            var iy0 = (int)Math.Floor(sy0);
            var iy1 = Math.Min(srcHeight - 1, (int)Math.Ceiling(sy1) - 1);

            for (var dx = 0; dx < dstWidth; dx++)
            {
                var sx0 = dx * scaleX;
                var sx1 = Math.Min(srcWidth, (dx + 1) * scaleX);
                var ix0 = (int)Math.Floor(sx0);
                var ix1 = Math.Min(srcWidth - 1, (int)Math.Ceiling(sx1) - 1);

                var sumR = 0.0;
                var sumG = 0.0;
                var sumB = 0.0;
                var sumA = 0.0;
                var totalWeight = 0.0;

                for (var sy = iy0; sy <= iy1; sy++)
                {
                    var wy = Math.Min(sy + 1.0, sy1) - Math.Max(sy, sy0);

                    if (wy <= 0.0)
                        continue;

                    var rowBase = sy * srcWidth * 4;

                    for (var sx = ix0; sx <= ix1; sx++)
                    {
                        var wx = Math.Min(sx + 1.0, sx1) - Math.Max(sx, sx0);

                        if (wx <= 0.0)
                            continue;

                        var weight = wx * wy;
                        var p = rowBase + (sx * 4);
                        var alpha = srcRgba[p + 3] / 255.0;
                        var premulWeight = weight * alpha;

                        sumR += srcRgba[p] * premulWeight;
                        sumG += srcRgba[p + 1] * premulWeight;
                        sumB += srcRgba[p + 2] * premulWeight;
                        sumA += alpha * weight;
                        totalWeight += weight;
                    }
                }

                var outOffset = ((dy * dstWidth) + dx) * 4;

                if (totalWeight <= 0.0 || sumA <= 0.0)
                {
                    outputTransparent = true;
                    continue;
                }

                var outAlpha = Math.Clamp((int)Math.Round(sumA / totalWeight * 255.0), 0, 255);
                dst[outOffset] = (byte)Math.Clamp((int)Math.Round(sumR / sumA), 0, 255);
                dst[outOffset + 1] = (byte)Math.Clamp((int)Math.Round(sumG / sumA), 0, 255);
                dst[outOffset + 2] = (byte)Math.Clamp((int)Math.Round(sumB / sumA), 0, 255);
                dst[outOffset + 3] = (byte)outAlpha;
                outputTransparent |= outAlpha < 255;
            }
        }

        hasTransparency = outputTransparent;
        return dst;
    }

    private static byte[] EncodePng(byte[] rgba, int width, int height, bool includeAlpha)
    {
        var bpp = includeAlpha ? 4 : 3;
        var rowBytes = width * bpp;
        var rawRows = new byte[(rowBytes + 1) * height];
        var previousRow = new byte[rowBytes];
        var currentRow = new byte[rowBytes];
        var scratch = new byte[rowBytes];

        for (var y = 0; y < height; y++)
        {
            if (includeAlpha)
            {
                rgba.AsSpan(y * width * 4, rowBytes).CopyTo(currentRow);
            }
            else
            {
                var srcIndex = y * width * 4;
                var dstIndex = 0;

                for (var x = 0; x < width; x++)
                {
                    currentRow[dstIndex] = rgba[srcIndex];
                    currentRow[dstIndex + 1] = rgba[srcIndex + 1];
                    currentRow[dstIndex + 2] = rgba[srcIndex + 2];
                    srcIndex += 4;
                    dstIndex += 3;
                }
            }

            var outRowStart = y * (rowBytes + 1);
            var filter = SelectBestFilterAndApply(currentRow, previousRow, bpp, rawRows.AsSpan(outRowStart + 1, rowBytes), scratch);
            rawRows[outRowStart] = (byte)filter;
            (previousRow, currentRow) = (currentRow, previousRow);
        }

        byte[] compressed;

        using (MemoryStream idatStream = new())
        {
            using (ZLibStream zlib = new(idatStream, CompressionLevel.SmallestSize, leaveOpen: true))
                zlib.Write(rawRows);

            compressed = idatStream.ToArray();
        }

        using MemoryStream output = new(compressed.Length + 64);
        output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[IhdrLength];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = includeAlpha ? (byte)6 : (byte)2;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;

        WriteChunk(output, "IHDR"u8, ihdr);
        WriteChunk(output, "IDAT"u8, compressed);
        WriteChunk(output, "IEND"u8, []);

        return output.ToArray();
    }

    private static int SelectBestFilterAndApply(ReadOnlySpan<byte> currentRow, ReadOnlySpan<byte> previousRow, int bpp, Span<byte> filteredDest, Span<byte> scratch)
    {
        var bestFilter = 0;
        ApplyFilter(0, currentRow, previousRow, bpp, filteredDest);
        var bestScore = ScoreFilteredRow(filteredDest);

        for (var candidate = 1; candidate <= 4; candidate++)
        {
            ApplyFilter(candidate, currentRow, previousRow, bpp, scratch);
            var score = ScoreFilteredRow(scratch);

            if (score < bestScore)
            {
                bestScore = score;
                bestFilter = candidate;
                scratch.CopyTo(filteredDest);
            }
        }

        return bestFilter;
    }

    private static void ApplyFilter(int filterType, ReadOnlySpan<byte> currentRow, ReadOnlySpan<byte> previousRow, int bpp, Span<byte> output)
    {
        switch (filterType)
        {
            case 0:
                currentRow.CopyTo(output);
                break;

            case 1:
                for (var i = 0; i < currentRow.Length; i++)
                {
                    var left = i >= bpp ? currentRow[i - bpp] : 0;
                    output[i] = (byte)(currentRow[i] - left);
                }

                break;

            case 2:
                for (var i = 0; i < currentRow.Length; i++)
                    output[i] = (byte)(currentRow[i] - previousRow[i]);

                break;

            case 3:
                for (var i = 0; i < currentRow.Length; i++)
                {
                    var left = i >= bpp ? currentRow[i - bpp] : 0;
                    var up = previousRow[i];
                    output[i] = (byte)(currentRow[i] - ((left + up) >> 1));
                }

                break;

            case 4:
                for (var i = 0; i < currentRow.Length; i++)
                {
                    var left = i >= bpp ? currentRow[i - bpp] : 0;
                    var up = previousRow[i];
                    var upLeft = i >= bpp ? previousRow[i - bpp] : 0;
                    output[i] = (byte)(currentRow[i] - PaethPredictor(left, up, upLeft));
                }

                break;

            default:
                break;
        }
    }

    private static int ScoreFilteredRow(ReadOnlySpan<byte> row)
    {
        var sum = 0;

        for (var i = 0; i < row.Length; i++)
            sum += Math.Abs((int)(sbyte)row[i]);

        return sum;
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> prefix = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(prefix[..4], (uint)data.Length);
        type.CopyTo(prefix[4..]);
        output.Write(prefix);

        if (!data.IsEmpty)
            output.Write(data);

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, ComputeCrc32(type, data));
        output.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;

        for (var i = 0; i < type.Length; i++)
            crc = CrcTable[(crc ^ type[i]) & 0xFF] ^ (crc >> 8);

        for (var i = 0; i < data.Length; i++)
            crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];

        for (uint n = 0; n < table.Length; n++)
        {
            var c = n;

            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;

            table[n] = c;
        }

        return table;
    }
}
