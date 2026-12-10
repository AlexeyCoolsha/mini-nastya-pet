using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiniNastya.App;

internal static class PngFrames
{
    internal const int FrameLimit = 8 * 1024 * 1024;
    private const int SourceLimit = 32 * 1024 * 1024;

    internal static (Int32Rect Region, byte[] Pixels) Read(string path, Int32Rect? region)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[24];
        stream.ReadExactly(header);
        if (stream.Length > SourceLimit ||
            !header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            !header[12..16].SequenceEqual("IHDR"u8))
            throw new InvalidDataException("Ожидается PNG размером до 32 MiB.");

        var width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
        var height = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
        if (width is <= 0 or > 4096 || height is <= 0 or > 4096 || (long)width * height * 4 > SourceLimit)
            throw new InvalidDataException("Размер декодированного PNG превышает допустимый предел.");
        var crop = region ?? new Int32Rect(0, 0, width, height);
        if (crop.X < 0 || crop.Y < 0 || crop.Width <= 0 || crop.Height <= 0 ||
            crop.X > width - crop.Width || crop.Y > height - crop.Height ||
            (long)crop.Width * crop.Height * 4 > FrameLimit)
            throw new InvalidDataException("Область кадра выходит за границы PNG или превышает 8 MiB.");

        stream.Position = 0;
        var source = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None)
            .Frames[0];
        if (source.PixelWidth != width || source.PixelHeight != height)
            throw new InvalidDataException("Размер PNG расходится с заголовком.");
        var converted = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        var stride = crop.Width * 4;
        var pixels = new byte[stride * crop.Height];
        converted.CopyPixels(crop, pixels, stride, 0);
        return (crop, pixels);
    }

    internal static FrameImage Inspect(string path, Int32Rect? region)
    {
        var (crop, pixels) = Read(path, region);
        var low = 255;
        var high = 0;
        for (var index = 3; index < pixels.Length; index += 4)
        {
            low = Math.Min(low, pixels[index]);
            high = Math.Max(high, pixels[index]);
        }
        if (high == 0 || low == 255)
            throw new InvalidDataException("Кадр должен содержать видимый силуэт и прозрачность.");
        return new FrameImage(path, crop,
            $"{crop.Width}x{crop.Height}:{Convert.ToHexString(SHA256.HashData(pixels))}");
    }

    internal static BitmapSource Decode(FrameImage image)
    {
        var (crop, pixels) = Read(image.Path, image.Region);
        var bitmap = BitmapSource.Create(crop.Width, crop.Height, 96, 96, PixelFormats.Pbgra32,
            null, pixels, crop.Width * 4);
        bitmap.Freeze();
        return bitmap;
    }
}
