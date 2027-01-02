using RepoTracker.Core.Tracking;

namespace RepoTracker.Core.Status;

/// <summary>Only a worktree's own last successful local check can trigger a tray alert.</summary>
public readonly record struct TrayAlertSummary(int Count, int StaleCount, int MutedCount)
{
    public static bool Includes(TrackedRepository repository, StatusSnapshot? status) =>
        !repository.TrayAlertMuted && status?.Data?.IsDirty == true;

    public static TrayAlertSummary Build(IEnumerable<TrackedRepository> repositories,
        IReadOnlyDictionary<Guid, StatusSnapshot> statuses)
    {
        int count = 0, stale = 0, muted = 0;
        foreach (var repository in repositories)
        {
            if (repository.TrayAlertMuted) muted++;
            if (!statuses.TryGetValue(repository.Id, out var status) || !Includes(repository, status)) continue;
            count++;
            if (status.Error != StatusError.None) stale++;
        }
        return new(count, stale, muted);
    }
}
