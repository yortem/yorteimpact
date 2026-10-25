using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace YorteImpact.Services;

/// <summary>A flattened raster read from a Photoshop document.</summary>
public sealed class PsdImage
{
    public required BitmapSource Bitmap { get; init; }
    public int LayerCount { get; init; }
    public bool FlattenedFromLayers { get; init; }

    /// <summary>Visible pixel layers, bottom-to-top. Empty when the file has none.</summary>
    public IReadOnlyList<PsdLayerImage> Layers { get; init; } = Array.Empty<PsdLayerImage>();

    /// <summary>True when the layers exist but were too large to import separately.</summary>
    public bool LayersOmitted { get; init; }
}

/// <summary>One PSD layer decoded as its own raster, cropped to the document.</summary>
public sealed class PsdLayerImage
{
    public required BitmapSource Bitmap { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    /// <summary>The layer rect as stored in the file, before cropping to the document.</summary>
    public int RectX { get; init; }
    public int RectY { get; init; }
    public int RectWidth { get; init; }
    public int RectHeight { get; init; }
    public string Name { get; init; } = "";
    public double Opacity { get; init; } = 1;
    public string BlendMode { get; init; } = "norm";
    public PsdTextLayer? Text { get; init; }
}

/// <summary>
/// Reads the merged image of a PSD file. When the file was saved without a
/// merged preview, the visible layers are composited as an approximate fallback.
/// </summary>
public static class PsdReader
{
    private const int MaxPixels = 80_000_000;
    private const long MaxLayerPixels = 200_000_000;

    public static bool CanRead(string path) =>
        string.Equals(Path.GetExtension(path), ".psd", StringComparison.OrdinalIgnoreCase);

    public static PsdImage Load(string path, bool includeLayers = false)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);

        var header = ReadHeader(reader);
        long pixels = (long)header.Width * header.Height;
        if (pixels <= 0 || pixels > MaxPixels)
            throw new InvalidDataException(
                $"The PSD is {header.Width} × {header.Height} px; the limit is {MaxPixels / 1_000_000} megapixels.");

        byte[]? palette = null;
        int colorModeLength = ReadInt32(reader);
        if (colorModeLength > 0)
        {
            var colorData = ReadExact(reader, colorModeLength);
            if (header.Mode == 2 && colorData.Length >= 768)
                palette = colorData[..768];
        }
        else if (colorModeLength < 0)
        {
            throw new InvalidDataException("The PSD is damaged (bad color mode length).");
        }

        SkipBlock(reader);

        long layerMaskLength = ReadInt32(reader);
        long layerMaskEnd = ClampPosition(stream, stream.Position, layerMaskLength);
        var layers = new List<LayerRecord>();
        bool firstAlphaIsTransparency = false;
        long channelDataStart = 0;

        if (layerMaskLength >= 4)
        {
            int layerInfoLength = ReadInt32(reader);
            long layerInfoEnd = ClampPosition(stream, stream.Position, layerInfoLength);
            if (layerInfoLength >= 2)
            {
                int signedCount = ReadInt16(reader);
                firstAlphaIsTransparency = signedCount < 0;
                int count = Math.Abs(signedCount);
                for (int i = 0; i < count; i++)
                    layers.Add(ReadLayerRecord(reader));
                BuildLayerTree(layers);
                channelDataStart = stream.Position;
            }
            stream.Position = layerInfoEnd;
        }
        stream.Position = layerMaskEnd;

        string? compositeError = null;
        BitmapSource? bitmap = null;
        bool fromLayers = false;

        if (stream.Position + 2 <= stream.Length)
        {
            try
            {
                bitmap = ReadComposite(reader, header, firstAlphaIsTransparency, palette);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException
                                           or IOException or ArgumentException)
            {
                compositeError = ex.Message;
            }
        }

        if (bitmap == null && layers.Count > 0 && channelDataStart > 0)
        {
            try
            {
                stream.Position = channelDataStart;
                bitmap = ReadLayerComposite(reader, header, layers, palette);
                fromLayers = true;
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException
                                           or IOException or ArgumentException or OverflowException)
            {
                compositeError ??= ex.Message;
            }
        }

        if (bitmap == null)
            throw new InvalidDataException(
                "The PSD has no usable merged image data" +
                (string.IsNullOrEmpty(compositeError) ? "." : ": " + compositeError));

        IReadOnlyList<PsdLayerImage> layerImages = Array.Empty<PsdLayerImage>();
        bool layersOmitted = false;

        if (includeLayers && layers.Count > 0 && channelDataStart > 0)
        {
            long visiblePixels = 0;
            foreach (var layer in layers)
            {
                if (layer.EffectiveHidden || layer.SectionType != 0 ||
                    layer.Width <= 0 || layer.Height <= 0)
                    continue;
                visiblePixels += (long)layer.Width * layer.Height;
            }

            if (visiblePixels > MaxLayerPixels)
            {
                layersOmitted = true;
            }
            else
            {
                try
                {
                    stream.Position = channelDataStart;
                    layerImages = ReadLayerImages(reader, header, layers, palette);
                }
                catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException
                                               or IOException or ArgumentException or OverflowException
                                               or NotSupportedException)
                {
                    layerImages = Array.Empty<PsdLayerImage>();
                }
            }
        }

        return new PsdImage
        {
            Bitmap = bitmap,
            LayerCount = layers.Count(l => l.SectionType == 0),
            FlattenedFromLayers = fromLayers,
            Layers = layerImages,
            LayersOmitted = layersOmitted,
        };
    }

    // ------------------------------------------------------------------
    // Header and blocks
    // ------------------------------------------------------------------

    private readonly record struct PsdHeader(int Width, int Height, int Channels, int Depth, int Mode);

    private static PsdHeader ReadHeader(BinaryReader reader)
    {
        string signature = ReadAscii(reader, 4);
        if (signature != "8BPS")
            throw new InvalidDataException("Not a Photoshop (PSD) file.");

        int version = ReadUInt16(reader);
        if (version != 1)
            throw new NotSupportedException(version == 2
                ? "Large Photoshop documents (.psb) are not supported yet."
                : $"Unsupported PSD version {version}.");

        Skip(reader, 6);
        int channels = ReadUInt16(reader);
        int height = ReadInt32(reader);
        int width = ReadInt32(reader);
        int depth = ReadUInt16(reader);
        int mode = ReadUInt16(reader);

        if (width <= 0 || height <= 0)
            throw new InvalidDataException("The PSD has no canvas size.");
        if (channels is < 1 or > 56)
            throw new InvalidDataException($"Unsupported PSD channel count ({channels}).");
        if (depth is not (1 or 8 or 16 or 32))
            throw new InvalidDataException($"Unsupported PSD bit depth ({depth}).");
        if (mode is not (0 or 1 or 2 or 3 or 4 or 7 or 8 or 9))
            throw new InvalidDataException($"Unsupported PSD color mode ({mode}).");

        return new PsdHeader(width, height, channels, depth, mode);
    }

    private static void SkipBlock(BinaryReader reader)
    {
        int length = ReadInt32(reader);
        if (length < 0) throw new InvalidDataException("The PSD is damaged (bad block length).");
        reader.BaseStream.Position = ClampPosition(reader.BaseStream, reader.BaseStream.Position, length);
    }

    private static long ClampPosition(Stream stream, long start, long length)
    {
        if (length < 0) throw new InvalidDataException("The PSD is damaged (negative block length).");
        long end = start + length;
        if (end < start || end > stream.Length)
            throw new InvalidDataException("The PSD is truncated.");
        return end;
    }

    // ------------------------------------------------------------------
    // Layer records
    // ------------------------------------------------------------------

    private sealed class LayerRecord
    {
        public int Top;
        public int Left;
        public int Bottom;
        public int Right;
        public readonly List<LayerChannel> Channels = new();
        public string BlendKey = "norm";
        public byte Opacity = 255;
        public byte Flags;
        public int SectionType;
        public string Name = "";
        public bool MaskDisabled;
        public bool MaskInverted;
        public bool EffectiveHidden;
        public float EffectiveOpacity = 1;
        public PsdTextLayer? Text;
        public readonly List<int> Children = new();

        public bool Hidden => (Flags & 0x02) != 0;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    private readonly record struct LayerChannel(short Id, int Length);

    private static LayerRecord ReadLayerRecord(BinaryReader reader)
    {
        var record = new LayerRecord
        {
            Top = ReadInt32(reader),
            Left = ReadInt32(reader),
            Bottom = ReadInt32(reader),
            Right = ReadInt32(reader),
        };

        int channelCount = ReadUInt16(reader);
        if (channelCount is < 0 or > 64)
            throw new InvalidDataException("The PSD has a damaged layer record.");
        for (int i = 0; i < channelCount; i++)
            record.Channels.Add(new LayerChannel((short)ReadInt16(reader), ReadInt32(reader)));

        if (ReadAscii(reader, 4) != "8BIM")
            throw new InvalidDataException("The PSD has a damaged layer record.");

        record.BlendKey = ReadAscii(reader, 4);
        record.Opacity = reader.ReadByte();
        reader.ReadByte(); // clipping
        record.Flags = reader.ReadByte();
        reader.ReadByte();

        int extraLength = ReadInt32(reader);
        long extraEnd = ClampPosition(reader.BaseStream, reader.BaseStream.Position, extraLength);

        int maskLength = ReadInt32(reader);
        long maskEnd = ClampPosition(reader.BaseStream, reader.BaseStream.Position, maskLength);
        if (maskLength >= 1)
        {
            byte maskFlags = reader.ReadByte();
            record.MaskDisabled = (maskFlags & 0x02) != 0;
            record.MaskInverted = (maskFlags & 0x04) != 0;
        }
        reader.BaseStream.Position = maskEnd;

        int blendingRangesLength = ReadInt32(reader);
        reader.BaseStream.Position =
            ClampPosition(reader.BaseStream, reader.BaseStream.Position, blendingRangesLength);

        record.Name = ReadPascalString(reader, 4);

        while (reader.BaseStream.Position + 12 <= extraEnd)
        {
            long blockStart = reader.BaseStream.Position;
            string signature = ReadAscii(reader, 4);
            string key = ReadAscii(reader, 4);
            int length = ReadInt32(reader);
            long next = ClampPosition(reader.BaseStream, reader.BaseStream.Position, length);
            next += length & 1;
            if (next > extraEnd) next = extraEnd;

            if (signature is "8BIM" or "8B64")
            {
                if (key == "luni" && length >= 4)
                {
                    int unicodeLength = ReadInt32(reader);
                    int available = (int)Math.Min(unicodeLength * 2L,
                        next - reader.BaseStream.Position);
                    if (available > 0)
                    {
                        var bytes = ReadExact(reader, available);
                        record.Name = Encoding.BigEndianUnicode.GetString(bytes).TrimEnd('\0');
                    }
                }
                else if (key == "lsct" && length >= 4)
                {
                    record.SectionType = ReadInt32(reader);
                }
                else if (key == "TySh" && length is > 32 and < 4_000_000)
                {
                    try
                    {
                        if (PsdTextReader.TryRead(ReadExact(reader, length), out var text))
                            record.Text = text;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException
                                                   or IOException or ArgumentException)
                    {
                    }
                }
            }

            if (next < blockStart)
                throw new InvalidDataException("The PSD has a damaged layer block.");
            reader.BaseStream.Position = next;
        }

        reader.BaseStream.Position = extraEnd;
        return record;
    }

    private static void BuildLayerTree(List<LayerRecord> layers)
    {
        // Records are stored bottom-to-top. A group starts with a bounding
        // divider (3) and ends with the folder record (1 or 2).
        var open = new Stack<List<int>>();
        var roots = new List<int>();

        for (int i = 0; i < layers.Count; i++)
        {
            var record = layers[i];
            if (record.SectionType == 3)
            {
                open.Push(new List<int>());
            }
            else if (record.SectionType is 1 or 2)
            {
                if (open.Count > 0)
                {
                    var children = open.Pop();
                    record.Children.AddRange(children);
                }
                if (open.Count > 0) open.Peek().Add(i);
                else roots.Add(i);
            }
            else
            {
                if (open.Count > 0) open.Peek().Add(i);
                else roots.Add(i);
            }
        }

        while (open.Count > 0)
            roots.AddRange(open.Pop());

        foreach (int root in roots)
            MarkHidden(layers, root, false, 1f);

        static void MarkHidden(List<LayerRecord> all, int index, bool parentHidden, float parentOpacity)
        {
            var record = all[index];
            record.EffectiveHidden = parentHidden || record.Hidden;

            if (record.SectionType is 1 or 2)
            {
                float groupOpacity = parentOpacity * (record.Opacity / 255f);
                foreach (int child in record.Children)
                    MarkHidden(all, child, record.EffectiveHidden, groupOpacity);
                return;
            }

            record.EffectiveOpacity = parentOpacity * (record.Opacity / 255f);
            foreach (int child in record.Children)
                MarkHidden(all, child, record.EffectiveHidden, record.EffectiveOpacity);
        }
    }

    // ------------------------------------------------------------------
    // Merged image data
    // ------------------------------------------------------------------

    private static int ColorChannelCount(int mode) => mode switch
    {
        3 => 3,             // RGB
        4 => 4,             // CMYK
        9 => 3,             // Lab
        _ => 1,             // grayscale, indexed, bitmap, duotone
    };

    private static BitmapSource ReadComposite(
        BinaryReader reader, PsdHeader header, bool firstAlphaIsTransparency, byte[]? palette)
    {
        int colorChannels = ColorChannelCount(header.Mode);
        if (header.Mode is 7)
            throw new NotSupportedException("Multichannel PSD files are not supported yet.");
        if (header.Channels < colorChannels)
            throw new InvalidDataException("The PSD is missing color channels.");

        int wanted = Math.Min(header.Channels, colorChannels +
            (header.Channels > colorChannels && (firstAlphaIsTransparency || header.Channels == colorChannels + 1)
                ? 1 : 0));

        int compression = ReadUInt16(reader);
        var planes = new byte[wanted][];
        for (int i = 0; i < wanted; i++)
            planes[i] = new byte[header.Width * header.Height];

        ReadChannelPayloads(reader, header.Channels, header.Width, header.Height, header.Depth,
            compression, planes, payloadLimit: long.MaxValue);

        return BuildBitmap(header.Width, header.Height, header.Mode, planes,
            planes.Length > colorChannels, palette);
    }

    /// <summary>Read planar channels from a raw, RLE or ZIP stream.</summary>
    private static void ReadChannelPayloads(
        BinaryReader reader, int channels, int width, int height, int depth, int compression,
        byte[][]? planes, long payloadLimit)
    {
        int stride = depth switch
        {
            1 => (width + 7) / 8,
            _ => width * (depth / 8),
        };

        if (compression == 1)
        {
            var rowLengths = new ushort[channels][];
            for (int c = 0; c < channels; c++)
            {
                rowLengths[c] = new ushort[height];
                for (int y = 0; y < height; y++)
                    rowLengths[c][y] = (ushort)ReadUInt16(reader);
            }

            for (int c = 0; c < channels; c++)
            {
                var plane = c < (planes?.Length ?? 0) ? planes![c] : null;
                for (int y = 0; y < height; y++)
                {
                    var packed = ReadExact(reader, rowLengths[c][y]);
                    var row = UnpackRow(packed, stride);
                    if (plane != null)
                        StoreRow(plane, y * width, row, width, depth);
                }
            }
            return;
        }

        if (compression == 0)
        {
            for (int c = 0; c < channels; c++)
            {
                var plane = c < (planes?.Length ?? 0) ? planes![c] : null;
                for (int y = 0; y < height; y++)
                {
                    var row = ReadExact(reader, stride);
                    if (plane != null)
                        StoreRow(plane, y * width, row, width, depth);
                }
            }
            return;
        }

        if (compression is 2 or 3)
        {
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if (remaining <= 0 || remaining > payloadLimit)
                throw new InvalidDataException("The PSD has an invalid ZIP image block.");
            byte[] compressed = ReadExact(reader, (int)remaining);
            byte[] data = Inflate(compressed);
            long expected = (long)stride * height * channels;
            if (data.Length < expected)
                throw new InvalidDataException("The PSD has a truncated ZIP image block.");

            if (compression == 3)
                UndoPrediction(data, channels, width, height, depth);

            for (int c = 0; c < channels; c++)
            {
                var plane = c < (planes?.Length ?? 0) ? planes![c] : null;
                if (plane == null) continue;
                for (int y = 0; y < height; y++)
                {
                    int offset = (int)(((long)c * height + y) * stride);
                    StoreRow(plane, y * width, data.AsSpan(offset, stride), width, depth);
                }
            }
            return;
        }

        throw new InvalidDataException($"Unsupported PSD compression ({compression}).");
    }

    private static byte[] Inflate(byte[] compressed)
    {
        try
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            deflate.CopyTo(output);
            return output.ToArray();
        }
    }

    private static void UndoPrediction(byte[] data, int channels, int width, int height, int depth)
    {
        int bytesPerSample = depth / 8;
        if (depth == 1) return;

        int stride = width * bytesPerSample;
        for (int c = 0; c < channels; c++)
        {
            long channelStart = (long)c * height * stride;
            for (int y = 0; y < height; y++)
            {
                int row = (int)(channelStart + (long)y * stride);
                if (depth == 8)
                {
                    for (int x = 1; x < width; x++)
                        data[row + x] = (byte)(data[row + x] + data[row + x - 1]);
                }
                else if (depth == 16)
                {
                    int previous = 0;
                    for (int x = 0; x < width; x++)
                    {
                        int at = row + x * 2;
                        int value = (data[at] << 8) | data[at + 1];
                        value = (value + previous) & 0xFFFF;
                        data[at] = (byte)(value >> 8);
                        data[at + 1] = (byte)value;
                        previous = value;
                    }
                }
                else
                {
                    for (int x = 1; x < stride; x++)
                        data[row + x] = (byte)(data[row + x] + data[row + x - 1]);
                }
            }
        }
    }

    private static byte[] UnpackRow(byte[] packed, int stride)
    {
        var row = new byte[stride];
        int source = 0, target = 0;

        while (target < stride && source < packed.Length)
        {
            int header = (sbyte)packed[source++];
            if (header >= 0)
            {
                int count = Math.Min(header + 1, Math.Min(stride - target, packed.Length - source));
                if (count <= 0) break;
                Buffer.BlockCopy(packed, source, row, target, count);
                source += count;
                target += count;
            }
            else if (header != -128)
            {
                if (source >= packed.Length) break;
                byte value = packed[source++];
                int count = Math.Min(1 - header, stride - target);
                row.AsSpan(target, count).Fill(value);
                target += count;
            }
        }

        return row;
    }

    private static void StoreRow(byte[] plane, int offset, ReadOnlySpan<byte> row, int width, int depth)
    {
        switch (depth)
        {
            case 8:
                row[..width].CopyTo(plane.AsSpan(offset, width));
                break;

            case 16:
                for (int x = 0; x < width; x++)
                {
                    int at = x * 2;
                    int value = (row[at] << 8) | row[at + 1];
                    plane[offset + x] = (byte)(value >> 8);
                }
                break;

            case 32:
                for (int x = 0; x < width; x++)
                {
                    int at = x * 4;
                    int bits = (row[at] << 24) | (row[at + 1] << 16) | (row[at + 2] << 8) | row[at + 3];
                    float value = BitConverter.Int32BitsToSingle(bits);
                    if (float.IsNaN(value)) value = 0;
                    plane[offset + x] = (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);
                }
                break;

            default: // 1-bit bitmap mode
                for (int x = 0; x < width; x++)
                    plane[offset + x] = (row[x >> 3] & (0x80 >> (x & 7))) != 0 ? (byte)255 : (byte)0;
                break;
        }
    }

    private static BitmapSource BuildBitmap(int width, int height, int mode, byte[][] planes,
        bool hasAlpha, byte[]? palette)
    {
        var pixels = new byte[width * height * 4];
        int colorChannels = ColorChannelCount(mode);
        bool alpha = hasAlpha && planes.Length > colorChannels;
        var alphaPlane = alpha ? planes[colorChannels] : null;

        for (int i = 0, p = 0; i < width * height; i++, p += 4)
        {
            byte r, g, b;
            switch (mode)
            {
                case 3: // RGB
                    r = planes[0][i];
                    g = planes[1][i];
                    b = planes[2][i];
                    break;

                case 4: // CMYK
                {
                    int c = planes[0][i], m = planes[1][i], y = planes[2][i], k = planes[3][i];
                    r = (byte)((255 - c) * (255 - k) / 255);
                    g = (byte)((255 - m) * (255 - k) / 255);
                    b = (byte)((255 - y) * (255 - k) / 255);
                    break;
                }

                case 2: // indexed
                {
                    int index = planes[0][i];
                    if (palette is { Length: >= 768 } && index < 256)
                    {
                        r = palette[index * 3];
                        g = palette[index * 3 + 1];
                        b = palette[index * 3 + 2];
                    }
                    else
                    {
                        r = g = b = (byte)index;
                    }
                    break;
                }

                case 9: // Lab
                    LabToRgb(planes[0][i], planes[1][i], planes[2][i], out r, out g, out b);
                    break;

                default: // grayscale, duotone, bitmap
                    r = g = b = planes[0][i];
                    break;
            }

            pixels[p] = b;
            pixels[p + 1] = g;
            pixels[p + 2] = r;
            pixels[p + 3] = alphaPlane?[i] ?? (byte)255;
        }

        return CreateBitmap(width, height, pixels);
    }

    private static BitmapSource CreateBitmap(int width, int height, byte[] pixels)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96,
            PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static void LabToRgb(byte l8, byte a8, byte b8, out byte r, out byte g, out byte b)
    {
        double l = l8 * 100.0 / 255.0;
        double a = a8 - 128.0;
        double bb = b8 - 128.0;

        double fy = (l + 16) / 116.0;
        double fx = fy + a / 500.0;
        double fz = fy - bb / 200.0;

        double xr = fx > 0.206897 ? fx * fx * fx : (fx - 16.0 / 116.0) / 7.787;
        double yr = l > 8 ? fy * fy * fy : l / 903.3;
        double zr = fz > 0.206897 ? fz * fz * fz : (fz - 16.0 / 116.0) / 7.787;

        double x = xr * 0.95047, y = yr, z = zr * 1.08883;
        double rl = 3.2406 * x - 1.5372 * y - 0.4986 * z;
        double gl = -0.9689 * x + 1.8758 * y + 0.0415 * z;
        double bl = 0.0557 * x - 0.2040 * y + 1.0570 * z;

        r = ToSrgb(rl);
        g = ToSrgb(gl);
        b = ToSrgb(bl);

        static byte ToSrgb(double value)
        {
            double c = value <= 0.0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055;
            return (byte)Math.Clamp((int)Math.Round(c * 255), 0, 255);
        }
    }

    // ------------------------------------------------------------------
    // Layer fallback (no merged image in the file)
    // ------------------------------------------------------------------

    private static BitmapSource ReadLayerComposite(
        BinaryReader reader, PsdHeader header, List<LayerRecord> layers, byte[]? palette)
    {
        if (header.Mode is 7)
            throw new NotSupportedException("Multichannel PSD files are not supported yet.");

        int width = header.Width, height = header.Height;
        var canvas = new byte[width * height * 4];

        foreach (var layer in layers)
        {
            int layerWidth = layer.Width;
            int layerHeight = layer.Height;
            bool render = !layer.EffectiveHidden && layer.SectionType == 0 &&
                          layerWidth > 0 && layerHeight > 0 &&
                          (long)layerWidth * layerHeight <= MaxPixels;

            int colorChannels = ColorChannelCount(header.Mode);
            byte[][]? planes = render ? new byte[colorChannels][] : null;
            ReadLayerChannels(reader, header, layer, render, planes, out byte[]? alpha, out byte[]? mask);

            if (!render || layer.EffectiveOpacity <= 0) continue;
            if (planes is null || planes.Any(p => p is null)) continue;
            if (layer.MaskDisabled) mask = null;

            CompositeLayer(canvas, width, height, layer, planes!, alpha, mask, palette, header.Mode);
        }

        return CreateBitmap(width, height, canvas);
    }

    /// <summary>Consume every channel of a layer, decoding the ones we need.</summary>
    private static void ReadLayerChannels(BinaryReader reader, PsdHeader header, LayerRecord layer,
        bool render, byte[][]? planes, out byte[]? alpha, out byte[]? mask)
    {
        int layerWidth = layer.Width;
        int layerHeight = layer.Height;
        int colorChannels = planes?.Length ?? ColorChannelCount(header.Mode);
        alpha = null;
        mask = null;

        foreach (var channel in layer.Channels)
        {
            long end = ClampPosition(reader.BaseStream, reader.BaseStream.Position, channel.Length);
            bool needed = render &&
                          (channel.Id is -1 or -2 ||
                           (channel.Id >= 0 && channel.Id < colorChannels));

            if (needed && channel.Length >= 2)
            {
                int compression = ReadUInt16(reader);
                int payloadLength = channel.Length - 2;
                byte[] payload = ReadExact(reader, payloadLength);

                if (channel.Id >= 0)
                {
                    var target = new byte[layerWidth * layerHeight];
                    ReadSingleChannel(payload, compression, header.Depth, layerWidth, layerHeight,
                        target);
                    planes![channel.Id] = target;
                }
                else if (channel.Id == -1)
                {
                    alpha = new byte[layerWidth * layerHeight];
                    ReadSingleChannel(payload, compression, header.Depth, layerWidth, layerHeight,
                        alpha);
                }
                else
                {
                    mask = new byte[layerWidth * layerHeight];
                    ReadSingleChannel(payload, compression, header.Depth, layerWidth, layerHeight,
                        mask);
                    if (layer.MaskInverted)
                        for (int i = 0; i < mask.Length; i++)
                            mask[i] = (byte)(255 - mask[i]);
                }
            }
            reader.BaseStream.Position = end;
        }
    }

    /// <summary>Decode visible pixel layers as separate rasters, bottom-to-top.</summary>
    private static List<PsdLayerImage> ReadLayerImages(
        BinaryReader reader, PsdHeader header, List<LayerRecord> layers, byte[]? palette)
    {
        if (header.Mode is 7)
            throw new NotSupportedException("Multichannel PSD files are not supported yet.");

        var images = new List<PsdLayerImage>();
        int colorChannels = ColorChannelCount(header.Mode);

        foreach (var layer in layers)
        {
            int layerWidth = layer.Width;
            int layerHeight = layer.Height;
            bool render = !layer.EffectiveHidden && layer.SectionType == 0 &&
                          layerWidth > 0 && layerHeight > 0 &&
                          layer.EffectiveOpacity > 0 &&
                          (long)layerWidth * layerHeight <= MaxPixels;

            byte[][]? planes = render ? new byte[colorChannels][] : null;
            ReadLayerChannels(reader, header, layer, render, planes, out byte[]? alpha, out byte[]? mask);
            if (!render || planes is null || planes.Any(p => p is null)) continue;
            if (layer.MaskDisabled) mask = null;

            int left = Math.Max(0, layer.Left);
            int top = Math.Max(0, layer.Top);
            int right = Math.Min(header.Width, layer.Right);
            int bottom = Math.Min(header.Height, layer.Bottom);
            if (right <= left || bottom <= top) continue;

            int width = right - left;
            int height = bottom - top;
            var pixels = new byte[width * height * 4];

            for (int y = 0; y < height; y++)
            {
                int sourceRow = (top + y - layer.Top) * layerWidth - layer.Left;
                for (int x = 0; x < width; x++)
                {
                    int source = sourceRow + left + x;
                    int a = alpha?[source] ?? 255;
                    if (mask != null) a = a * mask[source] / 255;
                    if (a == 0) continue;

                    GetRgb(header.Mode, planes, source, palette, out byte r, out byte g, out byte b);
                    int destination = (y * width + x) * 4;
                    pixels[destination] = b;
                    pixels[destination + 1] = g;
                    pixels[destination + 2] = r;
                    pixels[destination + 3] = (byte)a;
                }
            }

            images.Add(new PsdLayerImage
            {
                Bitmap = CreateBitmap(width, height, pixels),
                X = left,
                Y = top,
                RectX = layer.Left,
                RectY = layer.Top,
                RectWidth = layerWidth,
                RectHeight = layerHeight,
                Name = layer.Name,
                Opacity = layer.EffectiveOpacity,
                BlendMode = layer.BlendKey,
                Text = layer.Text,
            });
        }

        return images;
    }

    private static void ReadSingleChannel(byte[] payload, int compression, int depth,
        int width, int height, byte[] target)
    {
        var reader = new BinaryReader(new MemoryStream(payload, writable: false), Encoding.ASCII,
            leaveOpen: false);
        try
        {
            var planes = new[] { target };
            ReadChannelPayloads(reader, 1, width, height, depth, compression, planes,
                payloadLimit: payload.Length);
        }
        finally
        {
            reader.Dispose();
        }
    }

    private static void CompositeLayer(byte[] canvas, int width, int height, LayerRecord layer,
        byte[][] planes, byte[]? alpha, byte[]? mask, byte[]? palette, int mode)
    {
        int layerWidth = layer.Width;
        int layerHeight = layer.Height;
        int left = Math.Max(0, layer.Left), top = Math.Max(0, layer.Top);
        int right = Math.Min(width, layer.Right), bottom = Math.Min(height, layer.Bottom);
        if (right <= left || bottom <= top) return;

        float opacity = layer.EffectiveOpacity;

        for (int y = top; y < bottom; y++)
        {
            int sourceY = y - layer.Top;
            for (int x = left; x < right; x++)
            {
                int sourceIndex = sourceY * layerWidth + (x - layer.Left);
                float a = alpha?[sourceIndex] ?? 255f;
                if (mask != null) a *= mask[sourceIndex] / 255f;
                a = a / 255f * opacity;
                if (a <= 0) continue;

                GetRgb(mode, planes, sourceIndex, palette, out byte sr, out byte sg, out byte sb);

                int destination = (y * width + x) * 4;
                float da = canvas[destination + 3] / 255f;
                float outA = a + da * (1 - a);
                if (outA <= 0) continue;

                float dr = canvas[destination + 2] / 255f;
                float dg = canvas[destination + 1] / 255f;
                float db = canvas[destination] / 255f;

                float br = Blend(layer.BlendKey, dr, sr / 255f);
                float bg = Blend(layer.BlendKey, dg, sg / 255f);
                float bb = Blend(layer.BlendKey, db, sb / 255f);

                canvas[destination] = ToByte((bb * a + db * da * (1 - a)) / outA);
                canvas[destination + 1] = ToByte((bg * a + dg * da * (1 - a)) / outA);
                canvas[destination + 2] = ToByte((br * a + dr * da * (1 - a)) / outA);
                canvas[destination + 3] = ToByte(outA);
            }
        }

        static byte ToByte(float value) =>
            (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);
    }

    private static void GetRgb(int mode, byte[][] planes, int index, byte[]? palette,
        out byte r, out byte g, out byte b)
    {
        if (mode == 4)
        {
            int c = planes[0][index], m = planes[1][index], y = planes[2][index], k = planes[3][index];
            r = (byte)((255 - c) * (255 - k) / 255);
            g = (byte)((255 - m) * (255 - k) / 255);
            b = (byte)((255 - y) * (255 - k) / 255);
            return;
        }

        if (mode == 3)
        {
            r = planes[0][index];
            g = planes[1][index];
            b = planes[2][index];
            return;
        }

        if (mode == 9)
        {
            LabToRgb(planes[0][index], planes[1][index], planes[2][index], out r, out g, out b);
            return;
        }

        if (mode == 2 && palette is { Length: >= 768 })
        {
            int paletteIndex = planes[0][index];
            r = palette[paletteIndex * 3];
            g = palette[paletteIndex * 3 + 1];
            b = palette[paletteIndex * 3 + 2];
            return;
        }

        r = g = b = planes[0][index];
    }

    private static float Blend(string key, float backdrop, float source)
    {
        return key switch
        {
            "mul " => backdrop * source,
            "scrn" => 1 - (1 - backdrop) * (1 - source),
            "over" => backdrop <= 0.5f
                ? 2 * backdrop * source
                : 1 - 2 * (1 - backdrop) * (1 - source),
            "dark" => MathF.Min(backdrop, source),
            "lite" => MathF.Max(backdrop, source),
            "diff" => MathF.Abs(backdrop - source),
            "smud" => backdrop + source - 2 * backdrop * source,
            "lddg" => MathF.Min(1, backdrop + source),
            "lbrn" => MathF.Max(0, backdrop + source - 1),
            "fsub" => MathF.Max(0, backdrop - source),
            "fdiv" => source <= 0 ? 1 : MathF.Min(1, backdrop / source),
            "div " => source >= 1 ? 1 : MathF.Min(1, backdrop / (1 - source)),
            "idiv" => source <= 0 ? 0 : 1 - MathF.Min(1, (1 - backdrop) / source),
            "hLit" => source <= 0.5f
                ? 2 * backdrop * source
                : 1 - 2 * (1 - backdrop) * (1 - source),
            "hShd" => backdrop <= 0.5f
                ? 2 * backdrop * source
                : 1 - 2 * (1 - backdrop) * (1 - source),
            "lLit" => MathF.Min(1, backdrop + 2 * source - 1),
            "lShd" => MathF.Max(0, backdrop + 2 * source - 1),
            _ => source,
        };
    }

    // ------------------------------------------------------------------
    // Primitive readers
    // ------------------------------------------------------------------

    private static int ReadInt16(BinaryReader reader)
    {
        Span<byte> buffer = stackalloc byte[2];
        reader.BaseStream.ReadExactly(buffer);
        return BinaryPrimitives.ReadInt16BigEndian(buffer);
    }

    private static int ReadUInt16(BinaryReader reader)
    {
        Span<byte> buffer = stackalloc byte[2];
        reader.BaseStream.ReadExactly(buffer);
        return BinaryPrimitives.ReadUInt16BigEndian(buffer);
    }

    private static int ReadInt32(BinaryReader reader)
    {
        Span<byte> buffer = stackalloc byte[4];
        reader.BaseStream.ReadExactly(buffer);
        return BinaryPrimitives.ReadInt32BigEndian(buffer);
    }

    private static string ReadAscii(BinaryReader reader, int count)
    {
        var bytes = ReadExact(reader, count);
        return Encoding.ASCII.GetString(bytes);
    }

    private static string ReadPascalString(BinaryReader reader, int padding)
    {
        int length = reader.ReadByte();
        var bytes = ReadExact(reader, length);
        int consumed = length + 1;
        int padded = (consumed + padding - 1) / padding * padding;
        Skip(reader, padded - consumed);
        return Encoding.ASCII.GetString(bytes);
    }

    private static byte[] ReadExact(BinaryReader reader, int count)
    {
        if (count < 0) throw new InvalidDataException("The PSD is damaged (bad length).");
        var buffer = new byte[count];
        reader.BaseStream.ReadExactly(buffer);
        return buffer;
    }

    private static void Skip(BinaryReader reader, long count)
    {
        if (count < 0) throw new InvalidDataException("The PSD is damaged (bad length).");
        reader.BaseStream.Position += count;
    }
}
