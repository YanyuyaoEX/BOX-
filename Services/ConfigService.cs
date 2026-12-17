using System.IO;
using System.Text;
using System.Text.Json;
using BoxLauncher.Models;

namespace BoxLauncher.Services;

/// <summary>config.json 的读取与保存；文件损坏时自动备份并回退到默认配置。</summary>
public sealed class ConfigService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public AppConfig Current { get; private set; } = new();

    public ConfigService()
    {
        Load();
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(AppPaths.ConfigPath))
            {
                Current = new AppConfig();
                Save();
                return;
            }

            var json = File.ReadAllText(AppPaths.ConfigPath, Encoding.UTF8);
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, Options);
            Current = cfg ?? new AppConfig();
            if (string.IsNullOrWhiteSpace(Current.FolderUrl))
                Current.FolderUrl = new AppConfig().FolderUrl;
        }
        catch (Exception ex)
        {
            LogService.Error("读取 config.json 失败，已改用默认配置", ex);
            try { File.Copy(AppPaths.ConfigPath, AppPaths.ConfigPath + ".bak", true); } catch { /* 忽略 */ }
            Current = new AppConfig();
            Save();
        }
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(Current, Options);
            File.WriteAllText(AppPaths.ConfigPath, json, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            LogService.Error("保存 config.json 失败", ex);
        }
    }
}
