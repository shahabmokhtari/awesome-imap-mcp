using System.Buffers;
using System.IO.Pipelines;

namespace AwesomeImapMcp.ImapServer.Tests;

/// <summary>One end of an in-memory duplex connection built from two pipes.</summary>
public sealed class DuplexStream(PipeReader reader, PipeWriter writer) : Stream
{
    public static (DuplexStream Server, DuplexStream Client) CreatePair()
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        return (new DuplexStream(toServer.Reader, toClient.Writer), new DuplexStream(toClient.Reader, toServer.Writer));
    }

    /// <summary>Signals EOF to the peer's reads.</summary>
    public void CompleteWriting() => writer.Complete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (true)
        {
            var result = await reader.ReadAsync(ct);
            var seq = result.Buffer;
            if (seq.IsEmpty)
            {
                reader.AdvanceTo(seq.End);
                if (result.IsCompleted) return 0;
                continue;
            }
            var n = (int)Math.Min(buffer.Length, seq.Length);
            seq.Slice(0, n).CopyTo(buffer.Span);
            reader.AdvanceTo(seq.GetPosition(n));
            return n;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        await writer.WriteAsync(buffer, ct);

    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) { writer.Complete(); reader.Complete(); }
        base.Dispose(disposing);
    }
}
