using System.Text;

namespace AwesomeImapMcp.ImapServer.Wire;

/// <summary>IMAP mailbox-name encoding (RFC 3501 section 5.1.3). Never throws.</summary>
public static class ModifiedUtf7
{
    public static string Encode(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        var run = new List<byte>();
        foreach (var ch in s)
        {
            if (ch >= 0x20 && ch <= 0x7e)
            {
                FlushRun(sb, run);
                sb.Append(ch);
                if (ch == '&') sb.Append('-');
            }
            else
            {
                run.Add((byte)(ch >> 8));
                run.Add((byte)(ch & 0xff));
            }
        }
        FlushRun(sb, run);
        return sb.ToString();
    }

    /// <summary>Decodes a mailbox name; input that is not valid modified UTF-7 is returned unchanged.</summary>
    public static string Decode(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch < 0x20 || ch > 0x7e) return s;
            if (ch != '&') { sb.Append(ch); continue; }

            var end = s.IndexOf('-', i + 1);
            if (end < 0) return s;
            if (end == i + 1) { sb.Append('&'); i = end; continue; }

            var b64 = s.Substring(i + 1, end - i - 1).Replace(',', '/');
            if (b64.Length % 4 == 1) return s;
            b64 = b64.PadRight((b64.Length + 3) / 4 * 4, '=');
            var buf = new byte[b64.Length];
            if (!Convert.TryFromBase64String(b64, buf, out var n) || n == 0 || n % 2 != 0) return s;
            for (var j = 0; j < n; j += 2) sb.Append((char)((buf[j] << 8) | buf[j + 1]));
            i = end;
        }
        return sb.ToString();
    }

    private static void FlushRun(StringBuilder sb, List<byte> run)
    {
        if (run.Count == 0) return;
        var b64 = Convert.ToBase64String(run.ToArray()).TrimEnd('=').Replace('/', ',');
        sb.Append('&').Append(b64).Append('-');
        run.Clear();
    }
}
