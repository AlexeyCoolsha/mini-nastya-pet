using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MiniNastya.Core.Physics;

namespace MiniNastya.App;

internal sealed class AnimationPreview : Window
{
    private readonly CharacterPack pack;
    private readonly AnimationPlayer player;
    private readonly AnimationClock clock;
    private readonly FramePresentation presentation;
    private readonly ComboBox clips = new() { MinWidth = 142 };
    private readonly ComboBox target = new() { MinWidth = 142 };
    private readonly ComboBox speeds = new() { ItemsSource = new[] { "0.25×", "0.5×", "1×", "2×" }, SelectedIndex = 2 };
    private readonly ComboBox zoom = new() { ItemsSource = new[] { "50%", "100%", "150%", "200%" }, SelectedIndex = 2 };
    private readonly CheckBox overlays = new() { Content = "Привязки и области", IsChecked = true };
    private readonly CheckBox mirror = new() { Content = "Отразить" };
    private readonly CheckBox follow = new() { Content = "Следовать nextClipId" };
    private readonly Slider reactionRate = new()
    {
        Minimum = -2, Maximum = 2, Value = 0.8, Width = 145, TickFrequency = 0.2, IsSnapToTickEnabled = true
    };
    private readonly TextBlock reactionRateText = new();
    private readonly FrameworkElement reactionControls;
    private readonly Slider contactAngle = new()
    {
        Minimum = -180, Maximum = 180, Width = 145, TickFrequency = 15, IsSnapToTickEnabled = true
    };
    private readonly TextBlock contactAngleText = new() { Text = "0°" };
    private readonly FrameworkElement contactControls;
    private readonly TextBlock metrics = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock artReview = new()
    {
        TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkRed, Visibility = Visibility.Collapsed
    };
    private readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkRed };
    private readonly TextBox geometry = new()
    {
        AcceptsReturn = true, AcceptsTab = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new FontFamily("Consolas"), MinHeight = 120, TextWrapping = TextWrapping.Wrap
    };
    private readonly PreviewCanvas canvas = new();
    private readonly Dictionary<AnimationFrame, AnimationFrame> edits = new();
    private readonly Button play;
    private readonly TabControl tabs = new();
    private readonly TabItem physicsTab = new() { Header = "Физика" };
    private PhysicsPreview? physics;
    private AnimationFrame? editedFrame;
    private bool isPlaying;
    private bool suspended;
    private bool selecting;
    private bool changingMirror;
    private double reactionDegrees;
    private long? reactionTimestamp;

    internal AnimationPreview(CharacterPack pack, FrameCache cache, string? resourceError)
    {
        this.pack = pack;
        player = new AnimationPlayer(pack.Clips) { FollowNext = false };
        clock = new AnimationClock(player, RenderPose, emitEvents: false);
        presentation = new FramePresentation(cache, ShowResourceError);

        Title = "Mini Nastya — предпросмотр анимаций";
        Width = 1090;
        Height = 740;
        MinWidth = 760;
        MinHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(244, 241, 238));
        FontSize = 14;

        var ids = pack.Clips.Keys.Order(StringComparer.Ordinal).ToArray();
        clips.ItemsSource = ids;
        target.ItemsSource = ids;
        clips.IsEnabled = target.IsEnabled = ids.Length > 0;
        AutomationProperties.SetName(clips, "Клип");
        AutomationProperties.SetName(target, "Клип назначения");
        AutomationProperties.SetName(speeds, "Скорость");
        AutomationProperties.SetName(zoom, "Масштаб");
        AutomationProperties.SetName(reactionRate, "Вращение для проверки реакции, оборотов в секунду");
        AutomationProperties.SetName(contactAngle, "Угол тела в полёте и при контакте, градусы");
        AutomationProperties.SetName(geometry, "Привязки и области кадра в JSON");
        play = MakeButton("Воспроизвести", Toggle);
        var controls = Row(Label("Клип"), clips, play,
            MakeButton("◀ Кадр", () => Step(-1)), MakeButton("Кадр ▶", () => Step(1)),
            Label("Скорость"), speeds, Label("Масштаб"), zoom);
        controls.IsEnabled = ids.Length > 0;
        var transitions = Row(Label("Назначение"), target, MakeButton("Запросить переход", Transition), follow);
        transitions.IsEnabled = ids.Length > 0;

        var editor = new DockPanel { LastChildFill = true, Margin = new Thickness(14, 0, 0, 0) };
        AddDocked(editor, Label("Геометрия кадра · px"), Dock.Top);
        AddDocked(editor, detail, Dock.Top);
        AddDocked(editor, message, Dock.Top);
        AddDocked(editor, Row(MakeButton("Применить к просмотру", ApplyGeometry),
            MakeButton("Сбросить", ResetGeometry)), Dock.Bottom);
        editor.Children.Add(geometry);
        editor.IsEnabled = ids.Length > 0;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(345) });
        grid.Children.Add(canvas);
        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);

        var layout = new DockPanel { Margin = new Thickness(16) };
        reactionControls = Row(Label("Вращение реакции"), reactionRate, reactionRateText);
        reactionControls.Visibility = Visibility.Collapsed;
        reactionRateText.Text = FormatReactionRate(reactionRate.Value);
        contactControls = Row(Label("Угол тела"), contactAngle, contactAngleText);
        contactControls.Visibility = Visibility.Collapsed;
        AddDocked(layout, controls, Dock.Top);
        AddDocked(layout, transitions, Dock.Top);
        AddDocked(layout, reactionControls, Dock.Top);
        AddDocked(layout, contactControls, Dock.Top);
        AddDocked(layout, Row(overlays, mirror), Dock.Top);
        AddDocked(layout, metrics, Dock.Top);
        AddDocked(layout, artReview, Dock.Top);
        var issues = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 220,
            Text = string.Join(Environment.NewLine, pack.Diagnostics.OrderBy(entry => entry.Key)
                .Select(entry => $"{entry.Key} — {entry.Value}"))
        };
        var issueBox = new Expander
        {
            Header = $"Диагностика ресурсов ({pack.Diagnostics.Count})", Content = issues, Margin = new Thickness(0, 8, 0, 0),
            IsExpanded = pack.IdleId is null
        };
        AddDocked(layout, issueBox, Dock.Bottom);
        layout.Children.Add(grid);
        tabs.Items.Add(new TabItem { Header = "Анимации", Content = layout });
        tabs.Items.Add(physicsTab);
        tabs.SelectionChanged += (_, args) =>
        {
            if (args.Source == tabs)
            {
                if (tabs.SelectedItem == physicsTab && physics is null)
                {
                    physics = new PhysicsPreview(pack, cache);
                    physicsTab.Content = physics;
                }
                UpdateClock();
            }
        };
        Content = tabs;

        clips.SelectionChanged += (_, _) =>
        {
            if (!selecting && clips.SelectedItem is string id)
            {
                Pause();
                player.Seek(id, 0);
                reactionDegrees = 0;
                RenderPose();
            }
        };
        speeds.SelectionChanged += (_, _) =>
        {
            clock.Sync();
            clock.Speed = new[] { 0.25, 0.5, 1.0, 2.0 }[speeds.SelectedIndex];
            clock.Schedule();
        };
        zoom.SelectionChanged += (_, _) => RenderPose();
        reactionRate.ValueChanged += (_, change) =>
        {
            AdvanceReactionAngle(change.OldValue, reactionTimestamp.HasValue);
            reactionRateText.Text = FormatReactionRate(change.NewValue);
            RenderPose();
        };
        contactAngle.ValueChanged += (_, change) =>
        {
            contactAngleText.Text = $"{change.NewValue:0}°";
            RenderPose();
        };
        overlays.Click += (_, _) => RenderPose();
        mirror.Click += (_, _) => { if (!changingMirror) RenderPose(); };
        follow.Click += (_, _) => player.FollowNext = follow.IsChecked == true;
        StateChanged += (_, _) => UpdateClock();
        Activated += (_, _) => physics?.SetWindowFocused(true);
        Deactivated += (_, _) => physics?.SetWindowFocused(false);
        Closed += (_, _) =>
        {
            clock.Dispose();
            canvas.Clear();
            presentation.Dispose();
            physics?.Dispose();
        };
        clips.SelectedItem = pack.IdleId ?? ids.FirstOrDefault();
        target.SelectedItem = ids.FirstOrDefault(id => id != pack.IdleId);
        if (resourceError is not null)
            ShowResourceError(resourceError);
        if (ids.Length == 0)
            metrics.Text = $"Доступных клипов нет. Пакет: {pack.Root}";
    }

    internal void SetSystemPaused(bool value)
    {
        suspended = value;
        UpdateClock();
    }

    internal void Measure(MotionProbe probe) => physics?.Measure(probe);

    internal void SelectPhysics() => tabs.SelectedItem = physicsTab;

    private void UpdateClock()
    {
        var unavailable = suspended || WindowState == WindowState.Minimized;
        physics?.SetSystemPaused(unavailable || tabs.SelectedItem != physicsTab);
        if (unavailable || tabs.SelectedItem == physicsTab)
        {
            AdvanceReactionAngle(reactionRate.Value, false);
            clock.Stop(preserveElapsed: true);
            canvas.Clear();
            presentation.Dispose();
            return;
        }
        if (isPlaying)
            clock.Start();
        RenderPose();
    }

    private void Toggle()
    {
        if (player.Clip is not { } clip)
            return;
        if (isPlaying)
        {
            Pause();
            RenderPose();
            return;
        }
        if (player.Completed)
            player.Seek(clip.Id, 0);
        isPlaying = true;
        play.Content = "Пауза";
        UpdateClock();
    }

    private void Pause()
    {
        AdvanceReactionAngle(reactionRate.Value, false);
        isPlaying = false;
        clock.Stop(preserveElapsed: true);
        play.Content = "Воспроизвести";
    }

    private void Step(int direction)
    {
        Pause();
        if (player.Clip is not { } clip)
            return;
        var index = player.Index + direction;
        index = clip.Loop ? (index + clip.Frames.Length) % clip.Frames.Length :
            Math.Clamp(index, 0, clip.Frames.Length - 1);
        player.Seek(clip.Id, index);
        RenderPose();
    }

    private void Transition()
    {
        clock.Sync();
        if (target.SelectedItem is not string id || !player.Request(id, "Запрос из предпросмотра"))
        {
            message.Text = "Переход отклонён правилами текущего клипа.";
            return;
        }
        message.Text = player.HasPendingTransition ? "Ожидается маркер или конец клипа." : "";
        if (!isPlaying)
            Toggle();
        else
        {
            clock.Schedule();
            RenderPose();
        }
    }

    private void RenderPose()
    {
        if (suspended || WindowState == WindowState.Minimized || tabs.SelectedItem == physicsTab ||
            player.Clip is not { } clip || player.Frame is not { } original)
            return;
        if (player.Completed && isPlaying)
            Pause();
        if (!Equals(clips.SelectedItem, clip.Id))
        {
            selecting = true;
            clips.SelectedItem = clip.Id;
            selecting = false;
        }
        changingMirror = true;
        mirror.IsEnabled = clip.AllowMirror;
        if (!clip.AllowMirror)
            mirror.IsChecked = false;
        changingMirror = false;

        var frame = edits.GetValueOrDefault(original, original);
        var reaction = IsSpinReaction(clip.Id);
        var contactArt = IsContactArt(clip.Id);
        reactionControls.Visibility = reaction ? Visibility.Visible : Visibility.Collapsed;
        contactControls.Visibility = contactArt ? Visibility.Visible : Visibility.Collapsed;
        AdvanceReactionAngle(reactionRate.Value, reaction && isPlaying);
        try
        {
            var scale = new[] { 0.5, 1.0, 1.5, 2.0 }[zoom.SelectedIndex] / pack.PixelsPerDip;
            var support = "Ground";
            var offset = player.GroundOffset * scale;
            if ((contactArt || reaction || frame.PreviewAngleDegrees is not null) &&
                pack.Clips.TryGetValue("drag_idle", out var hanging))
            {
                var attachment = contactArt ? "CenterOfMass" : "GrabAnchor";
                if (frame.Anchors.ContainsKey(attachment) &&
                    hanging.Frames[0].Anchors.TryGetValue(attachment, out var neutralAttachment))
                {
                    support = attachment;
                    offset += (neutralAttachment - hanging.Frames[0].Ground) * scale;
                }
            }
            else if ((clip.Id.StartsWith("drag_swing_", StringComparison.Ordinal) ||
                 clip.Id is "drag_laugh" or "drag_relax" or "drag_kick_legs" or "drag_reach_arms") &&
                clip.Frames[0].Anchors.TryGetValue("GrabAnchor", out var neutralGrip) &&
                frame.Anchors.ContainsKey("GrabAnchor"))
            {
                support = "GrabAnchor";
                offset += (neutralGrip - clip.Frames[0].Ground) * scale;
            }
            var angle = contactArt ? contactAngle.Value : reaction ? reactionDegrees : PreviewAngle(clip, frame);
            presentation.Present(frame.Image, pixels => canvas.SetPose(pixels, frame, scale,
                offset, support, mirror.IsChecked == true, overlays.IsChecked == true, angle));
            if (isPlaying)
            {
                presentation.Prefetch(player.NextImage);
                if ((reaction && reactionRate.Value != 0 || frame.PreviewAngleDegrees is not null) && !player.Completed)
                    clock.Invalidate();
            }
            else
                presentation.CancelPrefetch();
        }
        catch (Exception exception) when (CharacterPack.IsResourceError(exception))
        {
            ShowResourceError(exception.Message);
            return;
        }

        var mode = clip.Loop ? "цикл" : "один проход";
        metrics.Text = $"{clip.Id} · {mode} · {clip.UniqueFrames} уник. / {clip.Frames.Length} поз. · " +
            $"{clip.DurationMs:0.##} мс · {clip.Frames.Length * 1000 / clip.DurationMs:0.##} FPS";
        artReview.Visibility = pack.ReviewOnly.TryGetValue(clip.Id, out var review) ? Visibility.Visible : Visibility.Collapsed;
        artReview.Text = review ?? "";
        detail.Text = $"Кадр {player.Index + 1}/{clip.Frames.Length} · {frame.DurationMs:0.##} мс · " +
            $"{frame.Image.Region.Width} × {frame.Image.Region.Height} px\n" +
            System.IO.Path.GetRelativePath(pack.Root, frame.Image.Path);
        if (player.HasPendingTransition)
            detail.Text += "\nОжидается точка выхода";
        if (editedFrame != original)
        {
            editedFrame = original;
            WriteGeometry(frame);
        }
    }

    private static bool IsSpinReaction(string id) =>
        id is "drag_spin_laugh" or "drag_spin_dizzy_light" or "drag_spin_dizzy" or "drag_spin_dizzy_high";

    private static bool IsContactArt(string id) =>
        id is "release_collar" or "release_airborne" or "release_spin" or "fall" or "fall_fast" or "fall_spin" ||
        id.StartsWith("land_", StringComparison.Ordinal);

    private static string FormatReactionRate(double value) => $"{value:0.0} об/с";

    private void AdvanceReactionAngle(double rate, bool running)
    {
        var now = Stopwatch.GetTimestamp();
        if (reactionTimestamp is { } previous)
            reactionDegrees = (reactionDegrees + Stopwatch.GetElapsedTime(previous, now).TotalSeconds * 360 * rate) % 360;
        reactionTimestamp = running ? now : null;
    }

    private double PreviewAngle(AnimationClip clip, AnimationFrame frame)
    {
        if (frame.PreviewAngleDegrees is not { } degrees)
            return 0;
        if (player.Completed)
            return degrees;
        var index = player.Index + 1;
        var following = index < clip.Frames.Length ? clip.Frames[index] : clip.Loop ? clip.Frames[0] : null;
        var next = following?.PreviewAngleDegrees ?? degrees;
        return degrees + Math.IEEERemainder(next - degrees, 360) * (1 - player.RemainingMs / frame.DurationMs);
    }

    private void ApplyGeometry()
    {
        Pause();
        if (editedFrame is not { } frame)
            return;
        try
        {
            using var json = JsonDocument.Parse(geometry.Text);
            var (anchors, hitbox) = CharacterPack.ReadGeometry(json.RootElement.GetProperty("anchors"),
                json.RootElement.GetProperty("hitbox"), frame.Image.Region);
            if ((frame.PreviewAngleDegrees is not null || player.Clip is { } clip && IsSpinReaction(clip.Id)) &&
                !anchors.ContainsKey("GrabAnchor"))
                throw new InvalidDataException("Кадру вращения нужна привязка GrabAnchor.");
            edits[frame] = frame with { Anchors = anchors, Hitbox = hitbox };
            message.Text = "";
            RenderPose();
        }
        catch (Exception exception) when (CharacterPack.IsResourceError(exception))
        {
            message.Text = exception.Message;
        }
    }

    private void ResetGeometry()
    {
        Pause();
        if (editedFrame is not { } frame)
            return;
        edits.Remove(frame);
        message.Text = "";
        WriteGeometry(frame);
        RenderPose();
    }

    private void WriteGeometry(AnimationFrame frame)
    {
        geometry.Text = "{\n  \"anchors\": {\n" + Lines(frame.Anchors.Select(entry =>
            (entry.Key, JsonSerializer.Serialize(new[] { entry.Value.X, entry.Value.Y })))) +
            "\n  },\n  \"hitbox\": {\n" + Lines(frame.Hitbox.Select(entry =>
                (entry.Key, JsonSerializer.Serialize(entry.Value.Select(point => new[] { point.X, point.Y }))))) +
            "\n  }\n}";

        static string Lines(IEnumerable<(string Name, string Value)> entries) =>
            string.Join(",\n", entries.Select(entry => $"    {JsonSerializer.Serialize(entry.Name)}: {entry.Value}"));
    }

    internal void ShowResourceError(string error)
    {
        Pause();
        canvas.Clear();
        presentation.Dispose();
        message.Text = error;
    }

    private static Button MakeButton(string caption, Action action)
    {
        var button = new Button { Content = caption, Padding = new Thickness(9, 3, 9, 3) };
        button.Click += (_, _) => action();
        return button;
    }

    private static TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };

    private static WrapPanel Row(params FrameworkElement[] controls)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        foreach (var control in controls)
        {
            control.Margin = new Thickness(0, 0, 8, 4);
            row.Children.Add(control);
        }
        return row;
    }

    private static void AddDocked(DockPanel panel, UIElement child, Dock edge)
    {
        DockPanel.SetDock(child, edge);
        panel.Children.Add(child);
    }

    internal sealed class PreviewCanvas : FrameworkElement
    {
        private static readonly Brush Background = new SolidColorBrush(Color.FromRgb(35, 38, 45));
        private static readonly Pen Support = new(Brushes.MediumTurquoise, 1);
        private static readonly Pen Area = new(Brushes.Goldenrod, 1);
        private BitmapSource? pixels;
        private AnimationFrame? frame;
        private Vector offset;
        private string support = "Ground";
        private double scale;
        private double angle;
        private bool mirrored;
        private bool overlay;

        internal void SetPose(BitmapSource bitmap, AnimationFrame pose, double zoom, Vector placementOffset,
            string supportAnchor, bool mirror, bool debug, double degrees)
        {
            pixels = bitmap;
            frame = pose;
            offset = placementOffset;
            support = supportAnchor;
            scale = zoom;
            angle = degrees;
            mirrored = mirror;
            overlay = debug;
            InvalidateVisual();
        }

        internal void Clear()
        {
            pixels = null;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawing)
        {
            var viewport = new Rect(RenderSize);
            drawing.DrawRectangle(Background, null, viewport);
            if (frame is null || pixels is null)
                return;
            drawing.PushClip(new RectangleGeometry(viewport));
            var target = new Point(ActualWidth / 2, ActualHeight * 0.82) + offset;
            var pose = new PoseTransform(frame, target, scale, mirrored, support, angle * Math.PI / 180);
            var bounds = pose.UnrotatedBounds;
            if (angle != 0)
                drawing.PushTransform(new RotateTransform(angle, target.X, target.Y));
            if (mirrored)
                drawing.PushTransform(new ScaleTransform(-1, 1, bounds.X + bounds.Width / 2, 0));
            drawing.DrawImage(pixels, bounds);
            if (mirrored)
                drawing.Pop();
            if (angle != 0)
                drawing.Pop();
            if (overlay)
                DrawOverlay(drawing, pose);
            drawing.Pop();
        }

        private void DrawOverlay(DrawingContext drawing, PoseTransform pose)
        {
            drawing.DrawLine(Support, new Point(0, pose.Target.Y), new Point(ActualWidth, pose.Target.Y));
            foreach (var area in pose.Frame.Hitbox)
            {
                var polygon = area.Value.Select(pose.Map).ToArray();
                for (var index = 0; index < polygon.Length; index++)
                    drawing.DrawLine(Area, polygon[index], polygon[(index + 1) % polygon.Length]);
                DrawLabel(drawing, area.Key, polygon[0], Brushes.Goldenrod);
            }
            var labelY = Math.Max(0, pose.Bounds.Top);
            foreach (var anchor in pose.Frame.Anchors)
            {
                var point = pose.Map(anchor.Value);
                var label = new Point(pose.Bounds.Right + 10, labelY);
                drawing.DrawEllipse(Brushes.MediumTurquoise, null, point, 2.5, 2.5);
                drawing.DrawLine(Support, point, label + new Vector(2, 6));
                DrawLabel(drawing, pose.AnchorLabel(anchor.Key), label, Brushes.MediumTurquoise);
                labelY += 15;
            }
        }

        private void DrawLabel(DrawingContext drawing, string text, Point position, Brush color) =>
            drawing.DrawText(new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 11, color, VisualTreeHelper.GetDpi(this).PixelsPerDip), position);
    }
}
