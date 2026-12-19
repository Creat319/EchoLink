using EchoLink.Core.Update;
using Xunit;

namespace EchoLink.Core.Tests;

/// <summary>
/// 版本接口解析回归：更新内容（notes）是可选字段，旧服务端不返回时不能影响版本检查；
/// 返回了则要原样保留换行，并做换行统一 / 控制字符清理 / 长度限制。
/// </summary>
public sealed class UpdateCheckerNotesTests
{
    [Fact]
    public void ParsesNotesWithNewlines()
    {
        const string json = "{\"code\":0,\"version\":\"0.8.0\",\"scope\":\"global\",\"notes\":\"- 修复设备回退\\n- 新增更新内容\"}";

        var info = UpdateChecker.ParseResponse(json);

        Assert.NotNull(info);
        Assert.Equal("0.8.0", info!.Version);
        Assert.Equal(0, info.Code);
        Assert.Equal("global", info.Scope);
        Assert.Equal("- 修复设备回退\n- 新增更新内容", info.Notes);
    }

    [Fact]
    public void MissingNotesBecomesEmptyForOldServer()
    {
        const string json = "{\"code\":0,\"version\":\"0.7.9\",\"scope\":\"user\"}";

        var info = UpdateChecker.ParseResponse(json);

        Assert.NotNull(info);
        Assert.Equal("0.7.9", info!.Version);
        Assert.Equal(string.Empty, info.Notes);
    }

    [Fact]
    public void NullOrNonStringNotesBecomeEmpty()
    {
        var nullInfo = UpdateChecker.ParseResponse("{\"code\":0,\"version\":\"0.8.0\",\"notes\":null}");
        var numberInfo = UpdateChecker.ParseResponse("{\"code\":0,\"version\":\"0.8.0\",\"notes\":123}");
        var objectInfo = UpdateChecker.ParseResponse("{\"code\":0,\"version\":\"0.8.0\",\"notes\":{\"a\":1}}");

        Assert.NotNull(nullInfo);
        Assert.Equal(string.Empty, nullInfo!.Notes);
        Assert.Equal(string.Empty, numberInfo!.Notes);
        Assert.Equal(string.Empty, objectInfo!.Notes);
    }

    [Fact]
    public void NormalizesLineEndingsAndTrimsWhitespace()
    {
        const string json = "{\"code\":0,\"version\":\"0.8.0\",\"notes\":\"  a\\r\\nb\\rc  \"}";

        var info = UpdateChecker.ParseResponse(json);

        Assert.NotNull(info);
        Assert.Equal("a\nb\nc", info!.Notes);
    }

    [Fact]
    public void RemovesControlCharactersButKeepsNewlinesAndTabs()
    {
        const string json = "{\"code\":0,\"version\":\"0.8.0\",\"notes\":\"a\\u0007b\\tc\\nd\"}";

        var info = UpdateChecker.ParseResponse(json);

        Assert.NotNull(info);
        Assert.Equal("ab\tc\nd", info!.Notes);
    }

    [Fact]
    public void LongNotesAreTruncated()
    {
        var notes = new string('x', 2500);
        var json = "{\"code\":0,\"version\":\"0.8.0\",\"notes\":\"" + notes + "\"}";

        var info = UpdateChecker.ParseResponse(json);

        Assert.NotNull(info);
        Assert.Equal(2000, info!.Notes.Length);
    }

    [Fact]
    public void NonZeroCodeOrInvalidJsonReturnsNull()
    {
        Assert.Null(UpdateChecker.ParseResponse("{\"code\":7,\"version\":\"9.9.9\"}"));
        Assert.Null(UpdateChecker.ParseResponse("<html>502 Bad Gateway</html>"));
        Assert.Null(UpdateChecker.ParseResponse("[]"));
    }

    [Fact]
    public void IsNewerStillWorksWithNotes()
    {
        var info = UpdateChecker.ParseResponse("{\"code\":0,\"version\":\"0.10.0\",\"notes\":\"更新\"}");

        Assert.NotNull(info);
        Assert.True(UpdateChecker.IsNewer(info!.Version, "0.9.9"));
        Assert.False(UpdateChecker.IsNewer("0.8.0", info.Version));
    }
}
