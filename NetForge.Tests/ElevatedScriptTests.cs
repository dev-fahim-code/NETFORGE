using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NETFORGE;
using Xunit;

namespace NetForge.Tests;

public class ElevatedScriptTests
{
    private static string DecodeBootstrap(string arguments)
    {
        var m = Regex.Match(arguments, @"-EncodedCommand (\S+)$");
        Assert.True(m.Success, "no -EncodedCommand in: " + arguments);
        return Encoding.Unicode.GetString(Convert.FromBase64String(m.Groups[1].Value));
    }

    [Fact]
    public void Prepare_PutsTheScriptHashAndPathInTheBootstrap_AndNothingElseOnTheCommandLine()
    {
        using var pipe = new ElevatedOutputPipe();
        var launch = ElevatedScript.Prepare("'hello'", @"C:\Temp\netforge_x.ps1", pipe.Name);

        string boot = DecodeBootstrap(launch.Arguments);
        Assert.Contains(Convert.ToHexString(SHA256.HashData(launch.ScriptBytes)), boot);
        Assert.Contains(@"'C:\Temp\netforge_x.ps1'", boot);
        Assert.DoesNotContain("hello", boot);          // the real script is never on the command line
        Assert.Contains("exit 9", boot);               // refuses to run if the file does not match
        Assert.StartsWith("-NoProfile -NonInteractive", launch.Arguments);
    }

    [Fact]
    public void Prepare_ReportsThroughAPipe_NotThroughAFile()
    {
        using var pipe = new ElevatedOutputPipe();
        string script = Encoding.UTF8.GetString(ElevatedScript.Prepare("'x'", @"C:\Temp\a.ps1", pipe.Name).ScriptBytes);

        Assert.Contains("NamedPipeClientStream", script);
        Assert.Contains(pipe.Name, script);
        Assert.DoesNotContain("Add-Content", script);   // the elevated side no longer appends to a user-writable file
        Assert.DoesNotContain(".out", script);
    }

    [Fact]
    public void Prepare_EscapesQuotesInThePath()
    {
        using var pipe = new ElevatedOutputPipe();
        string boot = DecodeBootstrap(ElevatedScript.Prepare("1", @"C:\Users\O'Brien\Temp\a.ps1", pipe.Name).Arguments);
        Assert.Contains(@"'C:\Users\O''Brien\Temp\a.ps1'", boot);
    }

    [Theory]
    [InlineData("")]
    [InlineData("netforge_")]
    [InlineData("netforge_0123456789abcdef0123456789abcdeg")]            // not hex
    [InlineData("netforge_0123456789ABCDEF0123456789ABCDEF")]            // upper case is never generated
    [InlineData("netforge_0123456789abcdef0123456789abcde")]             // too short
    [InlineData("x'; calc; '0123456789abcdef0123456789abcdef0123")]
    [InlineData("netforge_0123456789abcdef0123456789abcdef'; calc; '")]
    public void Prepare_RejectsAnyPipeNameThatIsNotExactlyWhatTheAppGenerates(string name)
    {
        Assert.False(ElevatedOutputPipe.IsValidName(name));
        Assert.Throws<ArgumentException>(() => ElevatedScript.Prepare("1", @"C:\a.ps1", name));
    }

    [Fact]
    public void GeneratedPipeName_IsValid()
    {
        using var pipe = new ElevatedOutputPipe();
        Assert.True(ElevatedOutputPipe.IsValidName(pipe.Name));
    }

    [Theory]
    [InlineData("a'b", "a''b")]
    [InlineData("a\u2018b", "a\u2018\u2018b")]
    [InlineData("a\u2019b", "a\u2019\u2019b")]
    [InlineData("plain", "plain")]
    public void Quote_DoublesEveryKindOfPowerShellQuote(string input, string expected) =>
        Assert.Equal(expected, ElevatedScript.Quote(input));

    // ---------------------------------------------------------------- the pipe (pure .NET, runs everywhere)

    [Fact]
    public void Pipe_CollectsWhatAClientWrites()
    {
        using var pipe = new ElevatedOutputPipe();
        using (var client = new NamedPipeClientStream(".", pipe.Name, PipeDirection.Out))
        {
            client.Connect(5000);
            byte[] data = new UTF8Encoding(false).GetBytes("line one\r\nline two \u00e9\r\n");
            client.Write(data, 0, data.Length);
        }
        Assert.Equal("line one\r\nline two \u00e9", pipe.Finish());
        Assert.True(pipe.Connected);
    }

    [Fact]
    public void Pipe_WithNoClient_FinishesAfterTheGracePeriodWithEmptyText()
    {
        using var pipe = new ElevatedOutputPipe();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("", pipe.Finish(300));
        Assert.True(sw.ElapsedMilliseconds < 5000);
        Assert.False(pipe.Connected);
    }

    [Fact]
    public void Pipe_CapsHowMuchTextItKeeps()
    {
        using var pipe = new ElevatedOutputPipe();
        using (var client = new NamedPipeClientStream(".", pipe.Name, PipeDirection.Out))
        {
            client.Connect(5000);
            byte[] chunk = Encoding.ASCII.GetBytes(new string('a', 100_000));
            for (int i = 0; i < 15; i++) client.Write(chunk, 0, chunk.Length);   // 1.5 million characters
        }
        Assert.True(pipe.Finish().Length <= ElevatedOutputPipe.MaxChars);
    }

    [Fact]
    public void Pipe_AllowsOnlyOneServerPerName()
    {
        using var pipe = new ElevatedOutputPipe();
        Assert.ThrowsAny<Exception>(() =>
        {
            using var second = new NamedPipeServerStream(pipe.Name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        });
    }

    // ---------------------------------------------------------------- the real generated script, run by a real PowerShell
    // (Windows PowerShell 5.1 on Windows; PowerShell 7 elsewhere). Everything except the UAC prompt is the production path.

    private static (int ExitCode, string Text) RunLikeTheApp(string exe, string body, Func<string, string>? tamper = null)
    {
        using var tmp = new TempFolder();
        string ps1 = tmp.Sub("netforge_" + Guid.NewGuid().ToString("N") + ".ps1");
        using var pipe = new ElevatedOutputPipe();
        var launch = ElevatedScript.Prepare(body, ps1, pipe.Name);
        File.WriteAllBytes(ps1, launch.ScriptBytes);
        if (tamper != null) File.WriteAllText(ps1, tamper(File.ReadAllText(ps1)));

        var (code, _) = TestPowerShell.Run(exe, launch.Arguments);
        return (code, pipe.Finish());
    }

    [Fact]
    public void EndToEnd_OutputArrivesThroughThePipe_AndExitCodeIsZero()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;   // no PowerShell available on this machine

        var (code, text) = RunLikeTheApp(exe, "'first line'\n'second line'\nWrite-Output 'third'");
        Assert.Equal(0, code);
        Assert.Contains("first line", text);
        Assert.Contains("second line", text);
        Assert.Contains("third", text);
    }

    [Fact]
    public void EndToEnd_AFailingScript_ExitsOneAndReportsTheError()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;

        var (code, text) = RunLikeTheApp(exe, "'before'\nthrow 'boom'");
        Assert.Equal(1, code);
        Assert.Contains("before", text);
        Assert.Contains("ERROR: boom", text);
    }

    [Fact]
    public void EndToEnd_AScriptFileSwappedAfterItWasHashed_IsNotRun()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;

        using var tmp = new TempFolder();
        string marker = tmp.Sub("pwned.txt");
        var (code, text) = RunLikeTheApp(exe, "'safe'", tamper: original =>
            original + "\nSet-Content -LiteralPath '" + marker.Replace("'", "''") + "' -Value 'pwned'\n");

        Assert.Equal(ElevatedScript.ExitIntegrity, code);
        Assert.False(File.Exists(marker), "the tampered script was executed");
        Assert.DoesNotContain("safe", text);
    }

    [Fact]
    public void EndToEnd_ARedirectedOutputFileIsNotNeeded_NoFileIsWrittenNextToTheScript()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;

        using var tmp = new TempFolder();
        string ps1 = tmp.Sub("netforge_" + Guid.NewGuid().ToString("N") + ".ps1");
        using var pipe = new ElevatedOutputPipe();
        var launch = ElevatedScript.Prepare("'ok'", ps1, pipe.Name);
        File.WriteAllBytes(ps1, launch.ScriptBytes);
        TestPowerShell.Run(exe, launch.Arguments);

        Assert.Equal(new[] { ps1 }, Directory.GetFiles(tmp.Path));   // only the script itself; no .out file
    }
}
