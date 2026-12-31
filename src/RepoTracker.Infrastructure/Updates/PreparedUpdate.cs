using System.Diagnostics;
using System.Globalization;

namespace RepoTracker.Infrastructure.Updates;

// The caller keeps its window open until the independent, verified helper acknowledges the handoff.
public sealed class PreparedUpdate : IDisposable
{
    private bool handedOff;
    internal Guid Id { get; }
    internal string Work { get; }
    internal string Candidate => Path.Combine(Work, "candidate");
    internal string Host => Path.Combine(Candidate, UpdateAgent.HostName);
    internal const string Prefix = ".repotracker-update-";
    internal string EventName(string phase) => $@"Local\RepoTracker.Update.{Id:N}.{phase}";

    internal PreparedUpdate(string root, Guid id)
    {
        Id = id;
        Work = Path.Combine(root, Prefix + id.ToString("N"));
    }

    public Task<Process> StartAsync(string profile, bool minimized, bool waitForCaller = true) => Task.Run(() =>
    {
        if (handedOff || !Path.IsPathFullyQualified(profile)) throw new UpdateException(UpdateIssue.Launch);
        // A prepared update can outlive the download. Recheck the exact apphost and its
        // runtime before giving the detached process control of the installation.
        var feed = UpdatePackage.LocalFile(Work, UpdateSource.Feed);
        if (new FileInfo(feed).Length > UpdateSource.MaxFeed) throw new UpdateException(UpdateIssue.InvalidPackage);
        VerifyCandidate(SignedRelease.Read(File.ReadAllBytes(feed), SignedRelease.PublicKey), CancellationToken.None);
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName("ready"));
        using var proceed = new EventWaitHandle(false, EventResetMode.ManualReset, EventName("proceed"));
        var info = new ProcessStartInfo(Host)
        {
            WorkingDirectory = Candidate, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        info.ArgumentList.Add("--apply-update");
        info.ArgumentList.Add((waitForCaller ? Environment.ProcessId : 0).ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add(profile);
        info.ArgumentList.Add(minimized ? "minimized" : "normal");
        var process = Process.Start(info) ?? throw new UpdateException(UpdateIssue.Launch);
        if (!WaitFor(ready, process, TimeSpan.FromSeconds(45)))
        {
            process.Dispose();
            throw new UpdateException(UpdateIssue.Launch);
        }
        handedOff = true;
        proceed.Set();
        return process;
    });

    internal void VerifyCandidate(SignedRelease release, CancellationToken cancellationToken)
    {
        UpdatePackage.DirectoryPath(Candidate);
        if (!UpdatePackage.ReadIndex(Candidate).AsSpan().SequenceEqual(release.Manifest))
            throw new UpdateException(UpdateIssue.InvalidPackage);
        release.Package.Verify(Candidate, cancellationToken);
        var app = release.Package.Files.Single(file => file.Path.Equals(UpdatePackage.App, StringComparison.OrdinalIgnoreCase));
        UpdatePackage.VerifyFile(UpdatePackage.LocalFile(Candidate, UpdateAgent.HostName), app, UpdateIssue.InvalidPackage);
        if (CountFiles(Candidate) != release.Package.Files.Length + 2)
            throw new UpdateException(UpdateIssue.InvalidPackage);
    }

    private static int CountFiles(string root)
    {
        var files = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(dir))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new UpdateException(UpdateIssue.LocalChanges);
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                else files++;
            }
        }
        return files;
    }

    internal static bool WaitFor(EventWaitHandle signal, Process process, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!process.HasExited && clock.Elapsed < timeout)
            if (signal.WaitOne(100)) return !process.HasExited;
        return false;
    }

    internal void RemoveFiles()
    {
        try
        {
            if (!Directory.Exists(Work)) return;
            UpdatePackage.DirectoryPath(Work);
            CountFiles(Work); // Refuse to follow any reparse point, even below the backup.
            Directory.Delete(Work, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (!handedOff) RemoveFiles();
        handedOff = true;
    }
}
