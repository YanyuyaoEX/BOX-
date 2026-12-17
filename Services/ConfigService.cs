using System.IO;
using System.Text;
using BoxLauncher.Helpers;
using BoxLauncher.Models;

namespace BoxLauncher.Services;

/// <summary>
/// config.json 的读取与保存（用 .NET Framework 自带的 JavaScriptSerializer，不引入额外依赖）。
/// 文件损坏时自动备份并回退到默认配置。
/// </summary>
public sealed class ConfigService
{
    public AppConfig Current { get; private set; } = new AppConfig();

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
            var root = MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null)
            {
                Current = new AppConfig();
            }
            else
            {
                var cfg = new AppConfig();
                var def = new AppConfig();

                var url = GetString(root, "folderUrl");
                cfg.FolderUrl = string.IsNullOrWhiteSpace(url) ? def.FolderUrl : url;
                cfg.FolderPassword = GetString(root, "folderPassword") ?? "";
                cfg.AutoFlowOnStartup = GetBool(root, "autoFlowOnStartup", def.AutoFlowOnStartup);
                cfg.GitHubRepo = GetString(root, "gitHubRepo") ?? def.GitHubRepo;
                cfg.CheckLauncherUpdateOnStartup = GetBool(root, "checkLauncherUpdateOnStartup", def.CheckLauncherUpdateOnStartup);
                cfg.LastRemoteVersion = GetString(root, "lastRemoteVersion");
                var lastCheck = GetString(root, "lastCheckTime");
                DateTime last;
                if (!string.IsNullOrEmpty(lastCheck) && DateTime.TryParse(lastCheck, out last)) cfg.LastCheckTime = last;

                Current = cfg;
            }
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
            var c = Current;
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine($"  \"folderUrl\": {MiniJson.Quote(c.FolderUrl ?? "")},");
            sb.AppendLine($"  \"folderPassword\": {MiniJson.Quote(c.FolderPassword ?? "")},");
            sb.AppendLine($"  \"autoFlowOnStartup\": {(c.AutoFlowOnStartup ? "true" : "false")},");
            sb.AppendLine($"  \"gitHubRepo\": {MiniJson.Quote(c.GitHubRepo ?? "")},");
            sb.AppendLine($"  \"checkLauncherUpdateOnStartup\": {(c.CheckLauncherUpdateOnStartup ? "true" : "false")},");
            sb.AppendLine($"  \"lastCheckTime\": {(c.LastCheckTime.HasValue ? MiniJson.Quote(c.LastCheckTime.Value.ToString("yyyy-MM-ddTHH:mm:ss")) : "null")},");
            sb.AppendLine($"  \"lastRemoteVersion\": {(c.LastRemoteVersion == null ? "null" : MiniJson.Quote(c.LastRemoteVersion))}");
            sb.AppendLine("}");
            File.WriteAllText(AppPaths.ConfigPath, sb.ToString(), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            LogService.Error("保存 config.json 失败", ex);
        }
    }

    private static string GetString(Dictionary<string, object> d, string key)
    {
        object v;
        if (!d.TryGetValue(key, out v) || v == null) return null;
        return v as string ?? Convert.ToString(v);
    }

    private static bool GetBool(Dictionary<string, object> d, string key, bool defaultValue)
    {
        object v;
        if (!d.TryGetValue(key, out v) || v == null) return defaultValue;
        if (v is bool) return (bool)v;
        bool b;
        if (bool.TryParse(Convert.ToString(v), out b)) return b;
        return defaultValue;
    }
}
