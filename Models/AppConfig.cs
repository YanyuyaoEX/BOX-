namespace BoxLauncher.Models;

/// <summary>启动器配置，保存在启动器目录下的 config.json，可随目录一起移动。</summary>
public sealed class AppConfig
{
    /// <summary>蓝奏云文件夹页地址（BOX绝地潜兵2）。</summary>
    public string FolderUrl { get; set; } = "https://wwbtu.lanzouq.com/b01vhm7va";

    /// <summary>文件夹提取密码；只有文件夹设置了密码时才需要填写。</summary>
    public string FolderPassword { get; set; } = "";

    /// <summary>启动器打开时是否自动执行“检查更新 → 下载并迁移卡密 → 启动 BOX”。默认关闭：打开只显示界面，由用户手动点击或自行勾选开启。</summary>
    public bool AutoFlowOnStartup { get; set; } = false;

    /// <summary>最近一次检查更新时间（仅作记录）。</summary>
    public DateTime? LastCheckTime { get; set; }

    /// <summary>最近一次检查到的云端版本文件名（仅作记录）。</summary>
    public string? LastRemoteVersion { get; set; }

    /// <summary>启动器自身更新所在的 GitHub 仓库（owner/repo）。留空则不做自身更新检查。</summary>
    public string GitHubRepo { get; set; } = "YanyuyaoEX/BOX-";

    /// <summary>启动器打开时是否自动检查启动器自身是否有新版（默认开启，检查成本很低）。</summary>
    public bool CheckLauncherUpdateOnStartup { get; set; } = true;
}
