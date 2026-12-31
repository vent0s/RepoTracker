using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using RepoTracker.Core.Localization;
using RepoTracker.Infrastructure.Updates;

namespace RepoTracker.Desktop;

public partial class SettingsWindow
{
    private UpdatePlan? update;
    private CancellationTokenSource? updateCancellation;
    private bool updatesLoaded;
    private static string? UpdateProfile => (Application.Current as App)?.ProfilePath;

    private void LoadUpdates(object sender, RoutedEventArgs e)
    {
        if (updatesLoaded) return;
        updatesLoaded = true;
        AppVersion.Text = Text.Format("Update.Current", typeof(App).Assembly.GetName().Version!.ToString(3));
        var address = UpdateClient.DefaultSource;
        if (UpdateProfile is { } profile)
        {
            var file = Path.Combine(profile, "update-source.txt");
            try { if (File.Exists(file) && new FileInfo(file).Length is > 0 and < 8193) address = File.ReadAllText(file).Trim(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        UpdateAddress.Text = address;
        ShowUpdateStatus((Application.Current as App)?.UpdateOutcome ?? "Update.Idle", Text.Get("Update.Manual"));
    }

    private void ShowUpdateStatus(string title, string details)
    {
        UpdateStatus.Text = Text.Get(title);
        UpdateDetails.Text = details;
    }

    private void ResetUpdateSource(object sender, RoutedEventArgs e) => UpdateAddress.Text = UpdateClient.DefaultSource;
    private void UseLocalSource(object sender, RoutedEventArgs e) => UpdateAddress.Text = UpdateClient.LocalSource;
    private void UpdateAddressChanged(object sender, RoutedEventArgs e)
    {
        update = null;
        ApplyButton.Visibility = Visibility.Collapsed;
        ShowUpdateStatus("Update.Idle", Text.Get("Update.Manual"));
    }

    private void SaveUpdateAddress(string address)
    {
        if (UpdateProfile is not { } profile || !Model.CanEdit) return;
        var file = Path.Combine(profile, "update-source.txt");
        var temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            if (!File.Exists(file) && address == UpdateClient.DefaultSource) return;
            if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return;
            File.WriteAllText(temp, address);
            File.Move(temp, file, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Feedback.Text = Text.Get("Update.SaveSourceFailed"); }
    }

    private async void CheckForUpdates(object sender, RoutedEventArgs e)
    {
        var address = UpdateAddress.Text.Trim();
        update = null;
        await WithUpdateControls(async token =>
        {
            ShowUpdateStatus("Update.Checking", Text.Get("Update.Manual"));
            var result = await Task.Run(() => new UpdateClient(AppContext.BaseDirectory, address).CheckAsync(token), token);
            token.ThrowIfCancellationRequested();
            SaveUpdateAddress(address);
            if (result.Available)
            {
                update = result;
                ShowUpdateStatus("Update.Available", Text.Format("Update.Summary", result.NewVersion, result.Count, Size(result.DownloadBytes)));
            }
            else ShowUpdateStatus(result.NewVersion == result.CurrentVersion ? "Update.Latest" : "Update.Ahead", Text.Get("Update.Manual"));
        });
    }

    private async void InstallUpdate(object sender, RoutedEventArgs e)
    {
        if (update is not { } plan || UpdateProfile is not { } profile || Model.IsBusy) return;
        var window = (MainWindow)Owner;
        var handedOff = false;
        await WithUpdateControls(async token =>
        {
            ShowUpdateStatus("Update.Preparing", Text.Get("Update.RestartHint"));
            var progress = new Progress<UpdateProgress>(p =>
            {
                if (updateCancellation?.Token != token || !CancelUpdateButton.IsEnabled) return;
                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = 100.0 * p.Received / Math.Max(p.DownloadBytes, 1);
                UpdateDetails.Text = Text.Format("Update.Downloading", p.Completed, p.Total, Size(p.Received), Size(p.DownloadBytes));
            });
            using var prepared = await plan.PrepareAsync(progress, token);
            token.ThrowIfCancellationRequested();
            CancelUpdateButton.IsEnabled = false;
            UpdateProgressBar.IsIndeterminate = true;
            ShowUpdateStatus("Update.Restarting", Text.Get("Update.RestartHint"));
            using var process = await prepared.StartAsync(profile, minimized: false);
            handedOff = true;
        });
        if (handedOff)
        {
            Close();
            _ = window.Dispatcher.BeginInvoke(window.Close);
        }
    }

    private static string Size(long bytes) => bytes < 1024 * 1024 ? $"{bytes / 1024d:0.#} KiB" : $"{bytes / (1024d * 1024):0.##} MiB";
    private void CancelUpdate(object sender, RoutedEventArgs e) => updateCancellation?.Cancel();

    private async Task WithUpdateControls(Func<CancellationToken, Task> run)
    {
        if (saving) return;
        using var cancellation = new CancellationTokenSource();
        updateCancellation = cancellation;
        saving = true;
        Feedback.Text = "";
        foreach (TabItem tab in Tabs.Items) if (tab != UpdatesTab) tab.IsEnabled = false;
        SourceControls.IsEnabled = FinishButton.IsEnabled = false;
        CheckButton.Visibility = ApplyButton.Visibility = Visibility.Collapsed;
        CancelUpdateButton.Visibility = UpdateProgressBar.Visibility = Visibility.Visible;
        CancelUpdateButton.IsEnabled = UpdateProgressBar.IsIndeterminate = true;
        try { await run(cancellation.Token); }
        catch (OperationCanceledException) { ShowUpdateStatus("Update.Canceled", Text.Get("Update.Unchanged")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or Win32Exception or ArgumentException or NotSupportedException)
        {
            update = null;
            var detail = error is UpdateException issue ? "Update.Error." + issue.Issue :
                error is HttpRequestException or DirectoryNotFoundException ? "Update.Error.Source" : "Update.Error.IO";
            ShowUpdateStatus("Update.Failed", Text.Get(detail));
        }
        finally
        {
            saving = false;
            updateCancellation = null;
            foreach (TabItem tab in Tabs.Items) tab.IsEnabled = true;
            SourceControls.IsEnabled = FinishButton.IsEnabled = true;
            CancelUpdateButton.Visibility = UpdateProgressBar.Visibility = Visibility.Collapsed;
            CheckButton.Visibility = Visibility.Visible;
            ApplyButton.Visibility = update != null ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
