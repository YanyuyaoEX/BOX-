using System.ComponentModel;
using System.IO;
using System.Net.Http;
using BoxLauncher.Services;

namespace BoxLauncher.Helpers;

/// <summary>把各种异常统一翻译成用户能看懂的中文提示，界面绝不直接展示异常堆栈或英文系统报错。</summary>
public static class FriendlyError
{
    public static string ToMessage(Exception? ex)
    {
        if (ex == null) return "操作失败，请重试。";

        return ex switch
        {
            LanzouParseException => ex.Message,
            LanzouApiException => ex.Message,
            LauncherException => ex.Message,
            TaskCanceledException => "请求超时或已取消，请检查网络后重试。",
            OperationCanceledException => "操作已取消。",
            HttpRequestException => "网络请求失败，请检查网络连接或系统代理设置后重试。",
            IOException => "文件读写失败，可能文件正被占用或磁盘空间不足，请关闭正在运行的 BOX 后重试。",
            UnauthorizedAccessException => "没有权限读写启动器所在目录，请把启动器放到可写目录（例如 D:\\BOX启动器）后重试。",
            Win32Exception w => $"系统操作失败（错误码 {w.NativeErrorCode}），请确认程序未被占用或被安全软件拦截后重试。",
            TimeoutException => "操作超时，请检查网络后重试。",
            _ => "操作失败，请稍后重试（详情见 logs 目录下的日志文件）。",
        };
    }
}
