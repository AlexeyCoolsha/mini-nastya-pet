using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MiniNastya.App;
using Xunit;

namespace MiniNastya.Animation.Tests;

public sealed class ResourceTests
{
    [Theory]
    [InlineData(0.25, 80)]
    [InlineData(0.5, 40)]
    [InlineData(1.0, 20)]
    [InlineData(2.0, 10)]
    public void ClockScalesAnimationTimeAndDoesNotCatchUpAfterStopping(double speed, int boundaryMs)
    {
        RunSta(() =>
        {
            using var files = new PackFiles();
            files.WritePng("frame.png", 8, 8, (x, y) => (x + y, x != 0));
            files.Clip("idle", "loop", [Frame("animations/frame.png", 20), Frame("animations/frame.png", 40)]);
            files.Manifest("idle");
            var pack = CharacterPack.Load(files.Root);
            var player = new AnimationPlayer(pack.Clips);
            player.Request("idle", "test");
            var time = new ManualTime();
            using var clock = new AnimationClock(player, () => { }, time: time) { Speed = speed };
            clock.Start();
            time.Now = boundaryMs - 1;
            clock.Sync();
            Assert.Equal(0, player.Index);
            clock.Stop(preserveElapsed: true);
            time.Now += 3_600_000;
            clock.Start();
            clock.Sync();
            Assert.Equal(0, player.Index);
            time.Now++;
            clock.Sync();
            Assert.Equal(1, player.Index);
        });
    }

    [Fact]
    public void ReadsHundredsOfUniqueAtlasFramesAndUsesExplicitDurationBeforeFps()
    {
        RunSta(() =>
        {
            using var files = new PackFiles();
            files.WritePng("atlas.png", 256, 128, (x, y) => (x / 8 + y / 8 * 32, x % 8 != 0 && y % 8 != 0));
            var frames = Enumerable.Range(0, 512).Select(index => Frame("animations/atlas.png",
                index == 0 ? 13 : null, new { x = index % 32 * 8, y = index / 32 * 8, width = 8, height = 8 }));
            files.Clip("idle", "loop", frames);
            files.Manifest("idle");
            var pack = CharacterPack.Load(files.Root);
            Assert.Empty(pack.Diagnostics);
            var clip = pack.Clips["idle"];
            Assert.Equal(512, clip.UniqueFrames);
            Assert.Equal(13 + 511 * 40, clip.DurationMs);
            var player = new AnimationPlayer(pack.Clips);
            player.Request("idle", "test");
            player.Advance(clip.DurationMs * 102 - 1);
            Assert.Equal(511, player.Index);
            player.Advance(1);
            Assert.Equal(0, player.Index);
        });
    }

    [Fact]
    public void RejectsBrokenFramesInvalidGeometryAndDanglingLinksButKeepsValidClips()
    {
        RunSta(() =>
        {
            using var files = new PackFiles();
            files.WritePng("frame.png", 8, 8, (x, y) => (x + y, x != 0));
            files.WritePng("opaque.png", 8, 8, (x, y) => (x + y, true));
            File.WriteAllText(Path.Combine(files.Root, "animations", "invalid.png"), new string('x', 30));
            files.Clip("idle", "loop", [Frame("animations/frame.png")]);
            files.Clip("missing", "loop", [Frame("animations/gone.png")]);
            files.Clip("escape", "loop", [Frame("animations/../references/frame.png")]);
            files.Clip("bad_png", "loop", [Frame("animations/invalid.png")]);
            files.Clip("opaque", "loop", [Frame("animations/opaque.png")]);
            files.Clip("bad_anchor", "loop", [Frame("animations/frame.png", anchors: new { BodyAnchor = new[] { 4, 4 } })]);
            files.Clip("bad_atlas", "loop", [Frame("animations/frame.png",
                atlasRect: new { x = 4, y = 0, width = 8, height = 8 })]);
            files.Clip("bad_hitbox", "loop", [Frame("animations/frame.png",
                hitbox: new { body = new[] { new[] { 1, 1 }, [6, 6], [1, 6], [6, 1] } })]);
            files.Clip("bad_timing", "loop", [Frame("animations/frame.png", 0)]);
            files.Clip("dangling", "once", [Frame("animations/frame.png")], "missing");
            files.Clip("indirect", "once", [Frame("animations/frame.png")], "dangling");
            files.Clip("duplicate", "loop", [Frame("animations/frame.png")]);
            files.Manifest("idle", "missing", "escape", "bad_png", "opaque", "bad_anchor", "bad_atlas",
                "bad_hitbox", "bad_timing", "dangling", "indirect", "duplicate", "duplicate");
            var pack = CharacterPack.Load(files.Root);
            Assert.Equal("idle", pack.IdleId);
            Assert.Equal("idle", Assert.Single(pack.Clips).Key);
            Assert.Equal(11, pack.Diagnostics.Count);

            var idle = Path.Combine(files.Root, "animations", "frame.png");
            File.Delete(idle);
            pack = CharacterPack.Load(files.Root);
            Assert.Null(pack.IdleId);
            Assert.Empty(pack.Clips);
            Assert.Contains("Основная поза", pack.Diagnostics.Keys);
        });
    }

    [Fact]
    public void KeepsArtReviewClipsVisibleInPreviewButOutOfRuntimeTransitions()
    {
        RunSta(() =>
        {
            using var files = new PackFiles();
            files.WritePng("frame.png", 8, 8, (x, y) => (x + y, x != 0));
            files.Clip("idle", "loop", [Frame("animations/frame.png")]);
            files.Clip("run", "loop", [Frame("animations/frame.png")]);
            files.Clip("reaction", "once", [Frame("animations/frame.png", 30)], "run");
            files.Manifest("idle", "run", "reaction");
            files.Readiness("run");
            var pack = CharacterPack.Load(files.Root);
            Assert.Contains("run", pack.Clips.Keys);
            Assert.Contains("run", pack.ReviewOnly.Keys);
            Assert.DoesNotContain("run", pack.RuntimeClips.Keys);

            var runtime = new AnimationPlayer(pack.RuntimeClips);
            Assert.False(runtime.Request("run", "not approved"));
            Assert.True(runtime.Request("reaction", "approved"));
            Assert.Null(runtime.NextImage);
            runtime.Advance(100);
            Assert.True(runtime.Completed);
            Assert.Equal("reaction", runtime.Clip!.Id);

            var preview = new AnimationPlayer(pack.Clips);
            preview.Request("reaction", "preview");
            preview.Advance(100);
            Assert.Equal("run", preview.Clip!.Id);
        });
    }

    [Fact]
    public void DecodedCacheEvictsTheLeastRecentUnpinnedFrameAndCancelsPrefetch()
    {
        RunSta(() =>
        {
            using var files = new PackFiles();
            var images = Enumerable.Range(0, 10).Select(index =>
            {
                var name = $"frame-{index}.png";
                files.WritePng(name, 1024, 1024, (x, _) => (index, x != 0));
                return PngFrames.Inspect(Path.Combine(files.Root, "animations", name), null);
            }).ToArray();
            var cache = new FrameCache();
            using var surface = new FramePresentation(cache, message => throw new InvalidOperationException(message));
            BitmapSource? first = null;
            surface.Present(images[0], pixels => first = pixels);
            var early = cache.Acquire(images[1]);
            early.Pins--;
            for (var index = 2; index < 9; index++)
                cache.Warm(images[index]);
            Assert.Equal(FrameCache.Budget, cache.DecodedBytes);
            surface.Present(images[0], pixels => Assert.Same(first, pixels));
            var reloaded = cache.Acquire(images[1]);
            Assert.NotSame(early, reloaded);
            reloaded.Pins--;

            surface.Prefetch(images[9]);
            surface.Dispose();
            File.Delete(images[9].Path);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
            Assert.Equal(FrameCache.Budget, cache.DecodedBytes);
        });
    }

    private static object Frame(string image, int? durationMs = null, object? atlasRect = null,
        object? anchors = null, object? hitbox = null) => new
        {
            image, durationMs, atlasRect,
            anchors = anchors ?? new
            {
                BodyAnchor = new[] { 4, 4 },
                FootAnchor = new[] { 4, 7 },
                CenterOfMass = new[] { 4, 4 },
                HeadAnchor = new[] { 4, 1 }
            },
            hitbox = hitbox ?? new { body = new { x = 1, y = 1, width = 6, height = 7 } },
            renderOffset = new[] { 0, 0 }
        };

    private static void RunSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)), "STA test timed out.");
        failure?.Throw();
    }

    private sealed class ManualTime : TimeProvider
    {
        internal long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private sealed class PackFiles : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "MiniNastya-E03-" + Guid.NewGuid().ToString("N"));

        internal PackFiles()
        {
            Directory.CreateDirectory(Path.Combine(Root, "manifests"));
            Directory.CreateDirectory(Path.Combine(Root, "animations"));
        }

        internal void Manifest(params string[] ids) => Write("manifests/character.json", new
        {
            schemaVersion = 1, packId = "test-pack", displayName = "Test pack", pixelsPerDip = 2,
            defaultIdleClipId = "idle", clips = ids.Select(id => $"manifests/{id}.json")
        });

        internal void Clip(string id, string playback, IEnumerable<object> frames, string? nextClipId = null) =>
            Write($"manifests/{id}.json", new { id, playback, interruptPolicy = "restart", fps = 25, frames, nextClipId });

        internal void Readiness(string id) => Write("manifests/readiness.json", new
        {
            clips = new Dictionary<string, object> { [id] = new { state = "needs_rework", reason = "Test verdict" } }
        });

        private void Write(string path, object value) =>
            File.WriteAllText(Path.Combine(Root, path), JsonSerializer.Serialize(value));

        internal void WritePng(string name, int width, int height, Func<int, int, (int Value, bool Visible)> pixel)
        {
            var data = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var (value, visible) = pixel(x, y);
                    var index = (y * width + x) * 4;
                    data[index] = (byte)(value % 256);
                    data[index + 1] = (byte)(value / 256);
                    data[index + 3] = visible ? (byte)255 : (byte)0;
                }
            var image = BitmapSource.Create(width, height, 144, 144, PixelFormats.Bgra32, null, data, width * 4);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var stream = File.Create(Path.Combine(Root, "animations", name));
            png.Save(stream);
        }

        public void Dispose()
        {
            foreach (var directory in Directory.GetDirectories(Root))
            {
                foreach (var file in Directory.GetFiles(directory))
                    File.Delete(file);
                Directory.Delete(directory);
            }
            Directory.Delete(Root);
        }
    }
}
