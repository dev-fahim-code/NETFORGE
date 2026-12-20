using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NETFORGE;

/// <summary>
/// Receives the output of an elevated PowerShell step. The unelevated app creates the pipe BEFORE the
/// elevated process starts and only reads from it, so the elevated side never writes to a file path
/// that an ordinary program could redirect (junction/symlink tricks on a temp file). A single server
/// instance is allowed, and the text is only ever shown to the user: success or failure is decided by the
/// process exit code, not by what arrives here.
/// </summary>
public sealed class ElevatedOutputPipe : IDisposable
{
    /// <summary>Upper bound on collected text, so a misbehaving writer cannot exhaust memory.</summary>
    public const int MaxChars = 1_000_000;

    private readonly NamedPipeServerStream _server;
    private readonly CancellationTokenSource _cts = new();
    private readonly StringBuilder _text = new();
    private readonly object _lock = new();
    private readonly Task _reader;
    private volatile bool _connected;

    public string Name { get; }

    /// <summary>True once the elevated script opened the pipe.</summary>
    public bool Connected => _connected;

    public ElevatedOutputPipe()
    {
        Name = "netforge_" + Guid.NewGuid().ToString("N");
        // Default access rules: the same user (elevated token) and administrators can open it.
        // With maxNumberOfServerInstances = 1 no other process can create a second server for this name.
        _server = new NamedPipeServerStream(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _reader = Task.Run(ReadAsync);
    }

    /// <summary>A pipe name is exactly what the constructor makes: nothing else may be placed in a script.</summary>
    public static bool IsValidName(string? name) =>
        name != null && name.Length == 9 + 32 && name.StartsWith("netforge_", StringComparison.Ordinal) &&
        name.AsSpan(9).IndexOfAnyExcept("0123456789abcdef") < 0;

    private async Task ReadAsync()
    {
        try
        {
            await _server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
            _connected = true;
            using var sr = new StreamReader(_server, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            var buf = new char[4096];
            int n;
            while ((n = await sr.ReadAsync(buf.AsMemory(), _cts.Token).ConfigureAwait(false)) > 0)
            {
                lock (_lock)
                {
                    int room = MaxChars - _text.Length;
                    if (room > 0) _text.Append(buf, 0, Math.Min(n, room));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Call after the elevated process has exited. The client closes the pipe when its process ends, which
    /// ends the reader; if it never connected (it failed first) the wait is cancelled after the grace period.
    /// </summary>
    public string Finish(int graceMs = 3000)
    {
        if (!_reader.Wait(graceMs))
        {
            _cts.Cancel();
            try { _reader.Wait(1000); } catch { }
        }
        lock (_lock) return _text.ToString().Trim('\uFEFF', ' ', '\r', '\n', '\t');
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _server.Dispose(); } catch { }
        try { _reader.Wait(500); } catch { }
        _cts.Dispose();
    }
}
