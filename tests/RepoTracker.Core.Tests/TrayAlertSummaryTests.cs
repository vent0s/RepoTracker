using RepoTracker.Core.Status;
using RepoTracker.Core.Tracking;

namespace RepoTracker.Core.Tests;

public sealed class TrayAlertSummaryTests
{
    private static TrackedRepository Repo(string root) => new(Guid.NewGuid(), root, root + @"\.git", @"E:\fixtures\shared\.git",
        "same-name", null, DateTimeOffset.UnixEpoch);

    private static readonly GitStatus Clean = new(HeadKind.Branch, "main", null, "origin/main", 7, 2, 0, 0, 0, 0);

    [Theory]
    [InlineData(0, 0, 0, 0, 0)]
    [InlineData(1, 0, 0, 0, 1)]
    [InlineData(0, 1, 0, 0, 1)]
    [InlineData(0, 0, 2, 0, 1)]
    [InlineData(0, 0, 0, 2, 1)]
    [InlineData(3, 4, 5, 6, 1)]
    public void CountWorktreesOnceRegardlessOfFilesOrUpstream(int staged, int unstaged, int untracked, int conflicts, int expected)
    {
        var repo = Repo(@"E:\root");
        var data = Clean with { Staged = staged, Unstaged = unstaged, Untracked = untracked, Conflicts = conflicts };
        var statuses = new Dictionary<Guid, StatusSnapshot> { [repo.Id] = new(data, IsChecking: true) };
        Assert.Equal(new TrayAlertSummary(expected, 0, 0), TrayAlertSummary.Build([repo], statuses));
        Assert.Equal(new TrayAlertSummary(0, 0, 1), TrayAlertSummary.Build([repo with { TrayAlertMuted = true }], statuses));
    }

    [Fact]
    public void MutingIsIndependentOfAncestryVisibilityOrSharedGitDirectory()
    {
        var root = Repo(@"E:\root") with { ChildrenCollapsed = true, TrayAlertMuted = true };
        var child = Repo(@"E:\root\child");
        var linked = Repo(@"E:\fixtures\linked");
        var statuses = new Dictionary<Guid, StatusSnapshot>
        {
            [root.Id] = new(Clean with { Conflicts = 1 }),
            [child.Id] = new(Clean with { HeadKind = HeadKind.Unborn, Untracked = 3 }),
            [linked.Id] = new(Clean with { HeadKind = HeadKind.Detached, Staged = 1 })
        };
        Assert.Equal(new TrayAlertSummary(2, 0, 1), TrayAlertSummary.Build([root, child, linked], statuses));
        var mutedChild = child with { TrayAlertMuted = true };
        Assert.Equal(new TrayAlertSummary(0, 0, 2), TrayAlertSummary.Build([root, mutedChild], statuses));
        Assert.Equal(1, DescendantStatus.Build(RepositoryHierarchy.Build([root, mutedChild]), statuses)[root.Id].Modified);
        Assert.Equal(new TrayAlertSummary(1, 0, 1), TrayAlertSummary.Build([root with { TrayAlertMuted = false }, mutedChild], statuses));
    }

    [Fact]
    public void FailedChecksRetainOnlyPreviouslyKnownChangesUntilCleanOrRemoved()
    {
        var repo = Repo(@"E:\root");
        var statuses = new Dictionary<Guid, StatusSnapshot>();
        var none = new TrayAlertSummary();
        Assert.Equal(none, TrayAlertSummary.Build([repo], statuses));
        statuses[repo.Id] = new(Error: StatusError.Timeout);
        Assert.Equal(none, TrayAlertSummary.Build([repo], statuses));
        statuses[repo.Id] = new(Clean, StatusError.GitUnavailable);
        Assert.Equal(none, TrayAlertSummary.Build([repo], statuses));
        statuses[repo.Id] = new(Clean with { Unstaged = 1 }, StatusError.DirectoryUnavailable);
        Assert.Equal(new TrayAlertSummary(1, 1, 0), TrayAlertSummary.Build([repo], statuses));
        Assert.Equal(none, TrayAlertSummary.Build([], statuses));
        statuses[repo.Id] = new(Clean);
        Assert.Equal(none, TrayAlertSummary.Build([repo], statuses));
    }
}
