using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SchoolPdf.Models;

namespace SchoolPdf.Controls;

/// <summary>UInk 完整级音频/视频播放层：视频按 Media transform/box 嵌入 MediaElement，音频提供独立播放按钮；
/// 完整遵守 volume / autoplay / loop / startTime / playbackRate，资源字节来自安全的 .uink.extra 读取结果。</summary>
public sealed class UInkMediaPlaybackLayer : Canvas
{
    public static readonly DependencyProperty MediaItemsProperty = DependencyProperty.Register(
        nameof(MediaItems), typeof(System.Collections.IEnumerable), typeof(UInkMediaPlaybackLayer),
        new FrameworkPropertyMetadata(null, OnMediaItemsChanged));

    public System.Collections.IEnumerable? MediaItems
    {
        get => (System.Collections.IEnumerable?)GetValue(MediaItemsProperty);
        set => SetValue(MediaItemsProperty, value);
    }

    private readonly List<PlaybackEntry> _entries = new();
    private int _audioIndex;
    private bool _loaded;

    public UInkMediaPlaybackLayer()
    {
        ClipToBounds = false;
        Loaded += (_, _) => { _loaded = true; ApplyAutoplayAndResume(); };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            foreach (var entry in _entries)
            {
                try { entry.Player?.Stop(); } catch { }
            }
        };
    }

    private sealed class PlaybackEntry
    {
        public UInkMedia Media = null!;
        public MediaElement? Player;
        public Button? ToggleButton;
        public string? TempPath;
        public bool Started;
    }

    private static void OnMediaItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UInkMediaPlaybackLayer layer) return;
        if (e.OldValue is INotifyCollectionChanged oldNotify)
            oldNotify.CollectionChanged -= layer.OnCollectionChanged;
        if (e.NewValue is INotifyCollectionChanged newNotify)
            newNotify.CollectionChanged += layer.OnCollectionChanged;
        layer.Rebuild();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();

    private void Rebuild()
    {
        foreach (var entry in _entries)
        {
            try { entry.Player?.Stop(); } catch { }
        }
        Children.Clear();
        _entries.Clear();
        _audioIndex = 0;
        if (MediaItems is null)
            return;
        foreach (var item in MediaItems)
        {
            if (item is UInkMedia media && !media.IsMissing && media.ResourceBytes is { Length: > 0 }
                && (media.IsAudio || media.IsVideo))
                AddEntry(media);
        }
    }

    private void AddEntry(UInkMedia media)
    {
        if (!TryPrepareMediaFile(media, out string? tempPath) || tempPath is null)
            return;
        try
        {
            var player = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Stop,
                ScrubbingEnabled = true,
                IsMuted = false,
                Volume = Math.Clamp(media.Volume, 0, 1),
                SpeedRatio = media.PlaybackRate > 1e-3 ? media.PlaybackRate : 1.0,
                Stretch = Stretch.Uniform,
                Source = new Uri(Path.GetFullPath(tempPath))
            };
            var entry = new PlaybackEntry { Media = media, Player = player, TempPath = tempPath };
            player.MediaOpened += (_, _) => OnMediaOpened(entry);
            player.MediaEnded += (_, _) => OnMediaEnded(entry);
            player.MediaFailed += (_, args) =>
            {
                if (entry.ToggleButton is not null)
                    entry.ToggleButton.ToolTip = "无法播放：" + (args.ErrorException?.Message ?? media.MimeType);
            };
            if (media.IsVideo)
            {
                var host = new Grid
                {
                    Width = Math.Max(1, media.Width),
                    Height = Math.Max(1, media.Height),
                    ClipToBounds = true,
                    Background = Brushes.Transparent,
                    RenderTransform = new MatrixTransform(new Matrix(
                        media.Transform[0], media.Transform[1], media.Transform[2],
                        media.Transform[3], media.Transform[4], media.Transform[5])),
                    ToolTip = $"{media.Path}（音量 {Math.Round(media.Volume * 100)}%，速度 {media.PlaybackRate:0.##}x）"
                };
                host.Children.Add(player);
                var button = MakeToggleButton(media.IsVideo ? "▶" : "▶");
                button.HorizontalAlignment = HorizontalAlignment.Left;
                button.VerticalAlignment = VerticalAlignment.Bottom;
                button.Margin = new Thickness(6);
                host.Children.Add(button);
                SetLeft(host, 0);
                SetTop(host, 0);
                Children.Add(host);
                entry.ToggleButton = button;
            }
            else
            {
                double x = 14;
                double y = 14 + _audioIndex * 42;
                _audioIndex++;
                var button = MakeToggleButton("▶ 播放音频");
                button.Width = 132;
                button.Height = 34;
                button.ToolTip = $"{media.Path}\n音量 {Math.Round(media.Volume * 100)}%，"
                    + $"{(media.Autoplay ? "自动播放" : "手动播放")}，{(media.Loop ? "循环" : "不循环")}，"
                    + $"速度 {media.PlaybackRate:0.##}x";
                SetLeft(button, x);
                SetTop(button, y);
                Children.Add(button);
                entry.ToggleButton = button;
            }
            entry.ToggleButton!.Click += (_, _) => TogglePlayback(entry);
            _entries.Add(entry);
        }
        catch
        {
            // 单个媒体初始化失败不影响其他媒体与页面墨迹
        }
    }

    private static Button MakeToggleButton(string text) => new()
    {
        Content = text,
        Padding = new Thickness(8, 2, 8, 2),
        Background = new SolidColorBrush(Color.FromArgb(190, 34, 34, 34)),
        Foreground = Brushes.White,
        BorderThickness = new Thickness(0),
        Cursor = System.Windows.Input.Cursors.Hand,
        Focusable = false
    };

    private void OnMediaOpened(PlaybackEntry entry)
    {
        var player = entry.Player;
        var media = entry.Media;
        if (player is null) return;
        try
        {
            player.Volume = Math.Clamp(media.Volume, 0, 1);
            player.SpeedRatio = media.PlaybackRate > 1e-3 ? media.PlaybackRate : 1.0;
            if (media.StartTime > 0)
            {
                var duration = player.NaturalDuration.HasTimeSpan
                    ? player.NaturalDuration.TimeSpan.TotalSeconds : media.StartTime;
                player.Position = TimeSpan.FromSeconds(Math.Clamp(media.StartTime, 0, Math.Max(0, duration)));
            }
            if (media.Autoplay && _loaded)
                StartPlayback(entry);
            else
                UpdateButton(entry, false);
        }
        catch { }
    }

    private void OnMediaEnded(PlaybackEntry entry)
    {
        var media = entry.Media;
        var player = entry.Player;
        if (player is null) return;
        if (media.Loop)
        {
            try
            {
                player.Position = TimeSpan.FromSeconds(Math.Max(0, media.StartTime));
                player.Play();
                UpdateButton(entry, true);
                return;
            }
            catch { }
        }
        try { player.Stop(); } catch { }
        entry.Started = false;
        UpdateButton(entry, false);
    }

    private void ApplyAutoplayAndResume()
    {
        foreach (var entry in _entries)
        {
            if (entry.Media.Autoplay && !entry.Started)
            {
                // 媒体已打开时 MediaOpened 不会重放；此处直接尝试播放，未打开则由 MediaOpened 补播。
                if (entry.Player?.NaturalDuration.HasTimeSpan == true
                    || entry.Player?.NaturalVideoWidth > 0)
                    StartPlayback(entry);
            }
        }
    }

    private void TogglePlayback(PlaybackEntry entry)
    {
        var player = entry.Player;
        if (player is null) return;
        if (entry.Started)
        {
            try { player.Pause(); } catch { }
            entry.Started = false;
            UpdateButton(entry, false);
        }
        else
        {
            StartPlayback(entry);
        }
    }

    private void StartPlayback(PlaybackEntry entry)
    {
        var player = entry.Player;
        var media = entry.Media;
        if (player is null) return;
        try
        {
            player.Volume = Math.Clamp(media.Volume, 0, 1);
            player.SpeedRatio = media.PlaybackRate > 1e-3 ? media.PlaybackRate : 1.0;
            if (media.StartTime > 0 && player.Position.TotalSeconds <= 0.01)
                player.Position = TimeSpan.FromSeconds(media.StartTime);
            player.Play();
            entry.Started = true;
            UpdateButton(entry, true);
        }
        catch
        {
            entry.Started = false;
            UpdateButton(entry, false);
        }
    }

    private static void UpdateButton(PlaybackEntry entry, bool playing)
    {
        if (entry.ToggleButton is null) return;
        if (entry.Media.IsVideo)
            entry.ToggleButton.Content = playing ? "⏸" : "▶";
        else
            entry.ToggleButton.Content = playing ? "⏸ 暂停音频" : "▶ 播放音频";
    }

    /// <summary>把内存媒体安全落到临时播放缓存（不落工作目录），供 MediaElement 使用。</summary>
    internal static bool TryPrepareMediaFile(UInkMedia media, out string? path)
    {
        path = null;
        if (media.ResourceBytes is not { Length: > 0 })
            return false;
        try
        {
            string ext = Path.GetExtension(media.Path);
            if (string.IsNullOrWhiteSpace(ext) || ext.Length > 10)
                ext = media.IsVideo ? ".mp4" : ".wav";
            byte[] hash;
            using (var sha = SHA256.Create())
                hash = sha.ComputeHash(media.ResourceBytes);
            string name = Convert.ToHexString(hash).Substring(0, 20).ToLowerInvariant() + ext;
            string dir = Path.Combine(Path.GetTempPath(), "SchoolPdf", "uink-media");
            Directory.CreateDirectory(dir);
            string full = Path.Combine(dir, name);
            if (!File.Exists(full) || new FileInfo(full).Length != media.ResourceBytes.Length)
                File.WriteAllBytes(full, media.ResourceBytes);
            path = full;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
