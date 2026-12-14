using System.IO;
using System.Text.Json;
using System.Windows;

namespace MiniNastya.App;

internal sealed class CharacterPack
{
    private const long ManifestLimit = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly Dictionary<string, AnimationClip> clips = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> diagnostics = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> reviewOnly = new(StringComparer.Ordinal);

    internal IReadOnlyDictionary<string, AnimationClip> Clips => clips;
    internal IReadOnlyDictionary<string, AnimationClip> RuntimeClips { get; private set; } =
        new Dictionary<string, AnimationClip>();
    internal IReadOnlyDictionary<string, string> Diagnostics => diagnostics;
    internal IReadOnlyDictionary<string, string> ReviewOnly => reviewOnly;
    internal string? IdleId { get; private set; }
    internal double PixelsPerDip { get; private set; } = 1;
    internal string Root { get; private set; } = "";

    internal static CharacterPack Load(string? path)
    {
        var pack = new CharacterPack();
        try
        {
            pack.Root = Path.GetFullPath(path ?? FindLocalPack());
            pack.Read();
        }
        catch (Exception exception) when (IsResourceError(exception))
        {
            pack.diagnostics["Пакет"] = exception.Message;
        }
        return pack;
    }

    private static string FindLocalPack()
    {
        const string relative = "assets/characters/mini-nastya";
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
            for (var folder = new DirectoryInfo(start); folder is not null; folder = folder.Parent)
            {
                var path = Path.Combine(folder.FullName, relative);
                if (File.Exists(Path.Combine(path, "manifests/character.json")))
                    return path;
            }
        return Path.Combine(Environment.CurrentDirectory, relative);
    }

    private void Read()
    {
        var manifest = ReadJson<PackData>(Resolve("manifests/character.json", "manifests", ".json"));
        Require(manifest.SchemaVersion == 1 && IsId(manifest.PackId) && IsId(manifest.DefaultIdleClipId) &&
            !string.IsNullOrWhiteSpace(manifest.DisplayName) && double.IsFinite(manifest.PixelsPerDip) &&
            manifest.PixelsPerDip is >= 0.125 and <= 64 && manifest.Clips is { Length: > 0 },
            "Неподдерживаемая версия или некорректные поля пакета.");
        PixelsPerDip = manifest.PixelsPerDip;

        var images = new Dictionary<(string, Int32Rect?), FrameImage>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in manifest.Clips!)
        {
            var id = path ?? "(пустая ссылка)";
            try
            {
                var data = ReadJson<ClipData>(Resolve(path, "manifests", ".json"));
                Require(IsId(data.Id), "Некорректный ID клипа.");
                id = data.Id!;
                if (!ids.Add(id))
                {
                    clips.Remove(id);
                    throw new InvalidDataException("Повторяющийся ID клипа.");
                }
                clips.Add(id, ReadClip(id, data, images));
            }
            catch (Exception exception) when (IsResourceError(exception))
            {
                diagnostics[id] = exception.Message;
            }
        }

        // Removing a broken target can invalidate any of its dependents.
        bool removed;
        do
        {
            removed = false;
            foreach (var clip in clips.Values.ToArray())
            {
                try
                {
                    ValidateLinks(clip);
                }
                catch (InvalidDataException exception)
                {
                    clips.Remove(clip.Id);
                    diagnostics[clip.Id] = exception.Message;
                    removed = true;
                }
            }
        } while (removed);

        ReadReadiness();
        RuntimeClips = clips.Where(entry => !reviewOnly.ContainsKey(entry.Key))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        if (RuntimeClips.TryGetValue(manifest.DefaultIdleClipId!, out var idle) && idle.Loop)
            IdleId = idle.Id;
        else
            diagnostics["Основная поза"] = $"Недоступен циклический клип {manifest.DefaultIdleClipId}.";
    }

    private AnimationClip ReadClip(string id, ClipData data, Dictionary<(string, Int32Rect?), FrameImage> images)
    {
        Require((data.Playback is "loop" or "once") && data.Frames is { Length: > 0 } &&
            (data.Fps is null || double.IsFinite(data.Fps.Value) && data.Fps is > 0) &&
            (data.NextClipId is null || data.Playback == "once" && IsId(data.NextClipId)), "Некорректные поля клипа.");
        var policy = data.InterruptPolicy switch
        {
            "restart" => InterruptPolicy.Restart,
            "resume" => InterruptPolicy.Resume,
            "block" => InterruptPolicy.Block,
            _ => throw new InvalidDataException("Неизвестная политика прерывания.")
        };
        var frames = data.Frames!.Select((frame, index) =>
        {
            try
            {
                return ReadFrame(frame, data.Fps, images);
            }
            catch (Exception exception) when (IsResourceError(exception))
            {
                throw new InvalidDataException($"Кадр {index + 1} ({frame?.Image}): {exception.Message}", exception);
            }
        }).ToArray();
        var transitions = (data.Transitions ?? []).Select(ReadTransition).ToArray();
        Require(transitions.Select(transition => transition.TargetClipId).Distinct().Count() == transitions.Length,
            "Цель перехода объявлена несколько раз.");
        return new AnimationClip(id, data.Playback == "loop", data.Priority, policy, data.AllowMirror,
            data.NextClipId, transitions, frames);
    }

    private AnimationFrame ReadFrame(FrameData? data, double? fps, Dictionary<(string, Int32Rect?), FrameImage> images)
    {
        if (data is null)
            throw new InvalidDataException("Отсутствуют метаданные кадра.");
        var duration = data.DurationMs ?? 1000 / fps ?? 0;
        Require(double.IsFinite(duration) && duration is >= 1 and <= 600_000,
            "Длительность кадра должна быть от 1 до 600 000 мс.");
        Require(data.PreviewAngleDegrees is null or >= -360 and <= 360,
            "Угол предпросмотра кадра должен быть от −360 до 360 градусов.");
        var offset = ReadPoint(data.RenderOffset);

        var path = Resolve(data.Image, "animations", ".png");
        Int32Rect? region = data.AtlasRect is null ? null : ReadAtlasRect(data.AtlasRect.Value);
        var key = (path, region);
        if (!images.TryGetValue(key, out var image))
        {
            image = PngFrames.Inspect(path, region);
            images.Add(key, image);
        }
        var (anchors, hitbox) = ReadGeometry(data.Anchors, data.Hitbox, image.Region);
        Require(data.PreviewAngleDegrees is null || anchors.ContainsKey("GrabAnchor"),
            "Кадру вращения нужна привязка GrabAnchor.");
        var events = (data.Events ?? []).Select(ReadEvent).ToArray();
        return new AnimationFrame(image, duration, anchors, hitbox, offset, events, data.PreviewAngleDegrees);
    }

    internal static (Dictionary<string, Point> Anchors, Dictionary<string, Point[]> Hitbox)
        ReadGeometry(JsonElement anchors, JsonElement hitbox, Int32Rect region)
    {
        Require(anchors.ValueKind == JsonValueKind.Object && hitbox.ValueKind == JsonValueKind.Object,
            "Требуются объекты anchors и hitbox.");
        var points = anchors.EnumerateObject().ToDictionary(prop => prop.Name, prop => ReadPoint(prop.Value));
        Require(points.ContainsKey("BodyAnchor") && points.ContainsKey("FootAnchor") &&
            points.ContainsKey("CenterOfMass") && points.ContainsKey("HeadAnchor"), "Отсутствует обязательная привязка.");
        var areas = hitbox.EnumerateObject().ToDictionary(prop => prop.Name, prop => ReadArea(prop.Value));
        Require(points.Values.All(Inside) && areas.Values.All(area => area.All(Inside)),
            "Привязка или область выходит за границы кадра.");
        if (areas.ContainsKey("collar"))
            Require(points.ContainsKey("CollarAnchor"), "Области воротника требуется CollarAnchor.");
        return (points, areas);

        bool Inside(Point point) => point.X >= 0 && point.X <= region.Width && point.Y >= 0 && point.Y <= region.Height;
    }

    private static Point[] ReadArea(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            var polygon = value.EnumerateArray().Select(ReadPoint).ToArray();
            Require(polygon.Length is >= 3 and <= 256 && polygon.Distinct().Count() == polygon.Length,
                "Некорректный полигон (от 3 до 256 разных вершин).");
            // A simple polygon cannot have intersecting non-adjacent edges.
            for (var i = 0; i < polygon.Length; i++)
                for (var j = i + 2; j < polygon.Length; j++)
                    if (i != 0 || j != polygon.Length - 1)
                        Require(!Intersects(polygon[i], polygon[(i + 1) % polygon.Length],
                            polygon[j], polygon[(j + 1) % polygon.Length]), "Стороны полигона пересекаются.");
            Require(Math.Abs(polygon.Select((point, index) =>
                Vector.CrossProduct((Vector)point, (Vector)polygon[(index + 1) % polygon.Length])).Sum()) > 0,
                "У полигона нулевая площадь.");
            return polygon;
        }

        var x = value.GetProperty("x").GetDouble();
        var y = value.GetProperty("y").GetDouble();
        var width = value.GetProperty("width").GetDouble();
        var height = value.GetProperty("height").GetDouble();
        Require(width > 0 && height > 0, "Некорректный прямоугольник области.");
        return [new(x, y), new(x + width, y), new(x + width, y + height), new(x, y + height)];
    }

    private static bool Intersects(Point a, Point b, Point c, Point d)
    {
        if (Math.Max(a.X, b.X) < Math.Min(c.X, d.X) || Math.Max(c.X, d.X) < Math.Min(a.X, b.X) ||
            Math.Max(a.Y, b.Y) < Math.Min(c.Y, d.Y) || Math.Max(c.Y, d.Y) < Math.Min(a.Y, b.Y))
            return false;
        return Math.Sign(Vector.CrossProduct(b - a, c - a)) * Math.Sign(Vector.CrossProduct(b - a, d - a)) <= 0 &&
            Math.Sign(Vector.CrossProduct(d - c, a - c)) * Math.Sign(Vector.CrossProduct(d - c, b - c)) <= 0;
    }

    private static Point ReadPoint(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 2, "Ожидается точка [x, y].");
        var point = new Point(value[0].GetDouble(), value[1].GetDouble());
        Require(Math.Abs(point.X) <= 8192 && Math.Abs(point.Y) <= 8192, "Координаты выходят за допустимые пределы.");
        return point;
    }

    private static Int32Rect ReadAtlasRect(JsonElement value) => new(value.GetProperty("x").GetInt32(),
        value.GetProperty("y").GetInt32(), value.GetProperty("width").GetInt32(), value.GetProperty("height").GetInt32());

    private static FrameEvent ReadEvent(EventData? data)
    {
        var type = data?.Type switch
        {
            "FootContact" => FrameEventType.FootContact,
            "InterruptPoint" => FrameEventType.InterruptPoint,
            "PropAttach" => FrameEventType.PropAttach,
            _ => throw new InvalidDataException("Неизвестный тип события кадра.")
        };
        Require(type != FrameEventType.InterruptPoint || IsId(data!.Name), "Маркеру требуется ID.");
        return new FrameEvent(type, data!.Name);
    }

    private static ClipTransition ReadTransition(TransitionData? data)
    {
        Require(IsId(data?.TargetClipId) && data!.EntryFrame >= 0, "Некорректная цель или точка входа перехода.");
        var exit = data!.Exit switch
        {
            "immediate" => ExitPoint.Immediate,
            "marker" when IsId(data.Marker) => ExitPoint.Marker,
            "end" => ExitPoint.End,
            _ => throw new InvalidDataException("Некорректная точка выхода перехода.")
        };
        return new ClipTransition(data.TargetClipId!, exit, data.Marker, data.EntryFrame, data.Anchor ?? "Ground");
    }

    private void ValidateLinks(AnimationClip clip)
    {
        if (clip.NextClipId is { } next)
            Require(clips.ContainsKey(next), $"Недоступен следующий клип {next}.");
        foreach (var transition in clip.Transitions)
        {
            Require(transition.TargetClipId != clip.Id && clips.TryGetValue(transition.TargetClipId, out _),
                $"Недоступна цель перехода {transition.TargetClipId}.");
            var target = clips[transition.TargetClipId];
            Require(transition.EntryFrame < target.Frames.Length, $"Некорректная точка входа в {target.Id}.");
            if (transition.Anchor != "Ground")
                Require(clip.Frames.All(frame => frame.Anchors.ContainsKey(transition.Anchor)) &&
                    target.Frames[transition.EntryFrame].Anchors.ContainsKey(transition.Anchor),
                    $"Для перехода в {target.Id} отсутствует привязка {transition.Anchor}.");
            if (transition.Exit == ExitPoint.Marker)
                Require(clip.Frames.Any(frame => frame.Events.Any(frameEvent =>
                    frameEvent.Type == FrameEventType.InterruptPoint && frameEvent.Name == transition.Marker)),
                    $"Отсутствует маркер выхода {transition.Marker}.");
        }
    }

    private void ReadReadiness()
    {
        if (!File.Exists(Path.Combine(Root, "manifests/readiness.json")))
            return;
        try
        {
            var data = ReadJson<JsonElement>(Resolve("manifests/readiness.json", "manifests", ".json"));
            foreach (var prop in data.GetProperty("clips").EnumerateObject())
            {
                var state = prop.Value.GetProperty("state").GetString();
                var reason = prop.Value.TryGetProperty("reason", out var value) ? value.GetString() : null;
                if (clips.ContainsKey(prop.Name))
                {
                    if (state is "needs_rework" or "candidate" or "missing")
                    {
                        var status = state == "needs_rework" ? "Требует переработки" : "Требует приёмки";
                        reviewOnly[prop.Name] = reason is null ? status : $"{status}. {reason}";
                        diagnostics[prop.Name] = reviewOnly[prop.Name];
                    }
                }
                else
                    diagnostics.TryAdd(prop.Name, reason ?? $"Клип отсутствует в реестре ({state}).");
            }
        }
        catch (Exception exception) when (IsResourceError(exception))
        {
            diagnostics["Список готовности"] = exception.Message;
        }
    }

    private string Resolve(string? relative, string folder, string extension)
    {
        var parts = relative?.Split('/', '\\');
        Require(parts is { Length: >= 2 } && parts[0] == folder &&
            parts.All(part => part.Length > 0 && part is not ("." or "..") &&
                part[^1] is not (' ' or '.') && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0) &&
            string.Equals(Path.GetExtension(relative), extension, StringComparison.OrdinalIgnoreCase),
            $"Недопустимый путь ресурса {relative}.");
        var path = Path.Combine(Root, Path.Combine(parts!));
        EnsureRegularPath(path);
        return path;
    }

    internal static void EnsureRegularPath(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            Require((File.GetAttributes(current) & FileAttributes.ReparsePoint) == 0,
                $"Ссылка файловой системы в пути ресурса {path}.");
    }

    private static T ReadJson<T>(string path)
    {
        using var stream = File.OpenRead(path);
        Require(stream.Length <= ManifestLimit, "Манифест превышает 16 MiB.");
        return JsonSerializer.Deserialize<T>(stream, JsonOptions) ?? throw new InvalidDataException("Пустой манифест.");
    }

    private static bool IsId(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-');

    internal static bool IsResourceError(Exception exception) => exception is IOException or InvalidDataException or
        UnauthorizedAccessException or JsonException or ArgumentException or FormatException or InvalidOperationException or
        NotSupportedException or KeyNotFoundException or OverflowException or System.Runtime.InteropServices.COMException;

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }

    private sealed record PackData(int SchemaVersion, string? PackId, string? DisplayName, double PixelsPerDip,
        string? DefaultIdleClipId, string?[]? Clips);
    private sealed record ClipData(string? Id, string? Playback, double? Fps, int Priority, string? InterruptPolicy,
        bool AllowMirror, string? NextClipId, TransitionData?[]? Transitions, FrameData?[]? Frames);
    private sealed record FrameData(string? Image, JsonElement? AtlasRect, double? DurationMs, JsonElement Anchors,
        JsonElement Hitbox, JsonElement RenderOffset, EventData?[]? Events, double? PreviewAngleDegrees);
    private sealed record TransitionData(string? TargetClipId, string? Exit, string? Marker, int EntryFrame, string? Anchor);
    private sealed record EventData(string? Type, string? Name);
}
