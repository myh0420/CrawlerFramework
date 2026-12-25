using System.Text.RegularExpressions;

namespace CrawlerFramework.CrawlerCore.Diagnostics;

/// <summary>
/// 把异常消息变成可以安全回给调用方的文本：抹掉本机路径，压成一行，限长.
/// </summary>
/// <remarks>
/// <para>
/// 语义不变：原来回给前端的是 <c>ex.Message</c>，现在仍是这条消息，只是把里面的绝对路径换成
/// <c>&lt;path&gt;</c>。异常消息是排障时最有用的一句话，直接换成「内部错误」会把它的价值也一起丢掉；
/// 但消息里经常带 <c>C:\Users\&lt;用户名&gt;\...</c>、<c>\\fileserver\share\...</c> 这类本机布局信息，
/// 这些不该出现在 HTTP 响应里 —— 尤其当 Monitor 只开了可选鉴权、或部署在同一台机器上给别人看时。
/// </para>
/// <para>
/// 刻意不做的：不改写异常类型（调用方仍能看出是权限问题还是超时），不改写业务语义文案，
/// 不做「与异常无关的通用化」——作者写的中文提示（如「爬虫正在运行，请先停止再清理」）保持原样。
/// </para>
/// </remarks>
public static class SafeErrorText
{
    /// <summary>
    /// 回给调用方的消息上限。异常消息里偶尔会塞进整段 SQL 或响应体，限长既防泄也防面板被撑爆.
    /// </summary>
    public const int MaxLength = 300;

    private const string PathPlaceholder = "<path>";

    // Windows 盘符路径：C:\a\b\c.txt（允许中文目录名，不允许冒号/引号等非法字符，
    // 末段不含空白——否则 "D:\a\b is denied." 里的 " is denied" 会被一起吞掉）
    private static readonly Regex WindowsPath = new(
        @"(?<![A-Za-z0-9])[A-Za-z]:\\(?:[^\\/:*?""<>|\s]+\\)*[^\\/:*?""<>|\s]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // UNC 路径：\\server\share\...
    private static readonly Regex UncPath = new(
        @"\\\\[^\\\s""<>|]+\\[^\\\s""<>|]+(?:\\[^\\\s""<>|]*)*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Unix/macOS 绝对路径：/home/user/x、/var/lib/app。要求至少两级，且前面不是冒号/斜杠/字母数字，
    // 这样 http://host/path 这类 URL 不会被误伤
    private static readonly Regex UnixPath = new(
        @"(?<![\w:/\\])/(?:[\w.\-]+/)+[\w.\-]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 抹掉路径、压成一行并限长.
    /// </summary>
    /// <param name="message">原始异常消息.</param>
    /// <returns>可安全回给调用方的文本；空输入返回空串.</returns>
    public static string Sanitize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var text = UncPath.Replace(message, PathPlaceholder);
        text = WindowsPath.Replace(text, PathPlaceholder);
        text = UnixPath.Replace(text, PathPlaceholder);
        text = Whitespace.Replace(text, " ").Trim();

        return text.Length <= MaxLength ? text : text[..MaxLength] + "…";
    }

    /// <summary>
    /// 同上，但保留异常类型名，便于调用方区分"权限问题"与"超时"，同时仍不暴露路径.
    /// </summary>
    /// <param name="exception">异常.</param>
    /// <returns>形如 <c>UnauthorizedAccessException: Access to the path '&lt;path&gt;' is denied.</c>.</returns>
    public static string From(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return $"{exception.GetType().Name}: {Sanitize(exception.Message)}";
    }
}
