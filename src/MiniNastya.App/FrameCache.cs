using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MiniNastya.App;

internal sealed class FrameCache
{
    internal const int Budget = 32 * 1024 * 1024;
    private readonly Dictionary<FrameImage, LinkedListNode<Entry>> entries = new();
    private readonly LinkedList<Entry> lru = new();

    internal int DecodedBytes { get; private set; }

    internal sealed class Entry(FrameImage image, BitmapSource pixels)
    {
        internal FrameImage Image { get; } = image;
        internal BitmapSource Pixels { get; } = pixels;
        internal int Bytes => Pixels.PixelWidth * Pixels.PixelHeight * 4;
        internal int Pins { get; set; }
    }

    internal Entry Acquire(FrameImage image)
    {
        var entry = GetOrLoad(image) ?? throw new InvalidOperationException("Недостаточно места в кэше кадров.");
        entry.Pins++;
        return entry;
    }

    internal void Warm(FrameImage image) => GetOrLoad(image);

    private Entry? GetOrLoad(FrameImage image)
    {
        if (entries.TryGetValue(image, out var hit))
        {
            lru.Remove(hit);
            lru.AddFirst(hit);
            return hit.Value;
        }

        var bytes = image.Region.Width * image.Region.Height * 4;
        while (DecodedBytes + bytes > Budget)
        {
            var victim = lru.Last;
            while (victim is not null && victim.Value.Pins != 0)
                victim = victim.Previous;
            if (victim is null)
                return null;
            lru.Remove(victim);
            entries.Remove(victim.Value.Image);
            DecodedBytes -= victim.Value.Bytes;
        }
        CharacterPack.EnsureRegularPath(image.Path);
        var entry = new Entry(image, PngFrames.Decode(image));
        entries.Add(image, lru.AddFirst(entry));
        DecodedBytes += entry.Bytes;
        return entry;
    }
}

internal sealed class FramePresentation(FrameCache cache, Action<string> resourceError) : IDisposable
{
    private FrameCache.Entry? active;
    internal BitmapSource? CurrentPixels => active?.Pixels;
    private DispatcherOperation? prefetch;
    private FrameImage? warmed;

    internal void Present(FrameImage image, Action<BitmapSource> publish)
    {
        if (active?.Image == image)
        {
            publish(active.Pixels);
            return;
        }
        var next = cache.Acquire(image);
        try
        {
            publish(next.Pixels);
        }
        catch
        {
            next.Pins--;
            throw;
        }
        if (active is not null)
            active.Pins--;
        active = next;
    }

    internal void Prefetch(FrameImage? image)
    {
        if (image == warmed)
            return;
        CancelPrefetch();
        if (image is null || image == active?.Image)
            return;
        warmed = image;
        prefetch = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            prefetch = null;
            try
            {
                cache.Warm(image);
            }
            catch (Exception exception) when (CharacterPack.IsResourceError(exception))
            {
                resourceError($"{image.Path}: {exception.Message}");
            }
        });
    }

    internal void CancelPrefetch()
    {
        prefetch?.Abort();
        prefetch = null;
        warmed = null;
    }

    public void Dispose()
    {
        CancelPrefetch();
        if (active is null)
            return;
        active.Pins--;
        active = null;
    }
}
