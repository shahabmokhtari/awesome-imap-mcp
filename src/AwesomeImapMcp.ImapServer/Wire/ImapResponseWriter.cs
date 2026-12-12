using System.Text;

namespace AwesomeImapMcp.ImapServer.Wire;

/// <summary>
/// Writes complete response lines. Each call is one write plus a flush, serialised so lines
/// from concurrent tasks never interleave. <see cref="UntaggedAsync"/> takes its text verbatim
/// (it may legitimately carry a <c>{n}</c> literal built by <see cref="ImapString.Quote"/>);
/// tagged and continuation text is human-readable and has CR/LF flattened to spaces so it
/// cannot smuggle extra response lines.
/// </summary>
public sealed class ImapResponseWriter(Stream output)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task UntaggedAsync(string text, CancellationToken ct) => WriteLineAsync("* " + text, ct);

    public Task TaggedAsync(string tag, string status, string text, CancellationToken ct) =>
        WriteLineAsync($"{tag} {status} {Flatten(text)}", ct);

    public Task ContinuationAsync(string text, CancellationToken ct) => WriteLineAsync("+ " + Flatten(text), ct);

    private static string Flatten(string text) => text.Replace('\r', ' ').Replace('\n', ' ');

    private async Task WriteLineAsync(string line, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\r\n");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await output.WriteAsync(bytes, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
