using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

public sealed partial class SettingsWindow
{
    private readonly Action _exitForUpdate;
    private readonly InstalledUpdateTarget? _updateTarget = InstalledUpdateTarget.Detect();
    private bool _updateCheckBusy;
    private string? _updateReleaseUrl;
    private CancellationTokenSource? _updateCheckCts;
    private CancellationTokenSource? _updateDownloadCts;
    private InstallerUpdateAsset? _installerAsset;
    private StagedInstaller? _stagedInstaller;

    private void CloseUpdates()
    {
        _updateCheckCts?.Cancel();
        _updateDownloadCts?.Cancel();
        _stagedInstaller?.Dispose();
        _stagedInstaller = null;
    }

    private void SetUpdateAction(string? text)
    {
        UpdateActionButton.Content = text;
        UpdateActionButton.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnUpdateActionClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _updateCheckBusy) return;
        if (_updateDownloadCts is { } active)
        {
            active.Cancel();
            return;
        }
        if (_stagedInstaller is { } staged && _updateTarget is { } target)
        {
            try
            {
                if (InstalledUpdateTarget.Detect() != target)
                    throw new IOException("The registered installation changed.");
                staged.Launch(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            {
                DiagLog.Write("Update", "installer launch failed: " + ex.GetType().Name);
                UpdateInfo.Severity = InfoBarSeverity.Error;
                UpdateInfo.Title = UiStrings.UpdateInstallFailedTitle;
                UpdateInfo.Message = UiStrings.UpdateInstallFailedMessage;
                return;
            }
            staged.Dispose();
            _stagedInstaller = null;
            SetUpdateAction(null);
            _exitForUpdate();
            return;
        }
        if (_installerAsset is not { } asset) return;

        using var cancellation = new CancellationTokenSource();
        _updateDownloadCts = cancellation;
        CheckUpdatesButton.IsEnabled = false;
        UpdateInfo.IsClosable = false;
        UpdateInfo.Severity = InfoBarSeverity.Informational;
        UpdateInfo.Title = UiStrings.UpdateDownloadingTitle;
        UpdateInfo.Message = UiStrings.Format(UiStrings.UpdateDownloadProgressFormat, 0);
        SetUpdateAction(UiStrings.UpdateCancelDownload);
        QueueResizeToContent();
        var progress = new Progress<int>(percent =>
        {
            if (!_closed && ReferenceEquals(_updateDownloadCts, cancellation) && !cancellation.IsCancellationRequested)
                UpdateInfo.Message = UiStrings.Format(UiStrings.UpdateDownloadProgressFormat, percent / 100d);
        });
        try
        {
            StagedInstaller installer = await StagedInstaller.DownloadAsync(asset, progress, cancellation.Token);
            if (_closed || cancellation.IsCancellationRequested)
            {
                installer.Dispose();
                cancellation.Token.ThrowIfCancellationRequested();
                return;
            }
            _stagedInstaller = installer;
            UpdateInfo.Severity = InfoBarSeverity.Success;
            UpdateInfo.Title = UiStrings.UpdateReadyTitle;
            UpdateInfo.Message = UiStrings.UpdateReadyMessage;
            SetUpdateAction(UiStrings.UpdateRestartAction);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (_closed) return;
            UpdateInfo.Title = UiStrings.UpdateAvailableTitle;
            UpdateInfo.Message = UiStrings.UpdateCancelledMessage;
            SetUpdateAction(UiStrings.UpdateDownloadAction);
        }
        catch (Exception ex) when (UpdateChecker.IsCheckFailure(ex) || ex is UnauthorizedAccessException)
        {
            DiagLog.Write("Update", "installer download failed: " + ex.GetType().Name);
            if (_closed) return;
            UpdateInfo.Severity = InfoBarSeverity.Error;
            UpdateInfo.Title = UiStrings.UpdateDownloadFailedTitle;
            UpdateInfo.Message = UiStrings.UpdateDownloadFailedMessage;
            SetUpdateAction(UiStrings.UpdateDownloadAction);
        }
        finally
        {
            _updateDownloadCts = null;
            if (!_closed)
            {
                CheckUpdatesButton.IsEnabled = true;
                UpdateInfo.IsClosable = true;
                QueueResizeToContent();
            }
        }
    }

    internal void ShowAvailableUpdate(UpdateMetadata metadata)
    {
        if (_closed || _updateCheckBusy || _updateDownloadCts is not null || _stagedInstaller is not null) return;
        SetAvailableUpdate(metadata);
        QueueResizeToContent();
    }

    private void SetAvailableUpdate(UpdateMetadata metadata)
    {
        _updateReleaseUrl = metadata.ReleasePageUrl;
        UpdateInfo.Severity = InfoBarSeverity.Informational;
        UpdateInfo.Title = UiStrings.UpdateAvailableTitle;
        _installerAsset = _updateTarget is null ? null : metadata.Installer;
        UpdateInfo.Message = UiStrings.Format(_installerAsset is null ? UiStrings.UpdateAvailableMessageFormat
            : UiStrings.UpdateDownloadOfferFormat, metadata.VersionText, ApplicationVersion.Current);
        SetUpdateAction(_installerAsset is null ? null : UiStrings.UpdateDownloadAction);
        UpdateInfo.IsOpen = true;
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        if (_updateCheckBusy || _updateDownloadCts is not null || _closed) return;
        _updateCheckBusy = true;
        using var cancellation = new CancellationTokenSource();
        _updateCheckCts = cancellation;
        CheckUpdatesButton.IsEnabled = false;
        CheckUpdatesButtonText.Text = UiStrings.SettingsCheckingForUpdates;
        UpdateInfo.IsOpen = false;
        _updateReleaseUrl = null;
        _installerAsset = null;
        _stagedInstaller?.Dispose();
        _stagedInstaller = null;
        SetUpdateAction(null);
        try
        {
            UpdateMetadata metadata = await UpdateChecker.CheckAsync(cancellation.Token);
            if (_closed) return;
            if (!ReleaseVersion.TryParse(ApplicationVersion.Current, out ReleaseVersion? installed))
                throw new FormatException("Invalid installed version.");
            int comparison = installed!.CompareTo(metadata.Version);
            UpdateInfo.Severity = InfoBarSeverity.Success;
            if (comparison < 0)
            {
                if (metadata.SupportsWindowsBuild(Environment.OSVersion.Version.Build))
                    SetAvailableUpdate(metadata);
                else
                {
                    UpdateInfo.Severity = InfoBarSeverity.Warning;
                    UpdateInfo.Title = UiStrings.UpdateAvailableTitle;
                    UpdateInfo.Message = UiStrings.Format(UiStrings.UpdateWindowsRequiredFormat, metadata.VersionText, metadata.MinimumWindowsBuild);
                }
            }
            else if (comparison == 0)
            {
                UpdateInfo.Title = UiStrings.UpdateUpToDateTitle;
                UpdateInfo.Message = UiStrings.UpdateUpToDateMessage;
            }
            else
            {
                UpdateInfo.Title = UiStrings.UpdateNewerBuildTitle;
                UpdateInfo.Message = UiStrings.UpdateNewerBuildMessage;
            }
            UpdateInfo.IsOpen = true;
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
        catch (Exception ex) when (UpdateChecker.IsCheckFailure(ex))
        {
            DiagLog.Write("Settings", "update check failed: " + ex.GetType().Name);
            if (_closed) return;
            UpdateInfo.Severity = InfoBarSeverity.Error;
            UpdateInfo.Title = UiStrings.UpdateCheckFailedTitle;
            UpdateInfo.Message = UiStrings.UpdateCheckFailedMessage;
            UpdateInfo.IsOpen = true;
        }
        finally
        {
            _updateCheckBusy = false;
            _updateCheckCts = null;
            if (!_closed)
            {
                CheckUpdatesButton.IsEnabled = true;
                CheckUpdatesButtonText.Text = UiStrings.SettingsCheckForUpdates;
                QueueResizeToContent();
            }
        }
    }
}
