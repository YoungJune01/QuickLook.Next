using System.Text;

namespace QuickLook.Next.App;

internal enum ExternalPreviewAction
{
    Toggle,
    Switch,
}

internal readonly record struct ExternalPreviewRequest(ExternalPreviewAction Action, string Path);

// A one-way, single-line transport. This layer deliberately never touches the filesystem.
internal static class ExternalPreviewProtocol
{
    public const int MaximumRequestBytes = 131_072;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // Read through the client's disconnect, not just its first LF, so a second line or
    // trailing data cannot be interpreted as a valid request. The caller supplies a deadline.
    public static async Task<ExternalPreviewRequest?> ReadAsync(Stream stream, Memory<byte> buffer, CancellationToken token)
    {
        if (buffer.Length != MaximumRequestBytes + 1)
            throw new ArgumentException("Invalid request buffer size.", nameof(buffer));

        int length = 0;
        while (length <= MaximumRequestBytes)
        {
            int read = await stream.ReadAsync(buffer[length..], token).ConfigureAwait(false);
            if (read == 0)
                return Parse(buffer.Span[..length]);
            length += read;
        }
        return null;
    }

    public static ExternalPreviewRequest? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > MaximumRequestBytes || bytes[^1] != (byte)'\n')
            return null;
        bytes = bytes[..^1];
        if (!bytes.IsEmpty && bytes[^1] == (byte)'\r')
            bytes = bytes[..^1];

        ExternalPreviewAction action;
        if (bytes.StartsWith("Toggle|"u8))
        {
            action = ExternalPreviewAction.Toggle;
            bytes = bytes[7..];
        }
        else if (bytes.StartsWith("Switch|"u8))
        {
            action = ExternalPreviewAction.Switch;
            bytes = bytes[7..];
        }
        else
            return null;

        string path;
        try { path = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
        if (path.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0 || path.Contains('|') || !IsAbsoluteWindowsPath(path))
            return null;
        return new ExternalPreviewRequest(action, path);
    }

    // Lexical Windows file/folder paths only; don't resolve, normalize, or probe them here.
    // Permit drive roots, UNC shares, and extended filesystem paths, not Win32 device names.
    private static bool IsAbsoluteWindowsPath(ReadOnlySpan<char> path)
    {
        if (IsDriveAbsolute(path))
            return true;
        if (path.Length < 3 || !IsSeparator(path[0]) || !IsSeparator(path[1]))
            return false;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = path[4..];
            if (IsDriveAbsolute(path))
                return true;
            if (path.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
                return HasUncShare(path[4..]);
            return path.Length >= 45 && path.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase)
                && path[43] == '}' && path[44] == '\\' && Guid.TryParseExact(path.Slice(7, 36), "D", out _);
        }
        return HasUncShare(path[2..]);
    }

    private static bool IsDriveAbsolute(ReadOnlySpan<char> path)
        => path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && IsSeparator(path[2]);

    private static bool HasUncShare(ReadOnlySpan<char> path)
    {
        int serverEnd = path.IndexOfAny('\\', '/');
        if (serverEnd <= 0 || path[..serverEnd].SequenceEqual(".") || path[..serverEnd].SequenceEqual("?"))
            return false;
        ReadOnlySpan<char> share = path[(serverEnd + 1)..];
        return !share.IsEmpty && !IsSeparator(share[0]);
    }

    private static bool IsSeparator(char value) => value is '\\' or '/';
}
