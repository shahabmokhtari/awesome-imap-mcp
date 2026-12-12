using System.Text;
using AwesomeImapMcp.ImapServer.Wire;

namespace AwesomeImapMcp.ImapServer.Tests;

public class ImapCommandReaderTests
{
    private static (ImapCommandReader r, MemoryStream outp) Make(string input, int line = 8192, int lit = 1024)
    {
        var outp = new MemoryStream();
        var r = new ImapCommandReader(new MemoryStream(Encoding.ASCII.GetBytes(input)), new ImapResponseWriter(outp))
            { MaxLineBytes = line, MaxLiteralBytes = lit };
        return (r, outp);
    }
    private static string Out(MemoryStream m) => Encoding.ASCII.GetString(m.ToArray());

    [Fact] public async Task ParsesTagNameAndAtoms()
    {
        var c = await Make("a1 login alice secret\r\n").r.ReadAsync(default);
        Assert.Equal(("a1", "LOGIN"), (c!.Tag, c.Name));
        Assert.Equal(["alice", "secret"], c.Args.Select(a => a.Text));
    }

    [Fact] public async Task ParsesQuotedWithEscapes()
    {
        var c = await Make("a LIST \"\" \"My \\\"Box\\\\\"\r\n").r.ReadAsync(default);
        Assert.Equal("", c!.Args[0].Text);
        Assert.Equal("My \"Box\\", c.Args[1].Text);
        Assert.Equal(ImapTokenKind.Quoted, c.Args[1].Kind);
    }

    [Fact] public async Task SyncLiteral_SendsContinuationThenReads()
    {
        var (r, o) = Make("a LOGIN {5}\r\nalice {3}\r\nabc\r\n");
        var c = await r.ReadAsync(default);
        Assert.Equal(["alice", "abc"], c!.Args.Select(a => a.Text));
        Assert.Equal("+ OK\r\n+ OK\r\n", Out(o));
    }

    [Fact] public async Task NonSyncLiteral_SendsNoContinuation()
    {
        var (r, o) = Make("a LOGIN {5+}\r\nalice pw\r\n");
        Assert.Equal("alice", (await r.ReadAsync(default))!.Args[0].Text);
        Assert.Equal("", Out(o));
    }

    [Fact] public async Task Literal_CarriesRawBytesAndKind()
    {
        var c = await Make("a X {3+}\r\nabc\r\n").r.ReadAsync(default);
        Assert.Equal(ImapTokenKind.Literal, c!.Args[0].Kind);
        Assert.Equal("abc"u8.ToArray(), c.Args[0].Bytes);
    }

    [Fact] public async Task ParsesNestedListsAndNil()
    {
        var c = await Make("a ID (\"name\" \"x\" (a b) NIL)\r\n").r.ReadAsync(default);
        var list = c!.Args[0];
        Assert.Equal(ImapTokenKind.List, list.Kind);
        Assert.Equal(4, list.Items!.Count);
        Assert.Equal(ImapTokenKind.List, list.Items[2].Kind);
        Assert.Equal(ImapTokenKind.Nil, list.Items[3].Kind);
    }

    [Fact] public async Task TwoCommandsInOneBuffer_ReadSeparately()
    {
        var r = Make("a NOOP\r\nb NOOP\r\n").r;
        Assert.Equal("a", (await r.ReadAsync(default))!.Tag);
        Assert.Equal("b", (await r.ReadAsync(default))!.Tag);
        Assert.Null(await r.ReadAsync(default));
    }

    [Fact] public async Task OversizedLine_IsFatal()
    {
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => Make("a " + new string('x', 200) + "\r\n", line: 64).r.ReadAsync(default));
        Assert.True(ex.Fatal);
    }

    [Fact] public async Task LineWithNoTerminator_IsFatalWithoutUnboundedBuffering()
    {
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => Make(new string('x', 100_000), line: 64).r.ReadAsync(default));
        Assert.True(ex.Fatal);
    }

    [Fact] public async Task OversizedLiteral_IsFatalBeforeContinuation()
    {
        var (r, o) = Make("a LOGIN {99999}\r\n", lit: 1024);
        Assert.True((await Assert.ThrowsAsync<ImapProtocolException>(() => r.ReadAsync(default))).Fatal);
        Assert.Equal("", Out(o));
    }

    [Fact] public async Task HugeLiteralLength_IsFatalNotOverflow()
    {
        var (r, o) = Make("a LOGIN {99999999999999999999}\r\n");
        Assert.True((await Assert.ThrowsAsync<ImapProtocolException>(() => r.ReadAsync(default))).Fatal);
        Assert.Equal("", Out(o));
    }

    [Theory]
    [InlineData("a LOGIN \"unterminated\r\n")]
    [InlineData("a LOGIN (unclosed\r\n")]
    [InlineData("a LOGIN {x}\r\n")]
    [InlineData("a LOGIN {5}x\r\n")]
    [InlineData("a LOGIN \"bad\\q\"\r\n")]
    [InlineData("a LOGIN a)\r\n")]
    public async Task Malformed_IsNonFatalAndCarriesTag(string input)
    {
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => Make(input).r.ReadAsync(default));
        Assert.False(ex.Fatal);
        Assert.Equal("a", ex.Tag);
    }

    [Fact] public async Task DeeplyNestedList_IsNonFatalNotStackOverflow()
    {
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() =>
            Make("a X " + new string('(', 5000) + "\r\n", line: 65536).r.ReadAsync(default));
        Assert.False(ex.Fatal);
    }

    [Fact] public async Task TooManyLiterals_IsFatal()
    {
        var sb = new StringBuilder("a X");
        for (var i = 0; i < 40; i++) sb.Append(" {1+}\r\nx");
        sb.Append("\r\n");
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => Make(sb.ToString()).r.ReadAsync(default));
        Assert.True(ex.Fatal);
    }

    [Fact] public async Task ReaderRecoversAfterMalformedLine()
    {
        var r = Make("a LOGIN (x\r\nb NOOP\r\n").r;
        await Assert.ThrowsAsync<ImapProtocolException>(() => r.ReadAsync(default));
        Assert.Equal("b", (await r.ReadAsync(default))!.Tag);
    }

    [Fact] public async Task LimitsCanChangeBetweenCommands()
    {
        var r = Make("a NOOP\r\nb LOGIN " + new string('x', 200) + "\r\n", line: 64).r;
        Assert.Equal("a", (await r.ReadAsync(default))!.Tag);
        r.MaxLineBytes = 4096;
        Assert.Equal(200, (await r.ReadAsync(default))!.Args[0].Text.Length);
    }

    [Fact] public async Task NonSyncLiteral_AfterNonFatalError_IsConsumed()
    {
        var r = Make("a X a) {5+}\r\nhello\r\nb NOOP\r\n").r;
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => r.ReadAsync(default));
        Assert.False(ex.Fatal);
        Assert.Equal("a", ex.Tag);
        var c = await r.ReadAsync(default);
        Assert.Equal(("b", "NOOP"), (c!.Tag, c.Name));
    }

    [Fact] public async Task ChainedNonSyncLiterals_AfterNonFatalError_AreAllConsumed()
    {
        var r = Make("a LOGIN x) {5+}\r\nalice {6+}\r\nsecret\r\n").r;
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => r.ReadAsync(default));
        Assert.False(ex.Fatal);
        Assert.Equal("a", ex.Tag);
        Assert.Null(await r.ReadAsync(default));
    }

    [Fact] public async Task OverLimitNonSyncLiteral_AfterNonFatalError_IsFatal()
    {
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => Make("a X a) {99999+}\r\n", lit: 1024).r.ReadAsync(default));
        Assert.True(ex.Fatal);
    }

    [Fact] public async Task EofMidLiteral_ReturnsNull() => Assert.Null(await Make("a LOGIN {10+}\r\nabc").r.ReadAsync(default));
    [Fact] public async Task EofMidLine_ReturnsNull() => Assert.Null(await Make("a LOGIN al").r.ReadAsync(default));
    [Fact] public async Task EmptyLine_IsNonFatal() => Assert.False((await Assert.ThrowsAsync<ImapProtocolException>(() => Make("\r\n").r.ReadAsync(default))).Fatal);
    [Fact] public async Task BareLf_Accepted() => Assert.Equal("NOOP", (await Make("a NOOP\n").r.ReadAsync(default))!.Name);
    [Fact] public async Task TagOnly_IsNonFatalWithTag()
    {
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => Make("a\r\n").r.ReadAsync(default));
        Assert.False(ex.Fatal);
        Assert.Equal("a", ex.Tag);
    }

    [Fact] public async Task ContinuationLine_ReturnsTextWithoutTerminator()
    {
        var r = Make("dGVzdA==\r\n*\r\n").r;
        Assert.Equal("dGVzdA==", await r.ReadContinuationLineAsync(default));
        Assert.Equal("*", await r.ReadContinuationLineAsync(default));
        Assert.Null(await r.ReadContinuationLineAsync(default));
    }

    [Fact] public async Task ContinuationLine_OverLimit_IsFatal()
    {
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => Make(new string('A', 500) + "\r\n", line: 64).r.ReadContinuationLineAsync(default));
        Assert.True(ex.Fatal);
    }

    [Fact] public async Task SplitDelivery_AcrossReads_Parses()
    {
        var bytes = Encoding.ASCII.GetBytes("a LOGIN {5}\r\nalice pw\r\n");
        var r = new ImapCommandReader(new TrickleStream(bytes), new ImapResponseWriter(new MemoryStream()))
            { MaxLineBytes = 8192, MaxLiteralBytes = 1024 };
        var c = await r.ReadAsync(default);
        Assert.Equal(["alice", "pw"], c!.Args.Select(a => a.Text));
    }

    [Fact] public async Task Writer_ProducesExactLines()
    {
        var o = new MemoryStream();
        var w = new ImapResponseWriter(o);
        await w.UntaggedAsync("OK hi", default);
        await w.TaggedAsync("a1", "NO", "bad\r\n* injected", default);
        await w.ContinuationAsync("OK", default);
        Assert.Equal("* OK hi\r\na1 NO bad  * injected\r\n+ OK\r\n", Out(o));
    }

    [Fact] public async Task Writer_ConcurrentWrites_DoNotInterleave()
    {
        var o = new MemoryStream();
        var w = new ImapResponseWriter(o);
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(() => w.UntaggedAsync("line " + new string('z', 500) + i, default))));
        var lines = Out(o).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(50, lines.Length);
        Assert.All(lines, l => Assert.Matches(@"^\* line z{500}\d+$", l));
    }

    private sealed class TrickleStream(byte[] data) : Stream
    {
        private int _p;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Yield();
            if (_p >= data.Length || buffer.Length == 0) return 0;
            buffer.Span[0] = data[_p++];
            return 1;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
