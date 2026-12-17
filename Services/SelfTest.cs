using System.IO;
using System.Text;

namespace BoxLauncher.Services;

/// <summary>
/// 开发自检（命令行参数 --selftest）：不开窗口，实际跑一遍
/// “读取文件夹页 → 取最新匹配文件 → 解析直链 → 下载到临时文件”，结果写入 selftest-result.txt。
/// 仅用于验证网盘解析链路是否可用，不影响正常使用。
/// </summary>
public static class SelfTest
{
    public static async Task<int> RunAsync()
    {
        var sb = new StringBuilder();
        var outPath = Path.Combine(AppPaths.BaseDir, "selftest-result.txt");

        void Flush()
        {
            try { File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false)); } catch { /* 忽略 */ }
        }

        void Line(string text)
        {
            sb.AppendLine(text);
            Flush();
        }

        try
        {
            Line("== BOX启动器 自检 ==");
            Line($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            Line($"目录：{AppPaths.BaseDir}");

            var config = new ConfigService();
            using var lanzou = new LanzouClient();

            Line($"开始读取文件夹页：{config.Current.FolderUrl}");
            var files = await lanzou.GetFolderFilesAsync(config.Current.FolderUrl, config.Current.FolderPassword, CancellationToken.None).ConfigureAwait(false);
            Line($"文件夹解析成功，文件数：{files.Count}");
            foreach (var f in files)
            {
                Line($"  - {f.Name} | 大小 {f.Size} | {f.TimeText} | 日期 {(f.HasValidDate ? f.Date.ToString("yyyy-MM-dd") : "不可解析")} | {f.Id}");
            }

            var remote = files.FirstOrDefault(f => VersionService.IsExeName(f.Name));
            if (remote == null)
            {
                Line("结果：失败（未找到 BOX一MMDD.exe）");
                return 2;
            }

            Line($"最新匹配文件（列表最顶部）：{remote.Name}");
            var direct = await lanzou.ResolveDirectUrlAsync(remote, CancellationToken.None).ConfigureAwait(false);
            Line($"直链解析成功（长度 {direct.Length}）");

            var temp = Path.Combine(AppPaths.TempDir, "selftest-" + remote.Name + ".tmp");
            Directory.CreateDirectory(AppPaths.TempDir);
            Line("开始下载到临时文件…");
            await lanzou.DownloadToFileAsync(direct, remote.DetailUrl, temp, null, CancellationToken.None).ConfigureAwait(false);

            var len = new FileInfo(temp).Length;
            var head = new byte[2];
            await using (var fs = File.OpenRead(temp))
            {
                _ = await fs.ReadAsync(head.AsMemory(0, 2)).ConfigureAwait(false);
            }
            Line($"下载完成：{len} 字节，文件头 {(char)head[0]}{(char)head[1]}");
            File.Delete(temp);

            var ok = len > 0 && head[0] == (byte)'M' && head[1] == (byte)'Z';
            Line(ok ? "结果：成功" : "结果：失败（下载内容不是可执行文件）");
            return ok ? 0 : 3;
        }
        catch (Exception ex)
        {
            Line("结果：失败");
            Line(ex.ToString());
            return 1;
        }
    }
}
