using RepoTracker.Core.Localization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using RepoTracker.Core.Windows;
using RepoTracker.Core.Tracking;
using RepoTracker.Core.Status;
using RepoTracker.Desktop.ViewModels;
using RepoTracker.Desktop.Windows;
using RepoTracker.Infrastructure.Runtime;

namespace RepoTracker.Desktop;

public partial class MainWindow : Window
{
    private readonly SessionLog log;
    private readonly AutoCollapseController collapse;
    private IDisposable? menuSuspension;
    private HwndSource? source;
    private PixelRect? lastPlacement;
    private bool placing;
    private readonly CancellationTokenSource lifetime = new();
    public ShellViewModel Model { get; }
    public Task Initialization { get; }
    public LocalStatusScheduler StatusScheduler { get; }
    public RemoteScheduler RemoteScheduler { get; }
    public IStartupRegistration StartupRegistration { get; }
    public RelayCommand RefreshCommand { get; }
    private int statusRefreshPending;
    private bool closing, shutdownReady;
    public RelayCommand ToggleKeepCommand { get; }
    public RelayCommand SettingsCommand { get; }
    public RelayCommand ChooseFolderCommand { get; }
    public RelayCommand CollapseCommand { get; }
    public RelayCommand NewGroupCommand { get; }
    public RelayCommand ManageGroupsCommand { get; }
    public RelayCommand UndoCommand { get; }
    public bool IsAutoCollapseSuspended => collapse.IsSuspended;

    public MainWindow(SessionLog log, RepositoryRegistry registry, LocalStatusScheduler scheduler, RemoteScheduler remoteScheduler, IStartupRegistration startupRegistration)
    {
        this.log = log;
        StatusScheduler = scheduler;
        RemoteScheduler = remoteScheduler;
        StartupRegistration = startupRegistration;
        Model = new ShellViewModel(registry, scheduler, remoteScheduler);
        RefreshCommand = new RelayCommand(scheduler.Refresh, () => !closing && !collapse!.IsSuspended);
        collapse = new AutoCollapseController(this, () => Model.KeepExpanded, CollapsePanel);
        ToggleKeepCommand = new RelayCommand(async () => await Model.SetKeepExpandedAsync(!Model.KeepExpanded), () => Model.CanEdit);
        SettingsCommand = new RelayCommand(ShowSettings, () => !collapse.IsSuspended);
        ChooseFolderCommand = new RelayCommand(ShowAddRepository, () => !collapse.IsSuspended && Model.CanEdit);
        NewGroupCommand = new RelayCommand(ShowNewGroup, () => !collapse.IsSuspended && Model.CanEdit);
        ManageGroupsCommand = new RelayCommand(() => Model.ManagingGroups = !Model.ManagingGroups, () => Model.CanEdit);
        UndoCommand = new RelayCommand(async () => await Model.ExecuteAsync(() => registry.UndoRemoveAsync(lifetime.Token), Text.Get("Repository.Restored")), () => Model.CanUndo);
        CollapseCommand = new RelayCommand(CollapsePanel, () => !collapse.IsSuspended);
        InitializeComponent();
        scheduler.Changed += StatusChanged;
        remoteScheduler.Changed += StatusChanged;
        Closing += StopBeforeClose;
        DataContext = Model;
        InputBindings.Add(new KeyBinding(CollapseCommand, Key.Escape, ModifierKeys.None));
        InputBindings.Add(new KeyBinding(SettingsCommand, Key.OemComma, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(ChooseFolderCommand, Key.O, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(ToggleKeepCommand, Key.P, ModifierKeys.Control | ModifierKeys.Shift));
        Model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Model.KeepExpanded))
            {
                log.Write("window.keep-expanded:" + Model.KeepExpanded);
                collapse.Schedule();
            }
        };
        registry.Changed += (_, _) =>
        {
            ThemeManager.Apply(registry.State.Preferences);
            System.Windows.Shell.WindowChrome.GetWindowChrome(this).CaptionHeight = 76 * registry.State.Preferences.ScalePercent / 100.0;
            if (IsLoaded) ClampPosition();
        };
        SourceInitialized += (_, _) =>
        {
            source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source.AddHook(WindowMessage);
            Reposition(NativeWindows.GetForegroundWindow(), null);
        };
        StateChanged += (_, _) =>
        {
            log.Write("window.state:" + WindowState);
            if (WindowState == WindowState.Minimized)
            {
                // Never leave a minimized tool-window caption on the desktop.
                Dispatcher.BeginInvoke(() =>
                {
                    if (closing) return;
                    // WPF defers native state changes while hidden; normalize before Hide.
                    WindowState = WindowState.Normal;
                    CollapsePanel();
                });
            }
            else if (IsVisible) ClampPosition();
        };
        LocationChanged += (_, _) =>
        {
            if (!placing && IsLoaded && WindowState == WindowState.Normal)
                lastPlacement = NativeWindows.Bounds(this);
        };
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            menuSuspension?.Dispose();
            collapse.Dispose();
            source?.RemoveHook(WindowMessage);
            log.Write("window.closed");
        };
        Initialization = Model.InitializeAsync();
        ThemeManager.Apply(registry.State.Preferences);
        System.Windows.Shell.WindowChrome.GetWindowChrome(this).CaptionHeight = 76 * registry.State.Preferences.ScalePercent / 100.0;
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0112 && (wParam.ToInt64() & 0xFFF0) == 0xF020) // SC_MINIMIZE
        {
            handled = true;
            Dispatcher.BeginInvoke(CollapsePanel);
            return 0;
        }
        if (message == 0x0218)
        {
            if (wParam == 4) { StatusScheduler.Suspend(); RemoteScheduler.Suspend(); }
            else if (wParam is 7 or 18) { StatusScheduler.Resume(); RemoteScheduler.Resume(); }
        }
        if (message is 0x02E0 or 0x007E or 0x001A) // DPI, display layout, work area change
            Dispatcher.BeginInvoke(ClampPosition);
        return 0;
    }

    private void StatusChanged(object? sender, EventArgs e)
    {
        if (closing || Interlocked.Exchange(ref statusRefreshPending, 1) != 0) return;
        Dispatcher.BeginInvoke(() => { Interlocked.Exchange(ref statusRefreshPending, 0); if (!closing) Model.RefreshStatuses(); });
    }

    private async void StopBeforeClose(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (shutdownReady) return;
        e.Cancel = true;
        if (closing) return;
        closing = true; IsEnabled = false; lifetime.Cancel();
        StatusScheduler.Changed -= StatusChanged;
        RemoteScheduler.Changed -= StatusChanged;
        await RemoteScheduler.DisposeAsync();
        await StatusScheduler.DisposeAsync();
        log.Write("status.stopped");
        shutdownReady = true;
        Close();
    }

    private void Reposition(nint monitorWindow, PixelRect? previous)
    {
        if (placing) return;
        placing = true;
        try { lastPlacement = NativeWindows.Place(this, monitorWindow, previous, Model.Registry.State.Preferences.ScalePercent / 100.0); }
        finally { placing = false; }
    }

    public void ClampPosition()
    {
        if (WindowState == WindowState.Normal && source is not null)
            Reposition(source.Handle, lastPlacement);
    }

    public void RestorePanel()
    {
        if (closing) return;
        ShowActivated = true;
        WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        ClampPosition();
        NativeWindows.Activate(this);
        log.Write("window.restored");
    }

    public void CollapsePanel()
    {
        if (closing || collapse.IsSuspended) return;
        Hide();
        log.Write("window.collapsed");
    }

    public void ShowSettings()
    {
        var focus = Keyboard.FocusedElement;
        using var suspension = collapse.Suspend();
        log.Write("settings.opened");
        new SettingsWindow { Owner = this, DataContext = Model }.ShowDialog();
        RestoreFocusAfterDialog(focus);
        log.Write("settings.closed");
    }

    internal bool CanUseTrayCommands => !closing && !collapse.IsSuspended;
    internal IDisposable SuspendForTrayMenu() => collapse.Suspend();

    internal void RestoreFromTray()
    {
        if (closing) return;
        // Keep the existing modal workflow in front; never open a second settings dialog.
        var dialog = OwnedWindows.Cast<Window>().LastOrDefault(window => window.IsVisible);
        while (dialog?.OwnedWindows.Cast<Window>().LastOrDefault(window => window.IsVisible) is { } child) dialog = child;
        if (dialog is not null) { NativeWindows.Activate(dialog); return; }
        if (collapse.IsSuspended) return;
        RestorePanel();
    }

    internal void ShowSettingsFromTray()
    {
        var available = CanUseTrayCommands;
        RestoreFromTray();
        if (available) ShowSettings();
    }

    public string? ChooseFolder(Window? owner = null) => ChooseFolder(owner, null);

    private string? ChooseFolder(Window? owner, string? initialDirectory)
    {
        using var suspension = collapse.Suspend();
        log.Write("folder-picker.opened");
        var picker = new OpenFolderDialog { Title = Text.Get("Repository.ChooseFolder"), Multiselect = false };
        if (initialDirectory is not null && Directory.Exists(initialDirectory)) picker.InitialDirectory = initialDirectory;
        var accepted = picker.ShowDialog(owner ?? this) == true;
        log.Write("folder-picker.closed");
        return accepted ? picker.FolderName : null;
    }

    public void ShowNewGroup() => ShowEntry(new(Text.Get("Group.New"), Text.Get("Group.Description"), Text.Get("Group.Name"), "", null, null,
        Text.Get("Action.Create"), async (name, _, token) => { await Model.Registry.CreateGroupAsync(name, token); Model.Notice = Text.Get("Group.Created"); }));

    public void ShowAddRepository() => ShowRepositoryEntry(null);

    private void ShowRepositoryEntry(TrackedRepository? parent)
    {
        AddRepositoryResult? added = null;
        ShowEntry(new(Text.Get(parent is null ? "Repository.Add" : "Repository.AddChild"),
            parent is null ? Text.Get("Repository.AddDescription") : Text.Format("Repository.AddChildDescription", parent.WorktreeRoot),
            Text.Get("Repository.Folder"), "", parent is null ? Model.GroupChoices : null, null, Text.Get("Action.Add"), async (path, groupId, token) =>
            {
                added = parent is null ? await Model.Registry.AddAsync(path, groupId, token)
                    : await Model.Registry.AddChildAsync(parent.Id, path, token);
                Model.Notice = added.AlreadyTracked ? Text.Get("Repository.Duplicate")
                    : added.GroupFellBack ? Text.Get("Repository.AddedFallback") : Text.Get("Repository.Added");
            }, owner => ChooseFolder(owner, parent?.WorktreeRoot)));
        if (added is not null) _ = RevealRepositoryAsync(added.Repository);
    }

    private async Task RevealRepositoryAsync(TrackedRepository repo)
    {
        await Model.ExecuteAsync(async () =>
        {
            await Model.Registry.RevealAsync(repo.Id, lifetime.Token);
            Model.Highlight(repo.Id);
        }, Model.Notice);
        await Dispatcher.InvokeAsync(() => { BringRepositoryIntoView(this, repo.Id); }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static bool BringRepositoryIntoView(DependencyObject parent, Guid id)
    {
        if (parent is Border { DataContext: RepositoryRow row } border && row.Id == id) { border.BringIntoView(); return true; }
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (BringRepositoryIntoView(VisualTreeHelper.GetChild(parent, index), id)) return true;
        return false;
    }

    private void ShowEntry(EntryWindow dialog)
    {
        var focus = Keyboard.FocusedElement;
        using var suspension = collapse.Suspend();
        dialog.Owner = this;
        dialog.ShowDialog();
        RestoreFocusAfterDialog(focus);
    }

    private void RestoreFocusAfterDialog(IInputElement? previous)
    {
        // Owner activation and data-template regeneration finish after the modal frame unwinds.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () =>
        {
            if (!IsVisible || WindowState != WindowState.Normal || closing) return;
            FrameworkElement? target = previous as FrameworkElement;
            if (target is not { IsLoaded: true, IsVisible: true, IsEnabled: true })
            {
                var id = target is null ? "" : System.Windows.Automation.AutomationProperties.GetAutomationId(target);
                var context = target?.DataContext;
                target = FindFocusableReplacement(this, id, context) ?? KeepButton;
            }
            target.Focus();
        });
    }
    private static FrameworkElement? FindFocusableReplacement(DependencyObject root, string id, object? context)
    {
        if (root is FrameworkElement { Focusable: true, IsVisible: true, IsEnabled: true } element && id.Length > 0 &&
            System.Windows.Automation.AutomationProperties.GetAutomationId(element) == id &&
            (context is GroupRow group ? element.DataContext is GroupRow currentGroup && currentGroup.Id == group.Id :
             context is RepositoryRow row ? element.DataContext is RepositoryRow currentRow && currentRow.Id == row.Id : true)) return element;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindFocusableReplacement(VisualTreeHelper.GetChild(root, i), id, context) is { } found) return found;
        return null;
    }

    private void RenameGroup(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: GroupRow group } || !group.CanManage) return;
        ShowEntry(new(Text.Get("Group.Rename"), Text.Get("Group.RenameDescription"), Text.Get("Group.Name"), group.Name, null, null,
            Text.Get("Action.Save"), async (name, _, token) => { await Model.Registry.RenameGroupAsync(group.Id, name, token); Model.Notice = Text.Get("Group.Renamed"); }));
    }

    private void DeleteGroup(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: GroupRow group } || !group.CanManage) return;
        ShowEntry(new(Text.Get("Group.Delete"), Text.Format("Group.DeleteDescription", group.Name, group.Repositories.Count),
            null, "", null, null, Text.Get("Group.Delete"), async (_, _, token) =>
            { await Model.Registry.DeleteGroupAsync(group.Id, token); Model.Notice = Text.Get("Group.Deleted"); }));
    }

    private async void GroupExpansionChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: GroupRow group } expander || !IsLoaded || group.IsExpanded == expander.IsExpanded) return;
        if (!Model.CanEdit) { expander.IsExpanded = group.IsExpanded; return; }
        await Model.ExecuteAsync(() => Model.Registry.SetCollapsedAsync(group.Id, !expander.IsExpanded, lifetime.Token), Text.Get("Group.ExpansionSaved"));
    }

    private async void OpenRepositoryFolder(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RepositoryRow row })
            await Model.ExecuteAsync(() => { Model.Registry.OpenFolder(row.Id); return Task.CompletedTask; }, Text.Get("Repository.Opened"));
    }

    private async void ToggleRepositoryChildren(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RepositoryRow row } || !row.HasChildren) return;
        var focus = Keyboard.FocusedElement;
        await Model.ExecuteAsync(() => Model.Registry.SetChildrenCollapsedAsync(row.Id, row.IsExpanded, lifetime.Token), Text.Get("Repository.ExpansionSaved"));
        RestoreFocusAfterDialog(focus);
    }

    private void RepositoryMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RepositoryRow row } button) return;
        var menu = new ContextMenu { PlacementTarget = button };
        menu.Opened += MenuOpened;
        menu.Closed += MenuClosed;
        var move = new MenuItem { Header = Text.Get("Group.MoveTo"), IsEnabled = Model.CanEdit };
        foreach (var group in Model.GroupChoices)
        {
            var item = new MenuItem { Header = group.Name, IsCheckable = true, IsChecked = row.Repository.GroupId == group.Id };
            item.Click += async (_, _) => await Model.ExecuteAsync(() => Model.Registry.MoveAsync(row.Id, group.Id, lifetime.Token), Text.Get("Group.Moved"));
            move.Items.Add(item);
        }
        menu.Items.Add(move);
        var addChild = new MenuItem { Header = Text.Get("Repository.AddChildAction"), IsEnabled = Model.CanEdit };
        addChild.Click += (_, _) => Dispatcher.BeginInvoke(() => ShowRepositoryEntry(row.Repository));
        menu.Items.Add(addChild);
        var mute = !row.TrayAlertMuted;
        var alert = new MenuItem { Header = Text.Get(mute ? "Tray.MuteAction" : "Tray.RestoreAction"), IsEnabled = Model.CanEdit };
        alert.Click += async (_, _) =>
        {
            await Model.ExecuteAsync(() => Model.Registry.SetTrayAlertMutedAsync(row.Id, mute, lifetime.Token),
                Text.Format(mute ? "Tray.Muted" : "Tray.Restored", row.Name));
            RestoreFocusAfterDialog(button);
        };
        menu.Items.Add(alert);
        menu.Items.Add(new Separator());
        var remove = new MenuItem { Header = Text.Get("Repository.RemoveMenu"), IsEnabled = Model.CanEdit };
        remove.Click += (_, _) => Dispatcher.BeginInvoke(() => ShowEntry(new(Text.Get("Repository.RemoveTitle"), Text.Format("Repository.RemoveDescription", row.Name),
            null, "", null, null, Text.Get("Repository.Remove"), async (_, _, token) =>
            { await Model.Registry.RemoveAsync(row.Id, token); Model.Notice = Text.Get("Repository.Removed"); })));
        menu.Items.Add(remove);
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void OpenMenu(object sender, RoutedEventArgs e)
    {
        AppMenu.PlacementTarget = MenuButton;
        AppMenu.IsOpen = true;
    }
    private void MenuOpened(object sender, RoutedEventArgs e) => menuSuspension ??= collapse.Suspend();
    private void MenuClosed(object sender, RoutedEventArgs e) { menuSuspension?.Dispose(); menuSuspension = null; }
    private void OpenSettingsFromMenu(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(ShowSettings);
    private void CollapseFromMenu(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(CollapsePanel);
    private void ExitFromMenu(object sender, RoutedEventArgs e) => Close();
}
