using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using RepoTracker.Core.Localization;
using RepoTracker.Desktop.ViewModels;
using RepoTracker.Desktop.Windows;
using RepoTracker.Tests.Shared;

namespace RepoTracker.Desktop.TestHost;

internal sealed partial class WindowProbe
{
    private async Task CheckTrayAlerts(MainWindow panel, TrayIcon tray, TestNotifyIconData data)
    {
        var registry = panel.Model.Registry;
        var normal = tray.CurrentIcon;
        Require(normal != 0 && tray.Tooltip == "RepoTracker", "Empty profile showed an alert.");
        SaveTrayFrame(normal, "tray-normal.png");
        panel.CollapsePanel();
        await registry.SetCollapsedAsync(null, true);
        var area = new TestWorkspace(Path.Combine(outputDirectory, "worktrees"));
        // The search covers the entire path, so a common parent like "projects" must not match.
        var first = await area.CreateDetachedRepositoryAsync("orchard-ui");
        await TestWorkspace.CommitFixtureAsync(first);
        var id = (await registry.AddAsync(first, null)).Repository.Id;
        RepositoryRow Row(Guid rowId) => panel.Model.Groups.Single().Repositories.Single(row => row.Id == rowId);
        await WaitFor(() => Row(id).Status.Data?.IsDirty == false);
        Require(tray.CurrentIcon == normal, "Clean worktree triggered an alert.");
        Require(Shell_NotifyIcon(2, ref data), "Could not simulate a missing shell entry.");
        await File.AppendAllTextAsync(Path.Combine(first, "keep.txt"), "changed");
        await WaitFor(() => tray.CurrentIcon != normal && tray.Tooltip == Text.Format("Tray.AlertTip", 1));
        Require(Shell_NotifyIcon(1, ref data), "First alert failed to re-register a missing shell entry.");
        var alert = tray.CurrentIcon;
        SaveTrayFrame(alert, "tray-alert.png");
        var second = await area.CreateDetachedRepositoryAsync("archive");
        var other = (await registry.AddAsync(second, null)).Repository.Id;
        await WaitFor(() => tray.Tooltip == Text.Format("Tray.AlertTip", 2));
        Require(tray.CurrentIcon == alert && !panel.IsVisible && !panel.Model.Groups.Single().IsExpanded,
            "Dirty checks changed the icon handle or opened a hidden panel or group.");
        Require(Shell_NotifyIcon(2, ref data), "Could not remove isolated alert icon.");
        SendMessage(tray.Handle, RegisterWindowMessage("TaskbarCreated"), 0, 0);
        Require(Shell_NotifyIcon(1, ref data) && tray.CurrentIcon == alert && tray.Tooltip == Text.Format("Tray.AlertTip", 2),
            "Recreated shell lost the dirty indicator.");
        checks.Add("Hidden panel and collapsed group: a real file edit and an untracked file update the icon and count. Shell recreation keeps the alert.");

        await registry.SetCollapsedAsync(null, false);
        panel.RestorePanel();
        await ChangeFromRow("Tray.MuteAction", true);
        Require(tray.Tooltip == Text.Format("Tray.AlertTip", 1) && Row(id).StatusBadges[0].Glyph == "●",
            "Muting removed the actual dirty state or muted the other repository.");
        panel.UpdateLayout();
        Require(Descendants(panel).OfType<FrameworkElement>().Any(item => item.IsVisible &&
            AutomationProperties.GetAutomationId(item) == "TrayMutedIndicator" && item.DataContext == Row(id)),
            "Muted worktree has no visible indication.");
        await registry.SetCollapsedAsync(null, true);
        var settings = InspectSettings();
        panel.ShowSettings();
        await settings;
        Require(tray.CurrentIcon == alert && tray.Tooltip == Text.Format("Tray.AlertTip", 1), "Restoring an alert did not take effect.");
        panel.CollapsePanel();
        await TestWorkspace.CommitFixtureAsync(second);
        await WaitFor(() => Row(other).Status.Data?.IsDirty == false && tray.CurrentIcon == normal);
        Require(tray.Tooltip == "RepoTracker" && !panel.IsVisible, "Commit did not restore the normal hidden tray.");
        await registry.SetCollapsedAsync(null, false);
        panel.RestorePanel();
        await ChangeFromRow("Tray.RestoreAction", false);
        Require(tray.CurrentIcon == alert, "Unmuting a modified repository did not restore its alert.");
        await registry.RemoveAsync(id);
        Require(tray.CurrentIcon == normal && tray.Tooltip == "RepoTracker", "Removed repository still triggers an alert.");
        checks.Add("Row and settings toggles update immediately, preserve dirty rows, recover after failed writes, and support search and live filters. Commit and removal clear the final alert.");

        async Task ChangeFromRow(string action, bool muted)
        {
            panel.UpdateLayout();
            var button = RowButton(panel, id, "RepositoryActions");
            Invoke(button);
            await WaitFor(() => button.ContextMenu?.IsOpen == true);
            var menu = button.ContextMenu!;
            Invoke(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Text.Get(action))));
            menu.IsOpen = false;
            await WaitFor(() => Row(id).TrayAlertMuted == muted && !panel.Model.IsBusy && !panel.IsAutoCollapseSuspended);
        }

        async Task InspectSettings()
        {
            await WaitFor(() => application.Windows.OfType<SettingsWindow>().Any(window => window.IsVisible));
            var dialog = application.Windows.OfType<SettingsWindow>().Single();
            try
            {
                var tabs = (TabControl)dialog.FindName("Tabs");
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, Text.Get("Tray.Tab")));
                var list = (ItemsControl)dialog.FindName("TrayRepositories");
                var search = (TextBox)dialog.FindName("TraySearch");
                var filter = (ComboBox)dialog.FindName("TrayFilter");
                var feedback = (TextBlock)dialog.FindName("Feedback");
                await WaitFor(() => list.Items.Count == 2 && list.IsVisible);
                SaveImage(dialog, "tray-alerts.png");
                search.Text = "ORCHARD-UI";
                Require(list.Items.Count == 1 && list.Items[0] == Row(id), "Name search missed a hidden repository.");
                search.Text = second;
                Require(list.Items.Count == 1 && list.Items[0] == Row(other), "Path search failed.");
                search.Clear();
                filter.SelectedIndex = 1;
                await WaitFor(() => list.Items.Count == 1 && list.Items[0] == Row(other));
                CheckBox OtherSwitch()
                {
                    list.UpdateLayout();
                    return Descendants(list).OfType<CheckBox>().Single(box => box.DataContext == Row(other));
                }
                async Task ToggleOther()
                {
                    // Filtering rebuilds the item template. Wait for the actual checkbox to be ready for input.
                    await WaitFor(() => OtherSwitch() is { IsLoaded: true, IsVisible: true, IsEnabled: true });
                    var peer = new CheckBoxAutomationPeer(OtherSwitch());
                    ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
                }
                using (var lease = new FileStream(Path.Combine(outputDirectory, "profile", "state.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    await ToggleOther();
                    await WaitFor(() => tabs.IsEnabled && feedback.Text == Text.Get("Action.Failed"));
                    Require(OtherSwitch().IsChecked == false && tray.CurrentIcon == alert, "Failed save changed the alert or checkbox.");
                }
                await ToggleOther();
                await WaitFor(() => tabs.IsEnabled && list.Items.Count == 0 && tray.CurrentIcon == normal);
                Require(panel.Model.TrayAlerts.MutedCount == 2 && tray.Tooltip == "RepoTracker", "Muted worktrees still raise alerts.");
                filter.SelectedIndex = 2;
                await WaitFor(() => list.Items.Count == 2);
                await ToggleOther();
                await WaitFor(() => tabs.IsEnabled && list.Items.Count == 1 && list.Items[0] == Row(id));
            }
            finally { dialog.Close(); }
        }
    }

    private void SaveTrayFrame(nint icon, string fileName)
    {
        var frame = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var file = File.Create(Path.Combine(outputDirectory, fileName));
        encoder.Save(file);
    }
}
