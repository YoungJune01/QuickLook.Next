using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal static class UpdateMonitor
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);

    // Called on the tray owner's dispatcher; it stops with that window's lifetime.
    public static async Task RunAsync(Action<UpdateMetadata> onAvailable, CancellationToken cancellationToken)
    {
        if (!ReleaseVersion.TryParse(ApplicationVersion.Current, out ReleaseVersion? installed))
            return;

        ReleaseVersion lastAnnounced = installed!;
        try
        {
            await Task.Delay(InitialDelay, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
            do
            {
                UpdateMetadata? metadata = null;
                try { metadata = await UpdateChecker.CheckAsync(cancellationToken); }
                catch (Exception ex) when (UpdateChecker.IsCheckFailure(ex) && !cancellationToken.IsCancellationRequested)
                {
                    // Offline or invalid metadata must not interrupt normal preview use.
                    DiagLog.Write("Update", "background check failed: " + ex.GetType().Name);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (metadata is not null && metadata.SupportsWindowsBuild(Environment.OSVersion.Version.Build)
                    && metadata.Version.CompareTo(lastAnnounced) > 0)
                {
                    lastAnnounced = metadata.Version;
                    onAvailable(metadata);
                }
            } while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
