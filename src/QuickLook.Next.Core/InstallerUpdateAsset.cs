namespace QuickLook.Next.Core;

/// <summary>An installer from this project's stable GitHub release, never an arbitrary feed URL.</summary>
public sealed class InstallerUpdateAsset
{
    public const long MaxBytes = 256L * 1024 * 1024;
    public Uri DownloadUri { get; }
    public string Sha256 { get; }
    public long Length { get; }

    private InstallerUpdateAsset(Uri downloadUri, string sha256, long length)
        => (DownloadUri, Sha256, Length) = (downloadUri, sha256, length);

    internal static InstallerUpdateAsset Parse(string tag, string version, string file, string url, string sha256, long length)
    {
        if (file != $"QuickLook.Next-Setup-{version}-win-x64.exe"
            || !url.Equals($"{ProjectRepository.DownloadPrefix}{tag}/{file}", StringComparison.Ordinal)
            || sha256.Length != 64 || sha256.Any(static character => !Uri.IsHexDigit(character))
            || length is <= 0 or > MaxBytes)
            throw new FormatException("Invalid installer metadata.");
        return new InstallerUpdateAsset(new Uri(url), sha256, length);
    }
}
