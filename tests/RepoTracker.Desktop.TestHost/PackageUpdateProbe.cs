using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using RepoTracker.Infrastructure.Updates;

namespace RepoTracker.Desktop.TestHost;

internal static partial class PackageProbe
{
    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    // The caller owns a disposable portable copy. All input goes through the real published UI.
    public static int CheckUpdateWindow(string exe, string profile, string feed)
    {
        var evidence = Directory.GetParent(profile)!.FullName;
        phasePath = Path.Combine(evidence, "update-phase.txt");
        try
        {
            var state = Path.Combine(profile, "state.json");
            var before = File.ReadAllBytes(state);
            var initialDirectories = Directory.GetDirectories(Path.GetDirectoryName(exe)!, ".repotracker-update-*");
            using var current = Start(exe, profile);
            var panel = Panel(current, profile);
            var settings = OpenUpdateTab(panel);
            var address = (ValuePattern)ById(settings, "UpdateAddress").GetCurrentPattern(ValuePattern.Pattern);
            Require(address.Current.Value == UpdateClient.ReleaseSource, "New profiles must check GitHub by default.");
            Invoke(ById(settings, "LocalSource"));
            Wait(() => address.Current.Value == UpdateClient.LocalSource, "Local test source selected");
            Invoke(ById(settings, "GitHubSource"));
            Wait(() => address.Current.Value == UpdateClient.ReleaseSource, "GitHub default restored");
            address.SetValue(feed);
            Invoke(ById(settings, "CheckForUpdates"));
            Wait(() => HasText(settings, "发现新版本"), "Signed update offered in settings");
            Require(ById(settings, "UpdateDetails").Current.Name.Contains("1 个文件有变化"),
                "The synthetic one-file delta was not reported accurately.");
            Phase("Confirm update through the real settings dialog");
            Invoke(ById(settings, "InstallUpdate"));
            Require(current.WaitForExit(120000) && current.ExitCode == 0, "Original process did not hand off cleanly.");
            var clock = Stopwatch.StartNew();
            Process? restarted = null;
            while (restarted is null && clock.Elapsed < TimeSpan.FromSeconds(110))
            {
                foreach (var item in Process.GetProcessesByName("RepoTracker.Desktop"))
                {
                    if (!item.HasExited && string.Equals(item.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                        restarted = item;
                    else item.Dispose();
                }
                if (restarted == null) Thread.Sleep(200);
            }
            using var next = restarted ?? throw new TimeoutException("Updated instance did not start.");
            panel = Panel(next, profile);
            settings = OpenUpdateTab(panel);
            Wait(() => HasText(settings, "更新成功，新版本已正常启动。"), "Updated application startup confirmation");
            var saved = ((ValuePattern)ById(settings, "UpdateAddress").GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
            Require(saved == feed, "Saved update source did not survive restart.");
            Invoke(ById(settings, "CheckForUpdates"));
            Wait(() => HasText(settings, "已是此更新源的最新版本"), "Same-version update was offered twice");
            CloseSettings(panel, settings, "CheckForUpdates");
            Wait(() => !Directory.EnumerateDirectories(Path.GetDirectoryName(exe)!, ".repotracker-update-*")
                .Except(initialDirectories).Any(), "Update helper cleanup");
            // The update helper owns the restarted process. Keep the native handle alive
            // across exit because Process.ExitCode requires a process started by this object.
            var handle = next.SafeHandle;
            ((WindowPattern)panel.GetCurrentPattern(WindowPattern.Pattern)).Close();
            Require(next.WaitForExit(15000) && GetExitCodeProcess(handle, out var code) && code == 0,
                "Updated instance did not exit cleanly.");
            WaitForTrayEvent(profile, "tray.removed", 2);
            Require(before.SequenceEqual(File.ReadAllBytes(state)), "Update settings modified the repository state.");
            Phase("PASS: manual check, explicit install, normal restart, saved source and same-version check.");
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(evidence, "update-error.txt"), error.ToString());
            return 1;
        }

        static AutomationElement OpenUpdateTab(AutomationElement panel)
        {
            Invoke(ById(panel, "Settings"));
            var settings = OwnedDialog(panel, "WindowSettings");
            var tab = ById(settings, "UpdatesTab");
            ((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            Wait(() => FindById(settings, "UpdateAddress") is { Current.IsEnabled: true }, "Update tab ready");
            return settings;
        }
    }
}
