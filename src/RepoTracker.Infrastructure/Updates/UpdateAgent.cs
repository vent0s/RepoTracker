using System.Diagnostics;
using RepoTracker.Infrastructure.Runtime;

namespace RepoTracker.Infrastructure.Updates;

// The signed candidate's apphost is copied as RepoTracker.Updater.exe so no live runtime DLL is locked.
public static class UpdateAgent
{
    internal const string HostName = "RepoTracker.Updater.exe";
    public const int IncompleteRollback = 4;
    private const string Lock = ".repotracker-update.lock";
    private const string SessionVariable = "REPOTRACKER_UPDATE_SESSION";
    private const string OutcomeVariable = "REPOTRACKER_UPDATE_OUTCOME";
    private const string AgentVariable = "REPOTRACKER_UPDATE_AGENT";

    public static bool IsHelper => Path.GetFileName(Environment.ProcessPath) == HostName;
    public static bool IsStartingUpdate => Environment.GetEnvironmentVariable(OutcomeVariable) == "verify";
    public static bool IsBusy => File.Exists(Path.Combine(AppContext.BaseDirectory, Lock)) && !IsStartingUpdate;

    public static int Run(string[] args)
    {
        try
        {
            if (!IsHelper || args is not ["--apply-update", _, _, "minimized" or "normal"] ||
                !int.TryParse(args[1], out var parent) || parent < 0 || !Path.IsPathFullyQualified(args[2])) return 2;
            var candidate = new DirectoryInfo(UpdatePackage.DirectoryPath(AppContext.BaseDirectory));
            var work = candidate.Parent!;
            if (!work.Name.StartsWith(PreparedUpdate.Prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(work.Name[PreparedUpdate.Prefix.Length..], "N", out var id)) return 2;
            var root = work.Parent!.FullName;
            var session = new PreparedUpdate(root, id);
            if (!string.Equals(session.Candidate, candidate.FullName, StringComparison.OrdinalIgnoreCase)) return 2;
            var log = new SessionLog(args[2]);
            var index = UpdatePackage.LocalFile(session.Work, UpdateSource.Feed);
            if (new FileInfo(index).Length > UpdateSource.MaxFeed) return 2;
            var plan = new UpdatePlan(root, null, File.ReadAllBytes(UpdatePackage.LocalFile(session.Work, "before.json")),
                File.ReadAllBytes(index), SignedRelease.PublicKey);
            if (!plan.Available || FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).FileVersion != plan.NewVersion + ".0") return 2;
            using var ready = EventWaitHandle.OpenExisting(session.EventName("ready"));
            using var proceed = EventWaitHandle.OpenExisting(session.EventName("proceed"));
            using var caller = parent == 0 ? null : Process.GetProcessById(parent);
            if (caller != null && !string.Equals(caller.MainModule?.FileName, Path.Combine(root, UpdatePackage.App), StringComparison.OrdinalIgnoreCase)) return 2;
            var profile = args[2];
            var minimized = args[3] == "minimized";
            using (var lease = new FileStream(Path.Combine(root, Lock), FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                using var registration = UpdateRegistration.Open(root, plan.CurrentVersion);
                plan.CheckBaseline(CancellationToken.None);
                EnsureIdle(root, parent);
                ready.Set();
                if (!proceed.WaitOne(TimeSpan.FromSeconds(45)) || caller?.WaitForExit(90000) == false) return 2;
                log.Write("update.applying:" + plan.NewVersion);
                try
                {
                    EnsureIdle(root, 0);
                    UpdateTransaction.Apply(session, plan, registration, () => StartAndCheck(root, profile, minimized, session));
                    log.Write("update.completed:" + plan.NewVersion);
                    return 0;
                }
                catch (UpdateException error) when (error.Issue == UpdateIssue.Rollback)
                {
                    log.Write("update.recovery-required:" + session.Id.ToString("N"));
                    return IncompleteRollback; // Preserve the backup, never start a mixed installation.
                }
                catch (Exception error)
                {
                    log.Write("update.rolled-back:" + (error is UpdateException issue ? issue.Issue.ToString() : error.GetType().Name));
                    plan.CheckBaseline(CancellationToken.None);
                }
            }
            using var restored = Start(root, profile, minimized, session, "rollback");
            return 3;
        }
        catch (Exception) { return 2; }
    }

    private static void EnsureIdle(string root, int except)
    {
        var exe = Path.Combine(root, UpdatePackage.App);
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(UpdatePackage.App)))
        {
            using (process)
            {
                if (process.Id == except || process.HasExited) continue;
                try
                {
                    if (string.Equals(exe, process.MainModule?.FileName, StringComparison.OrdinalIgnoreCase))
                        throw new UpdateException(UpdateIssue.Busy);
                }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
        }
    }

    private static Process Start(string root, string profile, bool minimized, PreparedUpdate session, string outcome)
    {
        var info = new ProcessStartInfo(Path.Combine(root, UpdatePackage.App)) { UseShellExecute = false, WorkingDirectory = root };
        info.ArgumentList.Add("--profile");
        info.ArgumentList.Add(profile);
        if (minimized) info.ArgumentList.Add("--minimized");
        info.Environment[SessionVariable] = session.Id.ToString("N");
        info.Environment[OutcomeVariable] = outcome;
        info.Environment[AgentVariable] = Environment.ProcessId.ToString();
        return Process.Start(info) ?? throw new UpdateException(UpdateIssue.Launch);
    }

    private static bool StartAndCheck(string root, string profile, bool minimized, PreparedUpdate session)
    {
        using var healthy = new EventWaitHandle(false, EventResetMode.ManualReset, session.EventName("healthy"));
        using var commit = new EventWaitHandle(false, EventResetMode.ManualReset, session.EventName("commit"));
        using var process = Start(root, profile, minimized, session, "verify");
        try
        {
            if (PreparedUpdate.WaitFor(healthy, process, TimeSpan.FromSeconds(45)))
            {
                commit.Set();
                return true;
            }
            return false;
        }
        finally
        {
            // Only a child launched here and still waiting for acceptance can be terminated.
            if (!commit.WaitOne(0) && !process.HasExited)
            {
                process.Kill();
                process.WaitForExit(10000);
            }
        }
    }

    // Called by the new primary only after profile load, window creation and tray registration.
    public static string? ConfirmStartup()
    {
        var outcome = Environment.GetEnvironmentVariable(OutcomeVariable);
        if (outcome is not ("verify" or "rollback")) return null;
        if (!Guid.TryParseExact(Environment.GetEnvironmentVariable(SessionVariable), "N", out var id) ||
            !int.TryParse(Environment.GetEnvironmentVariable(AgentVariable), out var pid)) throw new UpdateException(UpdateIssue.Launch);
        foreach (var variable in new[] { OutcomeVariable, SessionVariable, AgentVariable })
            Environment.SetEnvironmentVariable(variable, null);
        var session = new PreparedUpdate(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), id);
        if (outcome == "verify")
        {
            using var healthy = EventWaitHandle.OpenExisting(session.EventName("healthy"));
            using var commit = EventWaitHandle.OpenExisting(session.EventName("commit"));
            healthy.Set();
            if (!commit.WaitOne(TimeSpan.FromSeconds(20))) throw new UpdateException(UpdateIssue.Launch);
        }
        _ = Task.Run(() =>
        {
            try
            {
                using var helper = Process.GetProcessById(pid);
                if (!helper.WaitForExit(30000)) return;
            }
            catch (ArgumentException) { } // Already exited.
            if (File.Exists(Path.Combine(session.Work, UpdateSource.Feed))) session.RemoveFiles();
        });
        return outcome == "verify" ? "Update.Installed" : "Update.Restored";
    }
}
