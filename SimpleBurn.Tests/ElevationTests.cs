using System;
using System.Collections.Generic;
using SimpleBurn.Models;
using SimpleBurn.Native;
using SimpleBurn.Services;

namespace SimpleBurn.Tests;

/// <summary>
/// 锁定新的提权模型：GUI 以普通用户运行，写盘走「一次授权框 + root worker」。
/// macOS = osascript do shell script with administrator privileges；
/// Linux = pkexec；Windows = manifest（不涉及本组测试）。
/// </summary>
public class ElevationTests
{
    [Fact]
    public void ShellQuote_HandlesSpacesAndQuotes()
    {
        Assert.Equal("''", MacOsElevation.ShellQuote(""));
        Assert.Equal("'/Applications/My App.app'", MacOsElevation.ShellQuote("/Applications/My App.app"));
        Assert.Equal("'it'\\''s'", MacOsElevation.ShellQuote("it's"));
    }

    [Fact]
    public void AppleScript_WrapsDoShellScript_WithAdmin()
    {
        string script = MacOsElevation.BuildAppleScript("echo hi");
        Assert.Equal("do shell script \"echo hi\" with administrator privileges", script);
    }

    [Fact]
    public void WorkerCommand_SetsHome_ForegroundExec_QuotedArgs()
    {
        string cmd = MacOsElevation.BuildWorkerCommand(
            "/Applications/SimpleBurn.app/Contents/MacOS/SimpleBurn",
            "/tmp/r.json", "/tmp/s.log", "/tmp/c", "/Users/test");

        Assert.Contains("HOME='/Users/test'", cmd);
        Assert.Contains("exec '/Applications/SimpleBurn.app/Contents/MacOS/SimpleBurn'", cmd);
        Assert.Contains("'--elevated-worker'", cmd);
        Assert.Contains("--request '/tmp/r.json'", cmd);
        Assert.Contains("--status '/tmp/s.log'", cmd);
        Assert.Contains("--cancel '/tmp/c'", cmd);
        Assert.EndsWith("</dev/null", cmd);
        Assert.DoesNotContain(" &", cmd, StringComparison.Ordinal); // 前台执行，osascript 等待退出
    }

    [Fact]
    public void WorkerCommand_WithPreArgs_QuotesDllBeforeSwitches()
    {
        string cmd = MacOsElevation.BuildWorkerCommand(
            "/usr/local/share/dotnet/dotnet",
            "/tmp/r", "/tmp/s", "/tmp/c", "/Users/test",
            "/tmp/dev/SimpleBurn.dll");

        Assert.Contains("exec '/usr/local/share/dotnet/dotnet' '/tmp/dev/SimpleBurn.dll'", cmd);
        Assert.Contains("'--elevated-worker'", cmd);
    }

    [Fact]
    public void OsascriptArguments_PassScriptViaE()
    {
        var args = MacOsElevation.BuildOsascriptArguments("do shell script \"x\" with administrator privileges");
        Assert.Equal(2, args.Count);
        Assert.Equal("-e", args[0]);
        Assert.Contains("administrator privileges", args[1]);
    }

    [Theory]
    [InlineData("execution error: User canceled. (-128)", true)]
    [InlineData("execution error: (-128) User canceled", true)]
    [InlineData("some other failure", false)]
    public void UserCancelledError_DetectedByOsascriptSignature(string stderr, bool expected)
    {
        Assert.Equal(expected, MacOsElevation.IsUserCancelledError(stderr));
    }

    [Fact]
    public void IsWorkerArgs_DetectsFlag()
    {
        Assert.True(ElevatedWriteWorker.IsWorkerArgs(new[] { "--elevated-worker", "--request", "r" }));
        Assert.False(ElevatedWriteWorker.IsWorkerArgs(new[] { "--other" }));
        Assert.False(ElevatedWriteWorker.IsWorkerArgs(Array.Empty<string>()));
    }

    [Fact]
    public void WorkerExitCodes_AreStable_Protocol()
    {
        Assert.Equal(0, ElevatedWriteWorker.ExitSuccess);
        Assert.Equal(3, ElevatedWriteWorker.ExitCancelled);
        Assert.Equal(1, ElevatedWriteWorker.ExitFailed);
    }

    [Fact]
    public void WriteStatusLine_RoundTrip_CamelCase()
    {
        var line = new WriteStatusLine
        {
            Percent = 42,
            Stage = "写入文件",
            Detail = "已写入 1/2 字节",
            BytesWritten = 1,
            TotalBytes = 2,
            Elapsed = TimeSpan.FromSeconds(3.5),
            Remaining = TimeSpan.FromSeconds(4)
        };

        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
        };
        string json = System.Text.Json.JsonSerializer.Serialize(line, options);
        Assert.Contains("\"totalBytes\":2", json);
        Assert.Contains("\"elapsed\"", json);

        var back = System.Text.Json.JsonSerializer.Deserialize<WriteStatusLine>(json, options)!;
        Assert.Equal(42, back.Percent);
        Assert.Equal("写入文件", back.Stage);
        Assert.Equal(TimeSpan.FromSeconds(3.5), back.Elapsed);
        Assert.False(back.Done);
    }

    [Theory]
    [InlineData(0, "", true, false)]   // done 行 → 成功
    [InlineData(3, "", false, true)]   // worker 取消退出码 → 取消
    [InlineData(1, "", false, false)]  // 失败
    [InlineData(126, "", false, true)] // pkexec 授权被拒/取消
    [InlineData(0, "", false, false)]  // exit 0 但没有 done 行 → 视为失败
    public void ClassifyOutcome_MapsExitCodesAndStatusLine(int exitCode, string stderr,
        bool done, bool expectCancelled)
    {
        var last = done ? new WriteStatusLine { Done = true } : null;
        var outcome = ElevatedWriteRunner.ClassifyOutcome(exitCode, stderr, last, isMacOs: false);
        if (expectCancelled)
            Assert.Equal(ElevatedWriteRunner.ElevatedOutcome.Cancelled, outcome);
        else if (done)
            Assert.Equal(ElevatedWriteRunner.ElevatedOutcome.Success, outcome);
        else
            Assert.Equal(ElevatedWriteRunner.ElevatedOutcome.Failed, outcome);
    }

    [Fact]
    public void ClassifyOutcome_MacUserCancelled_ByStderrSignature()
    {
        var outcome = ElevatedWriteRunner.ClassifyOutcome(1, "User canceled. (-128)", null, isMacOs: true);
        Assert.Equal(ElevatedWriteRunner.ElevatedOutcome.Cancelled, outcome);

        var notOnLinux = ElevatedWriteRunner.ClassifyOutcome(1, "User canceled. (-128)", null, isMacOs: false);
        Assert.Equal(ElevatedWriteRunner.ElevatedOutcome.Failed, notOnLinux);
    }

    [Fact]
    public void LinuxStartInfo_WrapsPkexecEnv()
    {
        var psi = ElevatedWriteRunner.BuildLinuxStartInfo(
            "/opt/simpleburn/SimpleBurn", null,
            "/tmp/r.json", "/tmp/s.log", "/tmp/c", "/home/u");

        Assert.Equal("pkexec", psi.FileName);
        Assert.Equal("env", psi.ArgumentList[0]);
        Assert.Contains("HOME=/home/u", psi.ArgumentList);
        Assert.Contains("/opt/simpleburn/SimpleBurn", psi.ArgumentList);
        Assert.Contains("--elevated-worker", psi.ArgumentList);
        Assert.Contains("/tmp/r.json", psi.ArgumentList);
    }

    [Fact]
    public void MacOsStartInfo_WrapsOsascriptAppleScript()
    {
        var psi = ElevatedWriteRunner.BuildMacOsStartInfo(
            "/Applications/SimpleBurn.app/Contents/MacOS/SimpleBurn", null,
            "/tmp/r", "/tmp/s", "/tmp/c", "/Users/test");

        Assert.Equal("/usr/bin/osascript", psi.FileName);
        Assert.Equal("-e", psi.ArgumentList[0]);
        Assert.Contains("do shell script", psi.ArgumentList[1]);
        Assert.Contains("administrator privileges", psi.ArgumentList[1]);
        Assert.Contains("'/Applications/SimpleBurn.app/Contents/MacOS/SimpleBurn'", psi.ArgumentList[1]);
        Assert.Contains("'/tmp/r'", psi.ArgumentList[1]);
    }
}
