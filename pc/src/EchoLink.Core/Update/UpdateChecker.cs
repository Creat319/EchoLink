using System.Net.Http;
using System.Text.Json;

namespace EchoLink.Core.Update;

/// <summary>服务端返回的版本信息。Notes 是随版本号返回的「更新内容」，旧版服务端没有该字段时为空串。</summary>
public sealed record UpdateInfo(string Version, int Code, string Scope, string Notes = "")
{
    public bool IsUsable => Code == 0 && !string.IsNullOrWhiteSpace(Version);
}

/// <summary>
/// 版本自检。查一个极简的版本接口，把服务端版本和本地版本比较，供 UI 提示"有新版本"。
///
/// 只做**提示 + 打开下载页**，不自动下载、不自动运行：更新包是 zip/exe，
/// 自动执行等于把更新通道变成远程代码执行入口。这一点是有意为之。
/// </summary>
public static class UpdateChecker
{
    /// <summary>版本接口。key 是公开在客户端的，只能当"粗粒度防扫描"，不算机密。</summary>
    public const string Endpoint =
        "http://carovo.shop/api/version.php?format=json&key=ae5d71d171e39cc04defc29293506fc0";

    /// <summary>
    /// 版本接口开关。当前**保持开启**：版本接口（carovo.shop）正常。
    ///
    /// 若将来版本接口也停掉，把这里改成 false 即可：不再发请求，
    /// 也不会让用户白等 6 秒超时（用 static readonly 而不是 const，
    /// 否则编译器会把后面整个方法体判成不可达代码 CS0162）。
    /// </summary>
    public static readonly bool VersionCheckEnabled = true;

    /// <summary>Windows 安装包下载地址（新服务器，80 端口直链）。</summary>
    public const string WindowsDownloadUrl = "http://119.29.52.92/dl/windows";

    /// <summary>手机端安装包下载地址（新服务器，80 端口直链）。</summary>
    public const string AndroidDownloadUrl = "http://119.29.52.92/dl/android";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(6),
    };

    /// <summary>查询最新版本。任何失败（离网、超时、返回异常）都返回 null，不影响主流程。</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (!VersionCheckEnabled)
        {
            return null;
        }
        try
        {
            using var response = await Http.GetAsync(Endpoint, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseResponse(json);
        }
        catch (Exception)
        {
            // 更新检查是锦上添花，绝不能让主流程报错
            return null;
        }
    }

    private const int MaxNotesLength = 2000;

    /// <summary>
    /// 解析版本接口返回的 JSON。独立成纯函数便于单元测试；任何异常/字段异常都返回 null，
    /// 不把异常抛给调用方。notes 缺失、为 null 或不是字符串时按空串处理（兼容旧版服务端）。
    /// </summary>
    public static UpdateInfo? ParseResponse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var code = root.TryGetProperty("code", out var codeElement) && codeElement.TryGetInt32(out var parsed)
                ? parsed
                : -1;
            var version = root.TryGetProperty("version", out var versionElement) && versionElement.ValueKind == JsonValueKind.String
                ? versionElement.GetString() ?? string.Empty
                : string.Empty;
            var scope = root.TryGetProperty("scope", out var scopeElement) && scopeElement.ValueKind == JsonValueKind.String
                ? scopeElement.GetString() ?? string.Empty
                : string.Empty;
            var notes = root.TryGetProperty("notes", out var notesElement) && notesElement.ValueKind == JsonValueKind.String
                ? notesElement.GetString() ?? string.Empty
                : string.Empty;

            var info = new UpdateInfo(version, code, scope, NormalizeNotes(notes));
            return info.IsUsable ? info : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 规范化更新内容：统一换行、去掉控制字符、限制长度，避免恶意/异常响应把界面撑爆。
    /// </summary>
    private static string NormalizeNotes(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return string.Empty;
        }

        var text = notes.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var builder = new System.Text.StringBuilder(Math.Min(text.Length, MaxNotesLength));
        foreach (var ch in text)
        {
            if (builder.Length >= MaxNotesLength)
            {
                break;
            }
            if (ch != '\n' && ch != '\t' && char.IsControl(ch))
            {
                continue;
            }
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    /// <summary>remote 是否比 local 新。</summary>
    public static bool IsNewer(string? remote, string? local)
        => CompareVersions(remote, local) > 0;

    /// <summary>
    /// 逐段比较点分版本号。非数字段按 0 处理，缺段按 0 补齐，
    /// 这样 "0.3.10" 会正确大于 "0.3.9"（字符串比较会搞错）。
    /// </summary>
    public static int CompareVersions(string? left, string? right)
    {
        var leftParts = Split(left);
        var rightParts = Split(right);
        var length = Math.Max(leftParts.Length, rightParts.Length);

        for (var i = 0; i < length; i++)
        {
            var a = i < leftParts.Length ? leftParts[i] : 0;
            var b = i < rightParts.Length ? rightParts[i] : 0;
            if (a != b)
            {
                return a > b ? 1 : -1;
            }
        }

        return 0;
    }

    private static int[] Split(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return Array.Empty<int>();
        }

        var text = version.Trim().TrimStart('v', 'V');
        var pieces = text.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var result = new int[pieces.Length];
        for (var i = 0; i < pieces.Length; i++)
        {
            // "0-beta" 这类后缀直接当 0，不抛异常
            var digits = new string(pieces[i].TakeWhile(char.IsDigit).ToArray());
            result[i] = int.TryParse(digits, out var value) ? value : 0;
        }

        return result;
    }
}
