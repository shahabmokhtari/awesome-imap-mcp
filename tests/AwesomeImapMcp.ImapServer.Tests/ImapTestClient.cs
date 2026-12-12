using System.Text;

namespace AwesomeImapMcp.ImapServer.Tests;

/// <summary>Line-oriented test client over the client end of a <see cref="DuplexStream"/>.</summary>
public sealed class ImapTestClient(DuplexStream stream, FakeTime time)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private readonly byte[] _buf = new byte[4096];
    private readonly StringBuilder _pending = new();
    private bool _eof;

    public Task SendAsync(string line) => SendRawAsync(line + "\r\n");

    public async Task SendRawAsync(string raw) => await stream.WriteAsync(Encoding.UTF8.GetBytes(raw));

    public void Close() => stream.CompleteWriting();

    /// <summary>Next line without its CRLF; null at end of stream.</summary>
    public async Task<string?> ReadLineAsync()
    {
        using var cts = new CancellationTokenSource(Patience);
        while (true)
        {
            var text = _pending.ToString();
            var lf = text.IndexOf('\n');
            if (lf >= 0)
            {
                _pending.Remove(0, lf + 1);
                return text[..lf].TrimEnd('\r');
            }
            if (_eof) return null;
            var n = await stream.ReadAsync(_buf, cts.Token);
            if (n == 0) { _eof = true; continue; }
            _pending.Append(Encoding.UTF8.GetString(_buf, 0, n));
        }
    }

    /// <summary>All lines up to and including the one starting with <paramref name="tag"/> and a space.</summary>
    public async Task<List<string>> ReadUntilTaggedAsync(string tag)
    {
        var lines = new List<string>();
        while (await ReadLineAsync() is { } line)
        {
            lines.Add(line);
            if (line.StartsWith(tag + " ", StringComparison.Ordinal)) return lines;
        }
        throw new InvalidOperationException($"Stream ended before tagged response {tag}");
    }

    /// <summary>
    /// Sends a command and returns its response lines. With <paramref name="advance"/>, fake time is
    /// advanced by that much until the response arrives (the server is waiting on a fake-time delay).
    /// </summary>
    public async Task<List<string>> Cmd(string command, TimeSpan? advance = null)
    {
        await SendAsync(command);
        var read = ReadUntilTaggedAsync(command[..command.IndexOf(' ')]);
        if (advance is { } step)
            for (var i = 0; i < 200 && await Task.WhenAny(read, Task.Delay(20)) != read; i++)
                time.Advance(step);
        return await read;
    }

    public async Task Login(string user, string secret)
    {
        var lines = await Cmd($"l0 LOGIN {user} {secret}");
        Assert.StartsWith("l0 OK", lines[^1]);
    }

    /// <summary>True when the server has closed the connection (no further lines).</summary>
    public async Task<bool> IsClosedAsync()
    {
        while (await ReadLineAsync() is not null) { }
        return true;
    }
}
