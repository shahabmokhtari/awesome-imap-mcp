using System.Text;

namespace AwesomeImapMcp.ImapServer.Wire;

/// <summary>
/// Reads and parses client commands from a byte stream. It owns a fixed 8 KiB read buffer
/// (commands may arrive split across reads or several to a read) and only ever holds the
/// current line, bounded by <see cref="MaxLineBytes"/>, plus the literal being read, bounded by
/// <see cref="MaxLiteralBytes"/>; an over-limit line or literal is rejected before it is buffered.
/// A synchronising literal's continuation request is sent only after its size has been accepted.
/// Not thread-safe: one reader per session, one read at a time.
/// </summary>
public sealed class ImapCommandReader(Stream input, ImapResponseWriter writer)
{
    private const int MaxListDepth = 16;
    private const int MaxLiteralsPerCommand = 16;

    private readonly ImapResponseWriter _writer = writer;
    private readonly byte[] _buf = new byte[8192];
    private readonly MemoryStream _line = new();
    private int _pos, _len;

    /// <summary>Longest accepted command line (excluding the line ending). Set by the session.</summary>
    public int MaxLineBytes { get; set; } = 8192;
    /// <summary>Largest accepted literal. Set by the session.</summary>
    public int MaxLiteralBytes { get; set; } = 1024;

    /// <summary>
    /// Reads one command; null on EOF (clean, or in the middle of a line or literal).
    /// Throws <see cref="ImapProtocolException"/>; I/O exceptions from the stream propagate.
    /// </summary>
    public async Task<ImapCommand?> ReadAsync(CancellationToken ct)
    {
        try
        {
            var line = await ReadLineAsync(ct).ConfigureAwait(false);
            var parser = new Parser(this, line, ct);
            try { return await parser.ParseCommandAsync().ConfigureAwait(false); }
            catch (ImapProtocolException ex) when (!ex.Fatal)
            {
                // Keep framing: a rejected command's trailing LITERAL+ data must not run as commands.
                await parser.SkipTrailingNonSyncLiteralsAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (EndOfInput) { return null; }
    }

    /// <summary>Reads one raw line (e.g. an AUTHENTICATE response); null on EOF.</summary>
    public async Task<string?> ReadContinuationLineAsync(CancellationToken ct)
    {
        try { return Encoding.UTF8.GetString(await ReadLineAsync(ct).ConfigureAwait(false)); }
        catch (EndOfInput) { return null; }
    }

    private sealed class EndOfInput : Exception;

    private static ImapProtocolException Fatal(string message) => new(message, fatal: true);

    private async Task FillAsync(CancellationToken ct)
    {
        var n = await input.ReadAsync(_buf.AsMemory(), ct).ConfigureAwait(false);
        if (n == 0) throw new EndOfInput();
        _pos = 0;
        _len = n;
    }

    // Accumulates up to LF, never holding more than MaxLineBytes (+1 for a CR) of the line.
    private async Task<byte[]> ReadLineAsync(CancellationToken ct)
    {
        var max = MaxLineBytes;
        _line.SetLength(0);
        while (true)
        {
            if (_pos == _len) await FillAsync(ct).ConfigureAwait(false);
            var lf = _buf.AsSpan(_pos, _len - _pos).IndexOf((byte)'\n');
            var take = lf < 0 ? _len - _pos : lf;
            if (_line.Length + take > (long)max + 1) throw Fatal("Command line too long");
            _line.Write(_buf, _pos, take);
            _pos += lf < 0 ? take : take + 1;
            if (lf >= 0) break;
        }
        var line = _line.ToArray();
        var length = line.Length > 0 && line[^1] == '\r' ? line.Length - 1 : line.Length;
        if (length > max) throw Fatal("Command line too long");
        return length == line.Length ? line : line[..length];
    }

    private async Task<byte[]> ReadExactAsync(int count, CancellationToken ct)
    {
        var data = new byte[count];
        var filled = Math.Min(count, _len - _pos);
        Buffer.BlockCopy(_buf, _pos, data, 0, filled);
        _pos += filled;
        while (filled < count)
        {
            var n = await input.ReadAsync(data.AsMemory(filled), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfInput();
            filled += n;
        }
        return data;
    }

    private sealed class Parser(ImapCommandReader owner, byte[] line, CancellationToken ct)
    {
        private byte[] _line = line;
        private int _p;
        private string? _tag;
        private int _literals;

        private bool AtEnd => _p >= _line.Length;

        private ImapProtocolException Bad(string message) => new(message, fatal: false, _tag);

        public async Task<ImapCommand> ParseCommandAsync()
        {
            if (_line.Length == 0) throw Bad("Empty command");

            var tag = ReadAtomText();
            if (tag.Length == 0 || tag.Contains('+')) throw Bad("Invalid tag");
            _tag = tag;
            if (AtEnd) throw Bad("Missing command");
            ExpectSpace();

            var name = ReadAtomText();
            if (name.Length == 0) throw Bad("Missing command");

            var args = new List<ImapToken>();
            while (!AtEnd)
            {
                ExpectSpace();
                args.Add(await ParseValueAsync(0).ConfigureAwait(false));
            }
            return new ImapCommand(tag, name.ToUpperInvariant(), args);
        }

        // After a syntax error: if the current line ends with a well-formed {n+}, discard those n
        // bytes and the line after them, repeating. Oversize or too many literals become fatal.
        public async Task SkipTrailingNonSyncLiteralsAsync()
        {
            while (TryGetTrailingNonSyncLength(out var digits))
            {
                if (digits.Length > 9 || int.Parse(digits) > owner.MaxLiteralBytes) throw Fatal("Literal too large");
                if (++_literals > MaxLiteralsPerCommand) throw Fatal("Too many literals in one command");
                await owner.ReadExactAsync(int.Parse(digits), ct).ConfigureAwait(false);
                _line = await owner.ReadLineAsync(ct).ConfigureAwait(false);
                _p = 0;
            }
        }

        private bool TryGetTrailingNonSyncLength(out string digits)
        {
            digits = "";
            var end = _line.Length;
            if (end < 4 || _line[end - 1] != '}' || _line[end - 2] != '+') return false;
            var i = end - 3;
            while (i >= 0 && _line[i] is >= (byte)'0' and <= (byte)'9') i--;
            if (i < 0 || _line[i] != '{' || i == end - 3) return false;
            digits = Encoding.ASCII.GetString(_line, i + 1, end - 3 - i);
            return true;
        }

        private void ExpectSpace()
        {
            if (AtEnd || _line[_p] != ' ') throw Bad("Syntax error: expected space");
            _p++;
        }

        private static bool IsAtomByte(byte b) =>
            b > 0x20 && b != 0x7f && b is not ((byte)'(' or (byte)')' or (byte)'{' or (byte)'"');

        private string ReadAtomText()
        {
            var start = _p;
            while (!AtEnd && IsAtomByte(_line[_p])) _p++;
            return Encoding.UTF8.GetString(_line, start, _p - start);
        }

        private async Task<ImapToken> ParseValueAsync(int depth)
        {
            if (AtEnd) throw Bad("Syntax error: unexpected end of line");
            return _line[_p] switch
            {
                (byte)'"' => ParseQuoted(),
                (byte)'(' => await ParseListAsync(depth).ConfigureAwait(false),
                (byte)'{' => await ParseLiteralAsync().ConfigureAwait(false),
                _ => ParseAtom(),
            };
        }

        private ImapToken ParseAtom()
        {
            var text = ReadAtomText();
            if (text.Length == 0) throw Bad("Syntax error: unexpected character");
            return new ImapToken(text.Equals("NIL", StringComparison.OrdinalIgnoreCase) ? ImapTokenKind.Nil : ImapTokenKind.Atom, text);
        }

        private ImapToken ParseQuoted()
        {
            _p++; // opening quote
            var bytes = new List<byte>();
            while (true)
            {
                if (AtEnd) throw Bad("Unterminated quoted string");
                var b = _line[_p++];
                if (b == '"') break;
                if (b == '\\')
                {
                    if (AtEnd || _line[_p] is not ((byte)'"' or (byte)'\\')) throw Bad("Invalid escape in quoted string");
                    b = _line[_p++];
                }
                else if (b is 0 or (byte)'\r' or (byte)'\n') throw Bad("Invalid character in quoted string");
                bytes.Add(b);
            }
            return new ImapToken(ImapTokenKind.Quoted, Encoding.UTF8.GetString(bytes.ToArray()));
        }

        private async Task<ImapToken> ParseListAsync(int depth)
        {
            if (depth >= MaxListDepth) throw Bad("List nested too deeply");
            _p++; // '('
            var items = new List<ImapToken>();
            if (!AtEnd && _line[_p] == ')') { _p++; return new ImapToken(ImapTokenKind.List, "", items); }
            while (true)
            {
                items.Add(await ParseValueAsync(depth + 1).ConfigureAwait(false));
                if (AtEnd) throw Bad("Unterminated list");
                var b = _line[_p++];
                if (b == ')') break;
                if (b != ' ') throw Bad("Syntax error in list");
            }
            return new ImapToken(ImapTokenKind.List, "", items);
        }

        private async Task<ImapToken> ParseLiteralAsync()
        {
            _p++; // '{'
            var digitsStart = _p;
            while (!AtEnd && _line[_p] is >= (byte)'0' and <= (byte)'9') _p++;
            var digits = Encoding.ASCII.GetString(_line, digitsStart, _p - digitsStart);
            var nonSync = !AtEnd && _line[_p] == '+';
            if (nonSync) _p++;
            if (digits.Length == 0 || AtEnd || _line[_p] != '}') throw Bad("Invalid literal length");
            _p++;
            if (!AtEnd) throw Bad("Literal marker must end the line");

            if (digits.Length > 9 || int.Parse(digits) > owner.MaxLiteralBytes) throw Fatal("Literal too large");
            if (++_literals > MaxLiteralsPerCommand) throw Fatal("Too many literals in one command");
            var size = int.Parse(digits);

            if (!nonSync) await owner._writer.ContinuationAsync("OK", ct).ConfigureAwait(false);
            var data = await owner.ReadExactAsync(size, ct).ConfigureAwait(false);

            // The command carries on in the next line.
            _line = await owner.ReadLineAsync(ct).ConfigureAwait(false);
            _p = 0;
            return new ImapToken(ImapTokenKind.Literal, Encoding.UTF8.GetString(data), null, data);
        }
    }
}
