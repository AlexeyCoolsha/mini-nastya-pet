using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using static MiniNastya.App.NativeMethods;

namespace MiniNastya.App;

internal sealed class LayerBitmap : IDisposable
{
    private nint deviceContext;
    private nint bitmap;
    private nint previousBitmap;
    private nint bits;

    internal LayerBitmap(BitmapSource pixels)
    {
        Size = new Size(pixels.PixelWidth, pixels.PixelHeight);
        deviceContext = CreateCompatibleDC(0);
        if (deviceContext == 0)
            throw Failure(nameof(CreateCompatibleDC));

        try
        {
            var info = new BitmapInfo
            {
                HeaderSize = 40,
                Width = Size.Width,
                Height = -Size.Height,
                Planes = 1,
                BitCount = 32
            };
            bitmap = CreateDIBSection(deviceContext, ref info, 0, out bits, 0, 0);
            if (bitmap == 0)
                throw Failure(nameof(CreateDIBSection));

            previousBitmap = SelectObject(deviceContext, bitmap);
            if (previousBitmap == 0 || previousBitmap == -1)
                throw Failure(nameof(SelectObject));

            CopyFrom(pixels);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal Size Size { get; }
    internal nint DeviceContext => deviceContext;

    internal void CopyFrom(BitmapSource pixels)
    {
        var stride = Size.Width * 4;
        pixels.CopyPixels(System.Windows.Int32Rect.Empty, bits, stride * Size.Height, stride);
    }

    public void Dispose()
    {
        if (deviceContext == 0)
            return;

        if (previousBitmap != 0 && previousBitmap != -1)
            SelectObject(deviceContext, previousBitmap);
        if (bitmap != 0)
            DeleteObject(bitmap);
        DeleteDC(deviceContext);
        deviceContext = 0;
    }
}
