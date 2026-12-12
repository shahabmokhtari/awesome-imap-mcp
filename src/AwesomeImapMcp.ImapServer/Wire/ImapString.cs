using System.Text;

namespace AwesomeImapMcp.ImapServer.Wire;

public static class ImapString
{
    /// <summary>
    /// Formats a string for the wire: a quoted string, or a <c>{n}\r\n</c> literal (n = UTF-8
    /// byte count) when the value holds CR, LF, any other control character or non-ASCII,
    /// none of which a quoted string may carry.
    /// </summary>
    public static string Quote(string value)
    {
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch > 0x7e)
                return $"{{{Encoding.UTF8.GetByteCount(value)}}}\r\n{value}";
        }
        var sb = new StringBuilder(value.Length + 2).Append('"');
        foreach (var ch in value)
        {
            if (ch is '"' or '\\') sb.Append('\\');
            sb.Append(ch);
        }
        return sb.Append('"').ToString();
    }
}
