using System.IO;
using System.Text.Json;
using SchoolPdf.Models;

namespace SchoolPdf.Services;

/// <summary>应用设置读写（用户数据目录 Settings.json）。文件缺失/损坏时回退默认值。
/// Load 返回共享单例（画板 board 节与主设置共享同一对象图，避免设置页/画板互相覆盖未落盘的改动）。</summary>
public static class SettingsService
{
    private static readonly string SettingsDir = AppDataPaths.DataDirectory;
    private static readonly string SettingsPath = Path.Combine(SettingsDir, "Settings.json");

    private static readonly JsonSerializerOptions SerOptions = new() { WriteIndented = true };

    private static readonly object _lock = new();
    private static AppSettings? _current;

    /// <summary>本次启动首次 Load 时 Data\Settings.json 是否已存在（false = 全新首次使用）。
    /// 只在首次 Load 记录，后续 Load 不覆盖（首启运行中 Save 会创建文件、后台 Load 会再次进入）。</summary>
    public static bool LoadedFromFile { get; private set; }
    private static bool _loadCaptured;

    /// <summary>加载设置（返回本次启动的共享单例；仅首次读文件）；文件不存在或解析失败时回退默认实例。</summary>
    public static AppSettings Load()
    {
        lock (_lock)
        {
            if (_current != null)
                return _current;
            try
            {
                if (!_loadCaptured)
                {
                    _loadCaptured = true;
                    LoadedFromFile = File.Exists(SettingsPath);
                }
                if (!File.Exists(SettingsPath))
                    _current = new AppSettings();
                else
                {
                    var json = File.ReadAllText(SettingsPath);
                    _current = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                    MigrateClassIslandSettings(json, _current);
                }
            }
            catch
            {
                _current = new AppSettings();
            }
            return _current;
        }
    }

    /// <summary>旧版只有一个「下课自动保存并关闭」开关：首次读到新版字段缺失时，
    /// 把旧值迁移到拆分后的「自动保存」「自动关闭」两个独立开关。</summary>
    private static void MigrateClassIslandSettings(string json, AppSettings settings)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;
            bool hasSave = false, hasClose = false, hasEnabled = false;
            bool legacyValue = true;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("classIslandAutoSaveOnClassEnd")) hasSave = true;
                else if (prop.NameEquals("classIslandAutoCloseOnClassEnd")) hasClose = true;
                else if (prop.NameEquals("classIslandEnabled")) hasEnabled = true;
                else if (prop.NameEquals("classIslandAutoSaveClose")
                         && (prop.Value.ValueKind == JsonValueKind.True || prop.Value.ValueKind == JsonValueKind.False))
                    legacyValue = prop.Value.GetBoolean();
            }
            if (!hasEnabled && !hasSave && !hasClose)
            {
                // 完全旧配置：沿用旧版行为（下课保存并关闭）。
                settings.ClassIslandAutoSaveOnClassEnd = legacyValue;
                settings.ClassIslandAutoCloseOnClassEnd = legacyValue;
            }
            else
            {
                if (!hasSave) settings.ClassIslandAutoSaveOnClassEnd = legacyValue;
                if (!hasClose) settings.ClassIslandAutoCloseOnClassEnd = legacyValue;
            }
        }
        catch
        {
            // 迁移失败时保留默认值。
        }
    }

    /// <summary>保存设置到用户数据目录 Settings.json（自动建目录）。</summary>
    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, SerOptions));
        }
        catch
        {
            // 保存失败不阻塞应用。
        }
    }
}