using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NETFORGE;

/// <summary>
/// Builds the pieces of an elevated PowerShell launch. The elevated process only receives a tiny bootstrap
/// on its command line; that bootstrap reads the script file ONCE, checks its SHA-256 and runs exactly the
/// bytes it hashed, so the file cannot be swapped between writing it and the UAC-approved launch. The
/// script reports back through a named pipe created by the (unelevated) caller instead of writing a file.
/// </summary>
public static class ElevatedScript
{
    /// <summary>Exit code of the bootstrap when the script file did not match its hash (nothing was run).</summary>
    public const int ExitIntegrity = 9;

    /// <summary>Exit code when the output pipe could not be opened (nothing was run).</summary>
    public const int ExitNoChannel = 8;

    private const string Wrapper = @"
$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
$pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', '@@PIPE@@', [System.IO.Pipes.PipeDirection]::Out)
try { $pipe.Connect(30000) } catch { exit 8 }
$w = New-Object System.IO.StreamWriter($pipe, (New-Object System.Text.UTF8Encoding($false)))
$w.AutoFlush = $true
try {
  & {
@@BODY@@
  } *>&1 | ForEach-Object { $w.WriteLine(([string]$_).TrimEnd()) }
  exit 0
} catch {
  $w.WriteLine('ERROR: ' + $_.Exception.Message)
  exit 1
}
";

    private const string Bootstrap = @"
$ErrorActionPreference='Stop'
$b=[IO.File]::ReadAllBytes('@@PATH@@')
$h=[BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($b)).Replace('-','')
if($h -ne '@@HASH@@'){ exit 9 }
Invoke-Expression ([Text.Encoding]::UTF8.GetString($b))
";

    /// <param name="ScriptBytes">What must be written to the script file (UTF-8, no BOM).</param>
    /// <param name="Arguments">Command-line arguments for powershell.exe.</param>
    public sealed record Launch(byte[] ScriptBytes, string Arguments);

    public static Launch Prepare(string body, string scriptPath, string pipeName)
    {
        if (!ElevatedOutputPipe.IsValidName(pipeName))
            throw new ArgumentException("Unexpected pipe name.", nameof(pipeName));

        string wrapper = Wrapper.Replace("@@PIPE@@", pipeName).Replace("@@BODY@@", body);
        byte[] bytes = new UTF8Encoding(false).GetBytes(wrapper);
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        string boot = Bootstrap.Replace("@@PATH@@", Quote(scriptPath)).Replace("@@HASH@@", hash);
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(boot));
        return new Launch(bytes, $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}");
    }

    /// <summary>Escape text for use inside a PowerShell single-quoted string (incl. curly quotes).</summary>
    public static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 4);
        foreach (char c in s)
        {
            sb.Append(c);
            if (c is '\'' or '‘' or '’' or '‚' or '‛') sb.Append(c);
        }
        return sb.ToString();
    }
}
