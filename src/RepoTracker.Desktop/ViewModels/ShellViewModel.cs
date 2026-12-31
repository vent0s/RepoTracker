using RepoTracker.Core.Localization;
using System.ComponentModel;
using System.IO;
using System.Windows.Input;
using RepoTracker.Core.Tracking;
using RepoTracker.Core.Status;
using RepoTracker.Core.Sources;

namespace RepoTracker.Desktop.ViewModels;

public sealed class RepositoryRow(TrackedRepository repository) : ObservableObject
{
    public TrackedRepository Repository { get; private set; } = repository;
    public bool TrayAlertMuted => Repository.TrayAlertMuted;
    public bool HasTrayAlert => TrayAlertSummary.Includes(Repository, Status);
    public string MuteAccessibleName => Text.Format("Tray.MuteAccessible", Name, Path);
    public Guid? ParentId { get; private set; }
    public int Depth { get; private set; }
    public int DescendantCount { get; private set; }
    public string DisplayPath { get; private set; } = repository.DisplayName;
    public bool HasChildren => DescendantCount > 0;
    public bool IsExpanded => !Repository.ChildrenCollapsed;
    public string ExpansionGlyph => IsExpanded ? "\uE70D" : "\uE76C";
    public string ChildrenText => HasChildren ? Text.Format("Repository.ChildrenCount", DescendantCount) : "";
    public string ChildrenLabel => Text.Format("Repository.ChildrenShort", DescendantCount);
    public DescendantStatus Descendants { get; private set; } = new();
    public string DescendantTooltip => Text.Format("Status.ChildrenDetails", Descendants.Total, Descendants.Modified,
        Descendants.Ahead, Descendants.Behind, Descendants.Problems, Descendants.Unknown, Descendants.NoUpstream, Descendants.NoComparison);
    public IReadOnlyList<StatusBadge> DescendantBadges
    {
        get
        {
            var badges = new List<StatusBadge>();
            if (Descendants.WorktreesClean) badges.Add(new("✓", Text.Get(Descendants.IsClear ? "Status.ChildrenClear" : "Status.ChildrenWorktreesClean"), "Success"));
            if (Descendants.Modified > 0) badges.Add(new("●" + Descendants.Modified, Text.Format("Status.ChildrenModified", Descendants.Modified), "Warning"));
            if (Descendants.Ahead > 0) badges.Add(new("↑" + Descendants.Ahead, Text.Format("Status.ChildrenAhead", Descendants.Ahead), "Accent"));
            if (Descendants.Behind > 0) badges.Add(new("↓" + Descendants.Behind, Text.Format("Status.ChildrenBehind", Descendants.Behind), "Warning"));
            if (Descendants.Problems > 0) badges.Add(new("!" + Descendants.Problems, Text.Format("Status.ChildrenProblems", Descendants.Problems), "Error"));
            if (Descendants.Unknown > 0) badges.Add(new("?" + Descendants.Unknown, Text.Format("Status.ChildrenUnknown", Descendants.Unknown)));
            if (Descendants.NoUpstream > 0) badges.Add(new("—" + Descendants.NoUpstream, Text.Format("Status.ChildrenNoUpstream", Descendants.NoUpstream)));
            if (Descendants.NoComparison > 0) badges.Add(new("—" + Descendants.NoComparison, Text.Format("Status.ChildrenNoComparison", Descendants.NoComparison)));
            return badges;
        }
    }
    public void ApplyDescendants(DescendantStatus summary)
    {
        if (Descendants == summary) return;
        Descendants = summary;
        Notify(nameof(Descendants)); Notify(nameof(DescendantBadges)); Notify(nameof(DescendantTooltip));
    }
    public string ExpansionAccessibleName => Text.Format(IsExpanded ? "Repository.CollapseChildren" : "Repository.ExpandChildren", Name, DescendantCount);
    public System.Windows.Thickness TreePadding => new(6 + Depth * 20, 0, 22, 0);
    public void ApplyHierarchy(RepositoryTreeRow row)
    {
        var wasMuted = TrayAlertMuted;
        Repository = row.Repository;
        if (wasMuted != TrayAlertMuted) { Notify(nameof(TrayAlertMuted)); Notify(nameof(HasTrayAlert)); }
        ParentId = row.ParentId; Depth = row.Depth; DescendantCount = row.DescendantCount; DisplayPath = row.DisplayPath;
        foreach (var property in new[] { nameof(ParentId), nameof(Depth), nameof(DescendantCount), nameof(DisplayPath), nameof(HasChildren),
            nameof(IsExpanded), nameof(ExpansionGlyph), nameof(ChildrenText), nameof(ChildrenLabel), nameof(ExpansionAccessibleName), nameof(TreePadding) }) Notify(property);
    }
    private bool highlighted;
    public bool IsHighlighted { get => highlighted; set => Set(ref highlighted, value); }
    public StatusSnapshot Status { get; private set; } = new();
    public SourceMatch Source { get; private set; } = SourceRules.Match(null, []);
    public RemoteSnapshot Remote { get; private set; } = new();
    public bool RemoteEnabled { get; private set; }
    public string SourceBadge => Source.Badge;
    public string SourceIconKey => Source.Marker is null ? Source.Icon.ToString() : "Unknown";
    public string SourceTooltip => Source.Name + "\n" + Source.Explanation;
    public string RemoteText => !RemoteEnabled ? Text.Get("Remote.Off") : Remote.IsChecking ? Text.Get("Remote.Checking") : Remote.Outcome switch
    {
        RemoteOutcome.Never => Text.Get("Remote.Never"), RemoteOutcome.Success => Text.Get("Remote.TimePrefix") + Remote.SucceededAt?.ToLocalTime().ToString("HH:mm:ss"),
        RemoteOutcome.Skipped => Text.Get("Remote.Skipped"), RemoteOutcome.Authentication => Text.Get("Remote.Authentication"), RemoteOutcome.Offline => Text.Get("Remote.Offline"),
        RemoteOutcome.Timeout => Text.Get("Remote.Timeout"), _ => Text.Get("Remote.Failed")
    };
    public string RemoteTooltip => RemoteText + "\n" + (string.IsNullOrEmpty(Remote.Message) ? Text.Get("Remote.Never") : Remote.Message) +
        (Remote.SucceededAt is { } time ? Text.Get("Remote.LastSuccess") + time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : Text.Get("Remote.NoSuccess")) +
        Text.Get("Remote.UpstreamHint");
    public Guid Id => Repository.Id;
    public string Name => Repository.DisplayName;
    public string OpenFolderAccessibleName => Text.Format("Repository.OpenAccessible", Name);
    public string ActionsAccessibleName => Text.Format("Repository.ActionsAccessible", Name);
    public string Path => Repository.WorktreeRoot;
    public string BranchText => Status.Data?.HeadKind switch
    {
        HeadKind.Detached => Text.Get("Status.Detached"), HeadKind.Unborn => Status.Data.Branch ?? Text.Get("Status.NewRepository"),
        HeadKind.Branch => Status.Data.Branch ?? "—", _ => "—"
    };
    public string BranchDetail => Status.Data?.HeadKind switch
    {
        HeadKind.Detached => Status.Data.Commit?[..Math.Min(7, Status.Data.Commit.Length)] ?? "",
        HeadKind.Unborn => Text.Get("Status.Unborn"), _ => ""
    };
    public string StatusText => Status.Error != StatusError.None ? Status.Error switch
    {
        StatusError.DirectoryUnavailable => Text.Get("Status.Unreachable"), StatusError.NotRepository => Text.Get("Status.NotRepository"),
        StatusError.GitUnavailable => Text.Get("Status.GitMissing"), StatusError.Timeout => Text.Get("Status.Timeout"),
        StatusError.AccessDenied => Text.Get("Status.AccessDenied"), StatusError.InvalidOutput => Text.Get("Status.ParseFailed"), _ => Text.Get("Status.Failed")
    } : Status.Data is not { } data ? Status.IsChecking ? Text.Get("Status.Checking") : Text.Get("Status.Pending")
        : data.Conflicts > 0 ? Text.Format("Status.Conflicts", data.Conflicts) : data.IsDirty ? Text.Get("Status.Dirty") : Text.Get("Status.Clean");
    public string ComparisonText => Status.Error != StatusError.None ? Text.Get("Status.Retry") : Status.Data is not { } data ? Text.Get("Status.NotRead")
        : data.HeadKind == HeadKind.Unborn ? Text.Get("Status.NoCommits") : data.HeadKind == HeadKind.Detached ? Text.Get("Status.DetachedComparison")
        : data.Upstream is null ? Text.Get("Status.NoUpstream")
        : data.Ahead is null || data.Behind is null ? Text.Get("Status.UnknownCounts")
        : data.Ahead == 0 && data.Behind == 0 ? Text.Get("Status.InSync") : $"↑{data.Ahead}  ↓{data.Behind}";
    public string FreshnessText => Status.SucceededAt is { } time
        ? (Status.Error == StatusError.None ? Text.Get("Status.LocalPrefix") : Text.Get("Status.LastSuccessPrefix")) + time.ToLocalTime().ToString("HH:mm:ss") + (Status.IsChecking ? Text.Get("Status.CheckingSuffix") : "")
        : Status.CheckedAt is { } attempted ? Text.Get("Status.AttemptPrefix") + attempted.ToLocalTime().ToString("HH:mm:ss") : "";
    public string StatusTone => Status.Error != StatusError.None || Status.Data?.Conflicts > 0 ? "Error"
        : Status.Data is null ? "Muted" : Status.Data.IsDirty ? "Warning" : "Success";
    public IReadOnlyList<StatusBadge> StatusBadges
    {
        get
        {
            var glyph = Status.Error != StatusError.None ? "!" : Status.Data is not { } data ? (Status.IsChecking ? "…" : "?")
                : data.Conflicts > 0 ? "!" + BadgeCount(data.Conflicts) : data.IsDirty ? "●" : "✓";
            var badges = new List<StatusBadge> { new(glyph, StatusText, StatusTone, StatusTooltip) };
            if (Status.Error != StatusError.None || Status.Data is not { } status) return badges;
            if (status.HeadKind != HeadKind.Branch || status.Upstream is null)
                badges.Add(new("—", ComparisonText, Details: StatusTooltip));
            else
            {
                badges.Add(new("↑" + (status.Ahead is { } up ? BadgeCount(up) : "?"), status.Ahead is { } ahead
                    ? Text.Format("Status.AheadHint", ahead) : Text.Get("Status.UnknownCounts"), status.Ahead > 0 ? "Accent" : "Muted", StatusTooltip));
                badges.Add(new("↓" + (status.Behind is { } down ? BadgeCount(down) : "?"), status.Behind is { } behind
                    ? Text.Format("Status.BehindHint", behind) : Text.Get("Status.UnknownCounts"), status.Behind > 0 ? "Warning" : "Muted", StatusTooltip));
            }
            return badges;
        }
    }
    private static string BadgeCount(int count) => count > 999 ? "999+" : count.ToString();
    public string RemoteGlyph => !RemoteEnabled ? "" : Remote.IsChecking ? "…" : Remote.Outcome switch
    {
        RemoteOutcome.Success => "↻", RemoteOutcome.Never => "?", RemoteOutcome.Skipped => "—", _ => "!"
    };
    public string RemoteTone => Remote.IsChecking ? "Muted" : Remote.Outcome is RemoteOutcome.Authentication or RemoteOutcome.Offline
        or RemoteOutcome.Timeout or RemoteOutcome.Failed ? "Error" : "Muted";
    public string StatusTooltip => (Status.Data is { HeadKind: HeadKind.Branch, Upstream: null } ? Text.Get("Status.NoUpstreamHint") + "\n" : "") +
        (Status.Message is { } message ? message + "\n" : "") +
        (Status.Data is { } data ? (Status.Error != StatusError.None ? Text.Get("Status.PreviousResult") : "") + Text.Format("Status.CountDetails", data.Staged, data.Unstaged, data.Untracked, data.Conflicts) +
            Text.Format("Status.BranchDetails", BranchText, BranchDetail, data.Upstream ?? Text.Get("Status.None")) : "") +
        StatusText + " · " + ComparisonText + "\n" + FreshnessText + "\n" + RemoteTooltip + (Status.Watching ? "" : Text.Get("Status.WatchHint"));

    public void ApplyRemote(RemoteSnapshot remote, bool enabled, IEnumerable<SourceRule> rules)
    {
        Source = SourceRules.Match(Status.Remote, rules); Remote = remote; RemoteEnabled = enabled;
        foreach (var property in new[] { nameof(SourceBadge), nameof(SourceIconKey), nameof(SourceTooltip), nameof(RemoteText), nameof(RemoteTooltip), nameof(StatusTooltip), nameof(StatusBadges), nameof(RemoteGlyph), nameof(RemoteTone), nameof(RemoteEnabled) }) Notify(property);
    }

    public void Apply(StatusSnapshot status)
    {
        if (status == Status) return;
        var alerted = HasTrayAlert;
        Status = status;
        if (alerted != HasTrayAlert) Notify(nameof(HasTrayAlert));
        foreach (var property in new[] { nameof(Status), nameof(BranchText), nameof(BranchDetail), nameof(StatusText), nameof(ComparisonText), nameof(FreshnessText), nameof(StatusTone), nameof(StatusTooltip), nameof(StatusBadges) }) Notify(property);
    }
}
public sealed record GroupRow(Guid? Id, string Name, bool IsExpanded, IReadOnlyList<RepositoryRow> Repositories)
{
    public bool CanManage => Id is not null;
    public IReadOnlyList<RepositoryRow> VisibleRepositories { get; init; } = Repositories;
}
public sealed record GroupChoice(Guid? Id, string Name);

public sealed class ShellViewModel : ObservableObject
{
    private bool keepExpanded;
    private bool busy;
    private bool managingGroups;
    private TrayAlertSummary trayAlerts;
    private string notice = Text.Get("Repository.Loading");
    private IReadOnlyList<GroupRow> groups = [];
    private Guid? highlightedId;
    private readonly Dictionary<Guid, RepositoryRow> rows = [];
    private IReadOnlyList<RepositoryTreeRow> hierarchy = [];
    private readonly LocalStatusScheduler scheduler;
    private readonly RemoteScheduler remoteScheduler;
    public RepositoryRegistry Registry { get; }
    public bool KeepExpanded { get => keepExpanded; private set => Set(ref keepExpanded, value); }
    public Task SetKeepExpandedAsync(bool value) => ExecuteAsync(() => Registry.UpdatePreferencesAsync(p => p with { KeepExpanded = value }), Text.Get("Window.KeepSaved"));
    public bool ManagingGroups { get => managingGroups; set => Set(ref managingGroups, value); }
    public string Notice { get => notice; set => Set(ref notice, value); }
    public bool IsBusy { get => busy; private set { Set(ref busy, value); Notify(nameof(CanEdit)); Notify(nameof(CanUndo)); CommandManager.InvalidateRequerySuggested(); } }
    public bool CanEdit => Registry.CanWrite && !IsBusy;
    public bool CanUndo => Registry.CanUndo && !IsBusy;
    public int RepositoryCount => Registry.State.Repositories.Length;
    public TrayAlertSummary TrayAlerts
    {
        get => trayAlerts;
        private set
        {
            if (value == trayAlerts) return;
            trayAlerts = value;
            Notify(); Notify(nameof(TrayAlertCounts));
        }
    }
    public string TrayAlertCounts => Text.Format("Tray.Counts", TrayAlerts.Count, TrayAlerts.MutedCount);
    public double RepositoryListMinWidth => 620 + (rows.Count == 0 ? 0 : rows.Values.Max(row => row.Depth)) * 16;
    public bool RemoteEnabled => Registry.State.RemoteEnabled;
    public string RemoteSummary => RemoteEnabled ? Text.Format("Remote.EnabledSummary", Registry.State.Preferences.RemoteIntervalMinutes) : Text.Get("Remote.DisabledSummary");
    public string LocalCheckSummary
    {
        get
        {
            var latest = rows.Values.Select(row => row.Status.CheckedAt).Max();
            var checking = rows.Values.Count(row => row.Status.IsChecking);
            return Text.Format("Status.RepositoryCount", RepositoryCount) + (checking > 0 ? Text.Format("Status.CheckingCount", checking) : latest is { } time ? Text.Get("Status.LocalPrefix") + time.ToLocalTime().ToString("HH:mm:ss") : Text.Get("Status.Waiting"));
        }
    }
    public IReadOnlyList<GroupRow> Groups { get => groups; private set => Set(ref groups, value); }
    public IReadOnlyList<GroupChoice> GroupChoices => Registry.State.Groups.Select(group => new GroupChoice(group.Id, group.Name))
        .Append(new(null, Text.Get("Group.Ungrouped"))).ToArray();

    public ShellViewModel(RepositoryRegistry registry, LocalStatusScheduler scheduler, RemoteScheduler remoteScheduler)
    {
        Registry = registry;
        this.scheduler = scheduler;
        this.remoteScheduler = remoteScheduler;
        Registry.Changed += (_, _) => ApplyRegistryState();
    }

    private void ApplyRegistryState()
    {
        var preferences = Registry.State.Preferences;
        scheduler.SetSchedule(TimeSpan.FromSeconds(preferences.LocalIntervalSeconds), preferences.LocalConcurrency);
        remoteScheduler.SetInterval(TimeSpan.FromMinutes(preferences.RemoteIntervalMinutes));
        scheduler.SetRepositories(Registry.State.Repositories); remoteScheduler.Configure(Registry.State.Repositories, Registry.State.RemoteEnabled);
        KeepExpanded = preferences.KeepExpanded;
        Refresh();
    }

    public async Task InitializeAsync()
    {
        IsBusy = true;
        try
        {
            await Registry.InitializeAsync();
            ApplyRegistryState();
            Notice = Registry.Notice ?? Text.Format("Status.AutoSave", Registry.State.Preferences.LocalIntervalSeconds);
        }
        finally { IsBusy = false; }
    }

    public void Highlight(Guid id) { highlightedId = id; Refresh(); }

    public void Refresh()
    {
        var state = Registry.State;
        foreach (var id in rows.Keys.Except(state.Repositories.Select(repo => repo.Id)).ToArray()) rows.Remove(id);
        foreach (var repo in state.Repositories)
        {
            if (!rows.TryGetValue(repo.Id, out var row)) rows.Add(repo.Id, row = new(repo));
            row.IsHighlighted = repo.Id == highlightedId;
        }
        hierarchy = RepositoryHierarchy.Build(state.Repositories);
        foreach (var item in hierarchy) rows[item.Repository.Id].ApplyHierarchy(item);
        GroupRow Group(Guid? id, string name, bool expanded)
        {
            var members = state.Repositories.Where(repo => repo.GroupId == id).ToArray();
            return new(id, name, expanded, members.Select(repo => rows[repo.Id]).ToArray())
            { VisibleRepositories = hierarchy.Where(item => item.IsVisible && item.Repository.GroupId == id).Select(item => rows[item.Repository.Id]).ToArray() };
        }
        Groups = state.Groups.Select(group => Group(group.Id, group.Name, !group.Collapsed))
            .Append(Group(null, Text.Get("Group.Ungrouped"), !state.UngroupedCollapsed)).ToArray();
        RefreshStatuses();
        Notify(nameof(RepositoryCount)); Notify(nameof(GroupChoices)); Notify(nameof(CanEdit)); Notify(nameof(CanUndo));
        Notify(nameof(RepositoryListMinWidth));
        CommandManager.InvalidateRequerySuggested();
    }

    public void RefreshStatuses()
    {
        var statuses = scheduler.Snapshot;
        var remoteStatuses = remoteScheduler.Snapshot;
        foreach (var row in rows.Values)
        {
            row.Apply(statuses.GetValueOrDefault(row.Id) ?? new());
            row.ApplyRemote(remoteStatuses.GetValueOrDefault(row.Id) ?? new(), RemoteEnabled, Registry.State.Sources);
        }
        foreach (var (id, summary) in DescendantStatus.Build(hierarchy, statuses)) rows[id].ApplyDescendants(summary);
        TrayAlerts = TrayAlertSummary.Build(Registry.State.Repositories, statuses);
        Notify(nameof(LocalCheckSummary));
        Notify(nameof(RemoteSummary)); Notify(nameof(RemoteEnabled));
    }

    public async Task ExecuteAsync(Func<Task> action, string success)
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await action(); Notice = success; }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsUserFacing(error)) { Notice = Message(error); Refresh(); }
        finally { IsBusy = false; }
    }

    public static bool IsUserFacing(Exception error) => error is TrackerException or IOException or UnauthorizedAccessException or Win32Exception or ArgumentException;
    public static string Message(Exception error) => error is TrackerException ? error.Message
        : Text.Get("Action.Failed");
}
