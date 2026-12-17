namespace BoxLauncher.Services;

/// <summary>业务层可预期的失败：Message 已经是可直接展示给用户的中文提示。</summary>
public sealed class LauncherException : Exception
{
    public LauncherException(string message) : base(message) { }
}

/// <summary>网盘页面结构无法识别（解析失败）。</summary>
public sealed class LanzouParseException : Exception
{
    public LanzouParseException(string message) : base(message) { }
}

/// <summary>网盘接口明确返回了错误（如文件失效、需要密码、被风控拦截）。</summary>
public sealed class LanzouApiException : Exception
{
    public LanzouApiException(string message) : base(message) { }
}
