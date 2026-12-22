using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SchoolPdf.Models;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Controls;

/// <summary>完整级图形预设参数编辑：读取 construction/style，修改后按注册预设重建全部部件并写入新 revision。</summary>
public sealed class UInkPresetEditWindow : Window
{
    private readonly PageModel _page;
    private readonly UInkObjectGroup _group;
    private readonly Dictionary<string, Action<Dictionary<string, object?>>> _applyConstruction = new();
    private readonly Dictionary<string, Action<Dictionary<string, object?>>> _applyStyle = new();
    private readonly Dictionary<string, Func<string?>> _validate = new();

    private UInkPresetEditWindow(PageModel page, UInkObjectGroup group)
    {
        _page = page;
        _group = group;
        Title = "编辑图形参数 - " + (group.Preset ?? "对象");
        Width = 440;
        MinHeight = 260;
        MaxHeight = 720;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;

        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock
        {
            Text = $"预设：{group.Preset}    当前 revision：{group.Revision}",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        });
        root.Children.Add(new TextBlock
        {
            Text = "修改参数后点击“重建并应用”，会按预设重新生成全部部件并替换原对象。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.DimGray,
            Margin = new Thickness(0, 0, 0, 10)
        });

        var construction = group.Construction ?? new Dictionary<string, object?>();
        AddSection(root, "图形参数（construction）");
        AddConstructionFields(root, construction);

        AddSection(root, "样式（style）");
        AddStyleFields(root);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "重建并应用", MinWidth = 96, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancel = new Button { Content = "取消", MinWidth = 72, IsCancel = true };
        ok.Click += OnOk;
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };
    }

    public static bool Show(Window owner, PageModel page, UInkObjectGroup group)
    {
        var win = new UInkPresetEditWindow(page, group) { Owner = owner };
        return win.ShowDialog() == true;
    }

    private static void AddSection(Panel root, string title)
    {
        root.Children.Add(new TextBlock
        {
            Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4)
        });
    }

    private static Grid Row(string label, FrameworkElement editor)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(editor, 1);
        grid.Children.Add(text);
        grid.Children.Add(editor);
        return grid;
    }

    private void AddConstructionFields(Panel root, Dictionary<string, object?> c)
    {
        // 点类型
        foreach (string key in new[] { "start", "end", "offset", "baseSize" })
        {
            if (!c.ContainsKey(key) && key is not ("start" or "end" or "offset" or "baseSize")) continue;
            if (!c.ContainsKey(key)) continue;
            Point p = ReadPoint(c, key);
            var xs = new TextBox { Text = Fmt(p.X), Margin = new Thickness(0, 0, 4, 0) };
            var ys = new TextBox { Text = Fmt(p.Y) };
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(xs); panel.Children.Add(ys);
            root.Children.Add(Row(key + " (x, y)", panel));
            _applyConstruction[key] = dict => dict[key] = new Dictionary<string, object?>
            {
                ["x"] = ParseNumber(xs.Text, key + ".x"),
                ["y"] = ParseNumber(ys.Text, key + ".y")
            };
            _validate[key] = () => ValidateNumber(xs.Text, key + ".x") ?? ValidateNumber(ys.Text, key + ".y");
        }

        if (c.TryGetValue("vertices", out var vo) && vo is List<object?> verts)
        {
            var tb = new TextBox
            {
                Text = string.Join("; ", verts.OfType<Dictionary<string, object?>>().Select(v =>
                    $"{Fmt(GetNumber(v, "x"))},{Fmt(GetNumber(v, "y"))}")),
                AcceptsReturn = false,
                ToolTip = "格式：x,y; x,y; ..."
            };
            root.Children.Add(Row("vertices", tb));
            _applyConstruction["vertices"] = dict => dict["vertices"] = ParsePoints(tb.Text);
            _validate["vertices"] = () =>
            {
                try { return ParsePoints(tb.Text).Count == 0 ? "vertices 为空" : null; }
                catch (Exception ex) { return ex.Message; }
            };
        }

        foreach (string key in new[] { "mode", "constraint", "constraintVertex", "sides" })
        {
            if (!c.ContainsKey(key)) continue;
            double v = GetNumber(c, key);
            var tb = new TextBox { Text = ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture) };
            root.Children.Add(Row(key, tb));
            _applyConstruction[key] = dict => dict[key] = (int)Math.Round(ParseNumber(tb.Text, key));
            _validate[key] = () => ValidateNumber(tb.Text, key);
        }
        foreach (string key in new[] { "cornerRadius", "sweep", "height", "radius", "baseRotation" })
        {
            if (!c.ContainsKey(key)) continue;
            double v = GetNumber(c, key);
            var tb = new TextBox { Text = Fmt(v) };
            root.Children.Add(Row(key, tb));
            _applyConstruction[key] = dict => dict[key] = ParseNumber(tb.Text, key);
            _validate[key] = () => ValidateNumber(tb.Text, key);
        }
        foreach (string key in new[] { "mirrored", "right" })
        {
            if (!c.ContainsKey(key)) continue;
            bool b = c[key] is bool bb && bb;
            var cb = new CheckBox { IsChecked = b, VerticalAlignment = VerticalAlignment.Center };
            root.Children.Add(Row(key, cb));
            _applyConstruction[key] = dict => dict[key] = cb.IsChecked == true;
        }
    }

    private void AddStyleFields(Panel root)
    {
        var styleDict = _group.Style;
        var rootStyle = _group.Root;
        bool hasStyle = styleDict is { Count: > 0 };
        var width = new TextBox { Text = Fmt(GetStyleNumber("width", rootStyle?.StrokeWidth ?? 2)) };
        var linePattern = new ComboBox();
        foreach (var item in new[] { "0 Solid", "1 Dashed", "2 Dotted", "3 DashDot" })
            linePattern.Items.Add(item);
        int lp = (int)Math.Round(GetStyleNumber("linePattern", 0));
        linePattern.SelectedIndex = Math.Clamp(lp, 0, 3);
        var stroke = new CheckBox { IsChecked = GetStyleBool("stroke", rootStyle?.HasStroke ?? true) };
        var fill = new CheckBox { IsChecked = GetStyleBool("fill", rootStyle?.HasFill ?? false) };
        var origStrokeColor = GetStyleColorObject("strokeColor", rootStyle?.StrokeColorValue);
        var origFillColor = GetStyleColorObject("fillColor", rootStyle?.FillColorValue);
        string origStrokeHex = ToHex(origStrokeColor.DisplayColor);
        string origFillHex = ToHex(origFillColor.DisplayColor);
        var strokeColor = new TextBox { Text = origStrokeHex };
        var fillColor = new TextBox { Text = origFillHex };
        var strokeOpacity = new TextBox { Text = Fmt(GetStyleNumber("strokeOpacity", rootStyle?.StrokeOpacity ?? 1)) };
        var fillOpacity = new TextBox { Text = Fmt(GetStyleNumber("fillOpacity", rootStyle?.FillOpacity ?? 1)) };
        var dashOffset = new TextBox { Text = Fmt(GetStyleNumber("dashOffset", rootStyle?.DashOffset ?? 0)) };

        root.Children.Add(Row("width（局部）", width));
        root.Children.Add(Row("linePattern", linePattern));
        root.Children.Add(Row("stroke", stroke));
        root.Children.Add(Row("fill", fill));
        root.Children.Add(Row("strokeColor (#RRGGBB)", strokeColor));
        root.Children.Add(Row("fillColor (#RRGGBB)", fillColor));
        root.Children.Add(Row("strokeOpacity", strokeOpacity));
        root.Children.Add(Row("fillOpacity", fillOpacity));
        root.Children.Add(Row("dashOffset", dashOffset));

        _applyStyle["width"] = d => d["width"] = ParseNumber(width.Text, "style.width");
        _applyStyle["linePattern"] = d => d["linePattern"] = linePattern.SelectedIndex;
        _applyStyle["stroke"] = d => d["stroke"] = stroke.IsChecked == true;
        _applyStyle["fill"] = d => d["fill"] = fill.IsChecked == true;
        _applyStyle["strokeColor"] = d => d["strokeColor"] =
            strokeColor.Text.Trim().Equals(origStrokeHex, StringComparison.OrdinalIgnoreCase)
                ? origStrokeColor.Clone() : UInkColor.FromColor(ParseColor(strokeColor.Text, "strokeColor"));
        _applyStyle["fillColor"] = d => d["fillColor"] =
            fillColor.Text.Trim().Equals(origFillHex, StringComparison.OrdinalIgnoreCase)
                ? origFillColor.Clone() : UInkColor.FromColor(ParseColor(fillColor.Text, "fillColor"));
        _applyStyle["strokeOpacity"] = d => d["strokeOpacity"] = ParseNumber(strokeOpacity.Text, "style.strokeOpacity");
        _applyStyle["fillOpacity"] = d => d["fillOpacity"] = ParseNumber(fillOpacity.Text, "style.fillOpacity");
        _applyStyle["dashOffset"] = d => d["dashOffset"] = ParseNumber(dashOffset.Text, "style.dashOffset");
        _validate["style.width"] = () =>
        {
            var err = ValidateNumber(width.Text, "style.width"); if (err != null) return err;
            return ParseNumber(width.Text, "style.width") > 0 ? null : "style.width 必须大于 0";
        };
        _validate["style.color1"] = () => TryParseColor(strokeColor.Text) ? null : "strokeColor 格式应为 #RRGGBB";
        _validate["style.color2"] = () => TryParseColor(fillColor.Text) ? null : "fillColor 格式应为 #RRGGBB";
        _validate["style.opacity1"] = () => ValidateNumber(strokeOpacity.Text, "style.strokeOpacity");
        _validate["style.opacity2"] = () => ValidateNumber(fillOpacity.Text, "style.fillOpacity");
        _validate["style.dash"] = () => ValidateNumber(dashOffset.Text, "style.dashOffset");
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        foreach (var check in _validate.Values)
        {
            string? err = check();
            if (err is not null)
            {
                MessageBox.Show(this, err, "参数无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        try
        {
            var construction = _group.Construction is not null
                ? UInkObjectEditor.CloneMap(_group.Construction)
                : new Dictionary<string, object?>();
            foreach (var apply in _applyConstruction.Values) apply(construction);
            var style = _group.Style is not null
                ? UInkObjectEditor.CloneMap(_group.Style!)
                : new Dictionary<string, object?>();
            foreach (var apply in _applyStyle.Values) apply(style);
            if (!UInkObjectEditor.TryReplacePreset(_page, _group, construction, style, out string error))
            {
                MessageBox.Show(this, error, "无法重建图形", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "参数无效", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private double GetStyleNumber(string key, double fallback)
    {
        if (_group.Style is { } d && d.TryGetValue(key, out var v) && v is not null)
        {
            try
            {
                return v switch
                {
                    double dd => dd,
                    float ff => ff,
                    int ii => ii,
                    long ll => ll,
                    _ => double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : fallback
                };
            }
            catch { }
        }
        return fallback;
    }

    private bool GetStyleBool(string key, bool fallback)
        => _group.Style is { } d && d.TryGetValue(key, out var v) && v is bool b ? b : fallback;

    private UInkColor GetStyleColorObject(string key, UInkColor? fallback)
    {
        if (_group.Style is { } d && d.TryGetValue(key, out var v))
        {
            if (v is UInkColor uc) return uc.Clone();
            if (v is Color c) return UInkColor.FromColor(c);
        }
        return fallback?.Clone() ?? UInkColor.FromColor(Colors.Black);
    }

    private static bool TryParseColor(string text, out Color color)
    {
        color = Colors.Black;
        try
        {
            object? obj = ColorConverter.ConvertFromString(text.Trim());
            if (obj is Color c) { color = c; return true; }
        }
        catch { }
        return false;
    }

    private static bool TryParseColor(string text)
        => TryParseColor(text, out _);

    private static Color ParseColor(string text, string key)
    {
        if (TryParseColor(text, out var color)) return color;
        throw new FormatException(key + " 不是有效颜色");
    }

    private static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static Point ReadPoint(Dictionary<string, object?> d, string key)
    {
        if (d.TryGetValue(key, out var v) && v is Dictionary<string, object?> pd)
            return new Point(GetNumber(pd, "x"), GetNumber(pd, "y"));
        return new Point();
    }

    private static double GetNumber(Dictionary<string, object?> d, string key)
    {
        if (!d.TryGetValue(key, out var v) || v is null) return 0;
        try
        {
            return v switch
            {
                double dd => dd,
                float ff => ff,
                int ii => ii,
                long ll => ll,
                _ => double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0
            };
        }
        catch { return 0; }
    }

    private static string Fmt(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private static double ParseNumber(string text, string key)
    {
        if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            || double.IsNaN(v) || double.IsInfinity(v))
            throw new FormatException(key + " 必须是有效数字");
        return v;
    }

    private static string? ValidateNumber(string text, string key)
    {
        try { ParseNumber(text, key); return null; }
        catch (Exception ex) { return ex.Message; }
    }

    private static List<object?> ParsePoints(string text)
    {
        var list = new List<object?>();
        foreach (string seg in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = seg.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length != 2) throw new FormatException("vertices 格式应为 x,y; x,y");
            double x = ParseNumber(parts[0], "vertices.x");
            double y = ParseNumber(parts[1], "vertices.y");
            list.Add(new Dictionary<string, object?> { ["x"] = x, ["y"] = y });
        }
        return list;
    }
}
