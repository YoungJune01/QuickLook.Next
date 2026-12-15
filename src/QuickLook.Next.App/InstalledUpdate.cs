using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed record InstalledUpdateTarget(string Directory, string Language)
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{D45BE135-F979-4357-ACBF-AD0E3E271483}_is1";

    internal static InstalledUpdateTarget? Detect()
    {
        if (AppStorage.Current.IsPortable) return null;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            if (key?.GetValue("InstallLocation") is not string root || !Path.IsPathFullyQualified(root))
                return null;
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!string.Equals(Path.Combine(root, "App", "QuickLook.Next.App.exe"),
                Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                return null;
            string language = key.GetValue("Inno Setup: Language") as string == "zhCN" ? "zhCN" : "en";
            return new InstalledUpdateTarget(root, language);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            DiagLog.Write("Update", "installation detection failed: " + ex.GetType().Name);
            return null;
        }
    }
}

internal sealed class StagedInstaller(string path, FileStream verifiedFile) : IDisposable
{
    private bool _launched;

    internal static async Task<StagedInstaller> DownloadAsync(InstallerUpdateAsset asset,
        IProgress<int> progress, CancellationToken cancellationToken)
    {
        string settings = AppStorage.Current.SettingsDirectory;
        Directory.CreateDirectory(settings);
        if ((File.GetAttributes(settings) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Update settings directory cannot be a reparse point.");
        string cache = Path.Combine(settings, "updates");
        Directory.CreateDirectory(cache);
        if ((File.GetAttributes(cache) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Update cache cannot be a reparse point.");
        CleanAbandonedDownloads(cache);
        string path = Path.Combine(cache, $"setup-{Guid.NewGuid():N}.exe");
        FileStream? verified = null;
        bool created = false;
        bool complete = false;
        try
        {
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                created = true;
                await InstallerUpdateDownload.DownloadAsync(asset, output, progress, cancellationToken).ConfigureAwait(false);
            }

            // Hold the read-only handle through the user's confirmation and process creation. Verify
            // again on this handle so a file replaced between writing and reopening cannot run.
            verified = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            if (verified.Length != asset.Length || !CryptographicOperations.FixedTimeEquals(
                await SHA256.HashDataAsync(verified, cancellationToken).ConfigureAwait(false), Convert.FromHexString(asset.Sha256)))
                throw new InvalidDataException("Staged installer has changed.");
            cancellationToken.ThrowIfCancellationRequested();
            complete = true;
            return new StagedInstaller(path, verified);
        }
        finally
        {
            if (!complete)
            {
                verified?.Dispose();
                if (created) TryDelete(path);
            }
        }
    }

    internal void Launch(InstalledUpdateTarget target)
    {
        if (_launched) throw new InvalidOperationException("Installer already launched.");
        var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory };
        foreach (string argument in new[] { "/SILENT", "/NORESTART", "/NOCANCEL",
            $"/DIR={target.Directory}", $"/LANG={target.Language}",
            $"/QUICKLOOKUPDATEPID={Environment.ProcessId}" })
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new IOException("Could not start installer.");
        _launched = true;
    }

    public void Dispose()
    {
        verifiedFile.Dispose();
        if (!_launched) TryDelete(path);
    }

    private static void CleanAbandonedDownloads(string cache)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(cache, "setup-*.exe").Take(64))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (name.StartsWith("setup-", StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(6), "N", out _)
                    && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0
                    && File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-1))
                    TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
