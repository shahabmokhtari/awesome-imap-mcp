namespace AwesomeImapMcp.ImapServer.Auth;

/// <summary>Atomic writes of secret-bearing files, readable and writable by the owner only on Unix.</summary>
internal static class OwnerOnlyFile
{
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>
    /// Writes <paramref name="contents"/> to a fresh temp file in the target's directory, then renames
    /// it over <paramref name="path"/>. Readers see the old file or the new one, never a partial one.
    /// <paramref name="beforeRename"/> sees the finished temp file (whose write time and length the
    /// rename keeps), so a caller can record what it wrote without looking at the target afterwards.
    /// </summary>
    public static void WriteAllTextAtomic(string path, string contents, Action<FileInfo>? beforeRename = null)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerReadWrite;
            using (var stream = new FileStream(temp, options))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(contents);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            beforeRename?.Invoke(new FileInfo(temp));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
        }
    }
}
