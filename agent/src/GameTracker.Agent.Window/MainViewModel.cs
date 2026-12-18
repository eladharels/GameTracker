using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using GameTracker.Agent.Api;
using GameTracker.Agent.Presentation;
using GameTracker.Agent.Storage;

namespace GameTracker.Agent.Window;

/// <summary>One row of the games table, already in the words it is shown in. Only "Last
/// backup" moves with time, and it changes IN PLACE: replacing the row made the list drop
/// the selection, and keyboard focus with it, every minute (UI/UX, AG-3 part 2).</summary>
internal sealed class GameRow(string key, string name, string source, string saves, string lastBackup,
    string status, string statusKey, string? error, bool canBackUp, string? saveFolder) : ObservableObject
{
    private string _lastBackup = lastBackup;

    public string Key { get; } = key;
    public string Name { get; } = name;
    public string Source { get; } = source;
    public string Saves { get; } = saves;
    public string LastBackup { get => _lastBackup; set => Set(ref _lastBackup, value); }
    public string Status { get; } = status;
    public string StatusKey { get; } = statusKey;
    public string? Error { get; } = error;
    public bool CanBackUp { get; } = canBackUp;
    public string? SaveFolder { get; } = saveFolder;
    public string AutomationName => $"{Name}, {Source}, {Status}" + (Error is null ? "" : $": {Error}");
    public override string ToString() => AutomationName;
}

// ToString is what a screen reader announces for a list item without a name.
internal sealed record ActivityRow(string Time, string Text)
{
    public override string ToString() => $"{Time}: {Text}";
}

internal sealed record CustomGameRow(string Name, string Folder)
{
    public override string ToString() => $"{Name}, saves in {Folder}";
}

/// <summary>Saves the last scan found that no game took (AG-7).</summary>
internal sealed record UnmatchedRow(string Title, string Text)
{
    public override string ToString() => Text;
}

/// <summary>A game linked by hand to saves found under another title (AG-7).</summary>
internal sealed record LinkRow(string GameKey, string Text)
{
    public override string ToString() => Text;
}

/// <summary>One scheduled-backup choice in Settings (null hours: off).</summary>
internal sealed record ScheduleChoice(int? Hours, string Label);

/// <summary>One accent preset in Settings, with its swatch.</summary>
internal sealed record AccentChoice(string Name, Brush Swatch)
{
    public override string ToString() => $"{Name} accent";
}

/// <summary>What the view needs from the person: a folder, or a yes.</summary>
internal interface IViewServices
{
    string? PickFolder(string title);
    bool Confirm(string title, string message);
    /// <summary>One of <paramref name="choices"/> (its index), or null when cancelled.</summary>
    /// <summary>One of <paramref name="choices"/>, or null. With <paramref name="preselectFirst"/>
    /// false nothing is chosen until the person picks, so Enter alone cannot pick for them.</summary>
    int? PickOne(string title, string prompt, IReadOnlyList<string> choices, string okLabel, bool preselectFirst = true, string? listName = null);
    /// <summary>Re-colours the open window with the chosen accent.</summary>
    void ApplyAccent(string accent);
    /// <summary>Shows a folder in Explorer (already checked by AgentSetup.SaveFolderToOpen).</summary>
    void OpenFolder(string folder);
    /// <summary>Opens the browser at the server's installer page (AG-6 part 2). Never
    /// downloads or runs anything itself.</summary>
    void OpenUrl(Uri url);
}

/// <summary>
/// The window's state, rebuilt from <see cref="AgentSnapshot"/> on every change. It holds no
/// rule of its own: the words come from <see cref="StatusText"/>, the actions from
/// <see cref="AgentRuntime"/> and <see cref="AgentSetup"/>.
/// </summary>
internal sealed class MainViewModel : ObservableObject
{
    public const int OverviewTab = 0, GamesTab = 1, ActivityTab = 2, SettingsTab = 3;

    private readonly AgentRuntime _runtime;
    private readonly AgentFiles _files;
    private readonly Dispatcher _ui;
    private readonly IViewServices _view;
    private readonly IAutostart _autostart;
    private readonly TimeProvider _clock;
    private readonly ICollectionView _gamesView;
    private AgentSnapshot _snapshot;
    private PairingInfo _pairing;
    private IReadOnlyList<GameView>? _shownGames;
    private int _renderQueued;

    public MainViewModel(AgentRuntime runtime, AgentFiles files, Dispatcher ui, IViewServices view, IAutostart autostart, TimeProvider? clock = null)
    {
        _runtime = runtime;
        _files = files;
        _ui = ui;
        _view = view;
        _autostart = autostart;
        _clock = clock ?? TimeProvider.System;
        _gamesView = CollectionViewSource.GetDefaultView(Games);
        _gamesView.Filter = o => o is GameRow g && (string.IsNullOrWhiteSpace(_search)
            || g.Name.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase));

        _snapshot = runtime.Service.Snapshot();
        _pairing = runtime.Pairing();
        FixCommand = new AsyncCommand(_ => Fix());
        ScanCommand = new AsyncCommand(_ => Run(() => _runtime.ScanNowAsync(), m => OverviewError = m));
        BackupCommand = new AsyncCommand(_ => BackUpSelected(), _ => SelectedKeys().Count > 0 && _pairing.Paired);
        BackupAllCommand = new AsyncCommand(_ => BackUpAllThatNeedIt(), _ => _pairing.Paired && _snapshot.Games.Any(AgentService.NeedsBackup));
        OpenFolderCommand = new AsyncCommand(_ => OpenSaveFolder(), _ => _selectedGames.Count <= 1 && SelectedGame?.SaveFolder is not null);
        RestoreCommand = new AsyncCommand(_ => Restore(), _ => _selectedGames.Count <= 1 && SelectedGame is not null && _pairing.Paired);
        OpenLogFolderCommand = new AsyncCommand(_ => OpenLogFolder());
        PairCommand = new AsyncCommand(p => Pair((p as System.Windows.Controls.PasswordBox)?.Password ?? ""), _ => !string.IsNullOrWhiteSpace(PairServer) && !string.IsNullOrWhiteSpace(PairUser));
        ForgetCommand = new AsyncCommand(_ => Forget());
        AddFolderCommand = new AsyncCommand(_ => AddFolder());
        RemoveFolderCommand = new AsyncCommand(_ => RemoveFolder(), _ => SelectedFolder is not null);
        AddCustomCommand = new AsyncCommand(_ => AddCustom(), _ => !string.IsNullOrWhiteSpace(NewCustomName));
        RemoveCustomCommand = new AsyncCommand(_ => RemoveCustom(), _ => SelectedCustom is not null);
        LinkCommand = new AsyncCommand(_ => Link(), _ => SelectedUnmatched is not null);
        UnlinkCommand = new AsyncCommand(_ => Unlink(), _ => SelectedLink is not null);
        DownloadUpdateCommand = new AsyncCommand(_ => OpenInstaller(), _ => HasUpdate);

        _startWithWindows = SafeAutostart();
        foreach (var a in Accents.All) AccentChoices.Add(new AccentChoice(a.Name, Theme.Brush(a.Base)));
        _selectedAccent = AccentChoices.First(a => a.Name == Accents.Find(SafeSettings()?.Accent).Name);
        foreach (var h in GameTracker.Agent.Automation.BackupSchedule.Choices) ScheduleChoices.Add(new ScheduleChoice(h, StatusText.Schedule(h)));
        var stored = SafeSettings() ?? new AgentSettings();
        _selectedSchedule = ScheduleChoices.First(c => c.Hours == stored.ScheduleHours);
        _afterExitBackups = stored.AfterExitEnabled;
        PairComputer = Environment.MachineName;
        foreach (var e in runtime.Log.Entries()) Activity.Add(Row(e));
        LoadSettingsLists();
        Render(_snapshot, _pairing);

        runtime.Service.Changed += OnChanged;
        runtime.Log.Added += e => _ui.BeginInvoke(() =>
        {
            Activity.Insert(0, Row(e));
            while (Activity.Count > ActivityLog.Capacity) Activity.RemoveAt(Activity.Count - 1);
        });
        runtime.PairingChanged += p => _ui.BeginInvoke(() => Render(_snapshot, p));

        // "5 min ago" must keep moving while nothing else changes.
        // The update check rides the same tick; UpdateCheck itself asks at most every 6 hours.
        var tick = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) =>
        {
            Render(_snapshot, _pairing);
            _ = CheckForUpdate();
        }, ui);
        tick.Start();
        _ = CheckForUpdate();
    }

    // ------------------------------------------------------------------ update notice (AG-6 part 2)

    private string _updateText = "";
    private bool _hasUpdate;

    /// <summary>"Version X is available…" (StatusText.UpdateAvailable), or empty.</summary>
    public string UpdateText { get => _updateText; private set => Set(ref _updateText, value); }
    public bool HasUpdate { get => _hasUpdate; private set { if (Set(ref _hasUpdate, value)) DownloadUpdateCommand.Refresh(); } }
    public string UpdateButton { get; } = StatusText.UpdateButton;
    public string UpdateButtonName { get; } = StatusText.UpdateButtonName;
    public AsyncCommand DownloadUpdateCommand { get; }

    private Version? _checked;

    private async Task CheckForUpdate()
    {
        var available = await _runtime.CheckForUpdateAsync().ConfigureAwait(true);
        // Only a CHANGED answer re-renders: the check is throttled, and most ticks repeat it.
        if (available == _checked) return;
        _checked = available;
        ShowUpdate(available);
    }

    /// <summary>Shows (or hides) the banner. Internal so the self-test can render it.</summary>
    private Version? _shown;

    internal void ShowUpdate(Version? available)
    {
        _shown = available;
        UpdateText = StatusText.UpdateBanner(available) ?? "";
        HasUpdate = available is not null;
    }

    private Task OpenInstaller()
    {
        // The paired server's own installer, through the browser: the owner downloads and runs
        // it (Option B, no auto-update). The address is rebuilt from settings, never from the
        // server's JSON, so the file names nowhere else to go.
        var server = SafeSettings()?.Server;
        if (string.IsNullOrWhiteSpace(server)) return Task.CompletedTask;
        try
        {
            _view.OpenUrl(Updates.UpdateCheck.InstallerUri(ServerAddress.Parse(server), _shown));
        }
        catch (ArgumentException)
        {
            // An unreadable address cannot be opened; the pairing form says why.
        }
        return Task.CompletedTask;
    }

    // A change is only a SIGNAL. Several threads raise it, each with a snapshot built a moment
    // before, and they can arrive out of order: rendering the payload let an older "Scanning"
    // overwrite a newer "Idle" for hours (Architect, AG-3 part 2). The UI thread reads the
    // service's state when it renders, so the last render is always the newest. Progress
    // raises a change per chunk: one render is queued at a time.
    private void OnChanged(AgentSnapshot _)
    {
        if (System.Threading.Interlocked.Exchange(ref _renderQueued, 1) == 1) return;
        _ui.BeginInvoke(() =>
        {
            System.Threading.Volatile.Write(ref _renderQueued, 0);
            Render(_runtime.Service.Snapshot(), _pairing);
        });
    }

    // ------------------------------------------------------------------ top bar

    private string _statusTitle = "", _statusDetail = "", _fixLabel = "", _serverText = "", _accountText = "",
        _computerText = "", _heartbeatText = "", _versionText = "";
    private Brush _statusBrush = Brushes.Gray;
    private bool _hasFix;
    private FixAction _fix;

    public string StatusTitle { get => _statusTitle; private set => Set(ref _statusTitle, value); }
    public string StatusDetail { get => _statusDetail; private set => Set(ref _statusDetail, value); }
    public Brush StatusBrush { get => _statusBrush; private set => Set(ref _statusBrush, value); }
    public string FixLabel { get => _fixLabel; private set => Set(ref _fixLabel, value); }
    public bool HasFix { get => _hasFix; private set => Set(ref _hasFix, value); }
    public string ServerText { get => _serverText; private set => Set(ref _serverText, value); }
    public string AccountText { get => _accountText; private set => Set(ref _accountText, value); }
    public string ComputerText { get => _computerText; private set => Set(ref _computerText, value); }
    public string HeartbeatText { get => _heartbeatText; private set => Set(ref _heartbeatText, value); }
    public string VersionText { get => _versionText; private set => Set(ref _versionText, value); }
    public StatusLevel Level { get; private set; }
    public string Tooltip { get; private set; } = "GameTracker Agent";
    /// <summary>The tray menu's first line.</summary>
    public string TrayStatus { get; private set; } = "GameTracker Agent";

    /// <summary>Raised when the games list was rebuilt, with the rows that should stay selected.</summary>
    public event Action<IReadOnlyList<GameRow>>? GamesRebuilt;

    /// <summary>Raised after every render, for the tray icon.</summary>
    public event Action? Rendered;

    public AsyncCommand FixCommand { get; }

    private Task Fix()
    {
        switch (_fix)
        {
            case FixAction.Pair:
                SelectedTab = SettingsTab;
                FocusPairRequested?.Invoke();
                break;
            case FixAction.Retry:
                _runtime.RetryNow();
                break;
        }
        return Task.CompletedTask;
    }

    /// <summary>Asks the view to put the keyboard in the pairing form.</summary>
    public event Action? FocusPairRequested;

    private int _selectedTab;
    public int SelectedTab { get => _selectedTab; set => Set(ref _selectedTab, value); }

    // ------------------------------------------------------------------ overview

    private string _activityText = "", _discovered = "0", _bySource = "", _withSaves = "0", _changed = "0",
        _never = "0", _failed = "0", _lastScan = "", _problems = "";
    private string? _overviewError;
    private bool _busy, _indeterminate, _hasProblems;
    private double _progress;

    public string ActivityText { get => _activityText; private set => Set(ref _activityText, value); }
    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); }
    public bool IsIndeterminate { get => _indeterminate; private set => Set(ref _indeterminate, value); }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string Discovered { get => _discovered; private set => Set(ref _discovered, value); }
    public string DiscoveredBySource { get => _bySource; private set => Set(ref _bySource, value); }
    public string WithSaves { get => _withSaves; private set => Set(ref _withSaves, value); }
    public string ChangedCount { get => _changed; private set => Set(ref _changed, value); }
    public string NeverBackedUp { get => _never; private set => Set(ref _never, value); }
    public string FailedCount { get => _failed; private set => Set(ref _failed, value); }
    private bool _hasChanged, _hasFailed;
    private string _backedUp = "0", _backedUpDetail = "", _changedHint = "";
    public bool HasChanged { get => _hasChanged; private set => Set(ref _hasChanged, value); }
    public bool HasFailed { get => _hasFailed; private set => Set(ref _hasFailed, value); }
    public string BackedUp { get => _backedUp; private set => Set(ref _backedUp, value); }
    public string BackedUpDetail { get => _backedUpDetail; private set => Set(ref _backedUpDetail, value); }
    public string ChangedHint { get => _changedHint; private set => Set(ref _changedHint, value); }
    public string LastScanText { get => _lastScan; private set => Set(ref _lastScan, value); }
    public string ProblemsText { get => _problems; private set => Set(ref _problems, value); }
    public bool HasProblems { get => _hasProblems; private set => Set(ref _hasProblems, value); }
    public string? OverviewError { get => _overviewError; private set => Set(ref _overviewError, value); }
    private string? _scanError;
    /// <summary>Why the last scan could not look for saves (Ludusavi, its game list), or null.</summary>
    public string? ScanError { get => _scanError; private set => Set(ref _scanError, value); }

    public AsyncCommand ScanCommand { get; }

    // ------------------------------------------------------------------ games

    public ObservableCollection<GameRow> Games { get; } = [];
    private string _search = "";
    private GameRow? _selectedGame;
    private string? _gamesMessage;
    private string _gamesEmpty = "";

    public string Search
    {
        get => _search;
        set { if (Set(ref _search, value)) _gamesView.Refresh(); }
    }

    public GameRow? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (!Set(ref _selectedGame, value)) return;
            BackupCommand.Refresh();
            OpenFolderCommand.Refresh();
            RestoreCommand.Refresh();
        }
    }

    // Every selected row (the list allows several); the view reports them, since a ListView's
    // SelectedItems cannot be bound.
    private List<GameRow> _selectedGames = [];

    public void SetSelectedGames(IEnumerable<GameRow> rows)
    {
        _selectedGames = rows.ToList();
        BackupCommand.Refresh();
        OpenFolderCommand.Refresh();
        RestoreCommand.Refresh();
        Notify(nameof(OpenFolderTip));
    }

    /// <summary>Why "Open save folder" is (or is not) available: it opens ONE game's saves.</summary>
    public string OpenFolderTip => _selectedGames.Count > 1
        ? "Select one game to see its saves"
        : "Show the selected game's saves in Explorer";

    private List<string> SelectedKeys()
    {
        var rows = _selectedGames.Count > 0 ? _selectedGames : SelectedGame is { } one ? [one] : [];
        return rows.Where(r => r.CanBackUp).Select(r => r.Key).ToList();
    }

    public AsyncCommand BackupAllCommand { get; }
    public AsyncCommand OpenFolderCommand { get; }

    public string? GamesMessage { get => _gamesMessage; private set => Set(ref _gamesMessage, value); }
    public string GamesEmptyText { get => _gamesEmpty; private set => Set(ref _gamesEmpty, value); }
    public AsyncCommand BackupCommand { get; }

    private async Task BackUpSelected()
    {
        var keys = SelectedKeys();
        if (keys.Count > 1)
        {
            await BackUpMany(keys).ConfigureAwait(true);
            return;
        }
        if (keys.Count == 0 || Games.FirstOrDefault(g => g.Key == keys[0]) is not { } game) return;
        var (ok, report) = await Run(() => _runtime.BackupNowAsync(game.Key), m => GamesMessage = m).ConfigureAwait(true);
        if (!ok || report is null) return;
        GamesMessage = report.Outcome switch
        {
            BackupOutcome.Uploaded => $"{game.Name} was backed up ({AgentService.FormatBytes(report.Backup!.SizeBytes)}).",
            BackupOutcome.Unchanged => $"{game.Name} has not changed since its last backup; nothing was uploaded.",
            _ => $"No save files were found for {game.Name}.",
        };
    }

    private Task BackUpAllThatNeedIt() =>
        BackUpMany(_snapshot.Games.Where(AgentService.NeedsBackup).Select(g => g.Key).ToList());

    private async Task BackUpMany(List<string> keys)
    {
        if (keys.Count == 0) return;
        var (ok, results) = await Run(() => _runtime.BackupManyAsync(keys), m => GamesMessage = m).ConfigureAwait(true);
        if (!ok || results is null) return;
        GamesMessage = StatusText.BackupSummary(
            results.Count(r => r.Report?.Outcome == BackupOutcome.Uploaded),
            results.Count(r => r.Report?.Outcome == BackupOutcome.Unchanged),
            results.Count(r => r.Report?.Outcome == BackupOutcome.NoSaves),
            results.Count(r => r.Error is not null));
    }

    public AsyncCommand RestoreCommand { get; }

    /// <summary>Restore… on the Games tab (AG-5): the game's backups on the server, one
    /// chosen, an "are you sure?" stating what happens, then the same restore a web request
    /// runs (its checks and its safety backup), without asking the web app to start it.</summary>
    private async Task Restore()
    {
        if (SelectedGame is not { } game) return;
        var (listed, backups) = await Run(() => _runtime.ListBackupsAsync(game.Key), m => GamesMessage = m).ConfigureAwait(true);
        if (!listed || backups is null) return;
        if (backups.Count == 0)
        {
            GamesMessage = $"There are no backups of {game.Name} on the server yet.";
            return;
        }
        var now = _clock.GetUtcNow();
        var pick = _view.PickOne($"Restore {game.Name}", $"Choose the backup of {game.Name} to restore:",
            backups.Select(b => StatusText.BackupChoice(b, now)).ToList(), "Restore…");
        if (pick is not { } i || i < 0 || i >= backups.Count) return;
        var backup = backups[i];
        if (!_view.Confirm($"Restore {game.Name}?", StatusText.RestoreConfirmation(game.Name, backup))) return;
        GamesMessage = null;
        try
        {
            var (ok, report) = await Run(() => _runtime.RestoreNowAsync(backup.Id, game.Key), m => GamesMessage = m).ConfigureAwait(true);
            if (ok && report is not null) GamesMessage = StatusText.RestoreDone(report);
        }
        catch (GameTracker.Agent.Restore.RestoreFailedException e)
        {
            GamesMessage = e.Message;
        }
    }

    private Task OpenSaveFolder()
    {
        if (SelectedGame is not { } game) return Task.CompletedTask;
        var folder = AgentSetup.SaveFolderToOpen(game.SaveFolder);
        if (folder is null)
        {
            GamesMessage = $"{game.Name}'s save folder is not on this computer now. Scan again.";
            return Task.CompletedTask;
        }
        GamesMessage = null;
        _view.OpenFolder(folder);
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ activity

    public ObservableCollection<ActivityRow> Activity { get; } = [];

    /// <summary>The folder holding agent.log, for a person sending it to whoever helps them.</summary>
    public AsyncCommand OpenLogFolderCommand { get; }

    private string? _activityMessage;
    public string? ActivityMessage { get => _activityMessage; private set => Set(ref _activityMessage, value); }

    private Task OpenLogFolder()
    {
        // The same check as a save folder: local, existing, never a shell namespace.
        if (AgentSetup.SaveFolderToOpen(_files.Root) is not { } folder)
        {
            ActivityMessage = "The log folder could not be opened: it is not a folder on this computer.";
            return Task.CompletedTask;
        }
        ActivityMessage = null;
        _view.OpenFolder(folder);
        return Task.CompletedTask;
    }

    // The owner's own clock format; a date only when it is not today.
    private ActivityRow Row(ActivityEntry e)
    {
        var at = e.At.ToLocalTime();
        var today = _clock.GetLocalNow().Date;
        var format = at.Date == today ? "t" : "MMM d, t";
        return new(at.ToString(format, System.Globalization.CultureInfo.CurrentCulture), e.Text);
    }

    // ------------------------------------------------------------------ settings

    private bool _isPaired, _startWithWindows;
    private string _pairServer = "", _pairUser = "", _pairComputer = "", _newCustomName = "";
    private string? _pairError, _settingsError, _selectedFolder;
    private CustomGameRow? _selectedCustom;

    public bool IsPaired { get => _isPaired; private set => Set(ref _isPaired, value); }

    public string PairServer
    {
        get => _pairServer;
        set { if (Set(ref _pairServer, value)) PairCommand.Refresh(); }
    }

    public string PairUser
    {
        get => _pairUser;
        set { if (Set(ref _pairUser, value)) PairCommand.Refresh(); }
    }

    public string PairComputer { get => _pairComputer; set => Set(ref _pairComputer, value); }
    public string? PairError { get => _pairError; private set => Set(ref _pairError, value); }
    public string? SettingsError { get => _settingsError; private set => Set(ref _settingsError, value); }
    public AsyncCommand PairCommand { get; }
    public AsyncCommand ForgetCommand { get; }

    private string _pairButtonText = "_" + StatusText.PairButton(false);
    /// <summary>"Pair", or "Pairing…" while it runs: the button stays focused and says so.</summary>
    public string PairButtonText { get => _pairButtonText; private set => Set(ref _pairButtonText, value); }

    // ------------------------------------------------------------------ appearance

    public ObservableCollection<AccentChoice> AccentChoices { get; } = [];
    private AccentChoice _selectedAccent;

    public AccentChoice SelectedAccent
    {
        get => _selectedAccent;
        set
        {
            if (value is null || !Set(ref _selectedAccent, value)) return;
            try
            {
                AgentSetup.SetAccent(_files, value.Name);
                SettingsError = null;
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
            {
                SettingsError = $"The accent could not be saved: {e.Message}";
            }
            _view.ApplyAccent(value.Name);
        }
    }

    // ------------------------------------------------------------------ automatic backups (AG-6)

    public ObservableCollection<ScheduleChoice> ScheduleChoices { get; } = [];
    private ScheduleChoice _selectedSchedule;
    private bool _afterExitBackups;
    private string _nextScheduledText = "";

    public ScheduleChoice SelectedSchedule
    {
        get => _selectedSchedule;
        set
        {
            if (value is null || Equals(_selectedSchedule, value)) return;
            try
            {
                // Saved FIRST: the list only moves once the file says so, as AfterExitBackups
                // does. A failed save snaps the selection back to what is really in effect.
                AgentSetup.SetSchedule(_files, value.Hours);
                Set(ref _selectedSchedule, value);
                SettingsError = null;
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
            {
                SettingsError = $"The schedule could not be saved: {e.Message}";
                Notify(nameof(SelectedSchedule));
            }
            RenderSchedule();
        }
    }

    public bool AfterExitBackups
    {
        get => _afterExitBackups;
        set
        {
            if (_afterExitBackups == value) return;
            try
            {
                AgentSetup.SetAfterExit(_files, value);
                Set(ref _afterExitBackups, value);
                SettingsError = null;
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
            {
                SettingsError = $"The setting could not be saved: {e.Message}";
                Notify(nameof(AfterExitBackups));
            }
        }
    }

    /// <summary>"Next scheduled backup: in 3 h", or that they are off.</summary>
    public string NextScheduledText { get => _nextScheduledText; private set => Set(ref _nextScheduledText, value); }

    private void RenderSchedule()
    {
        NextScheduledText = StatusText.NextScheduled(
            _runtime.Service.NextScheduledBackupAt(_selectedSchedule.Hours), _snapshot, _clock.GetUtcNow());
    }

    private AgentSettings? SafeSettings()
    {
        try
        {
            return _files.LoadSettings();
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
        {
            return null;
        }
    }

    public ObservableCollection<string> GameFolders { get; } = [];
    public ObservableCollection<CustomGameRow> CustomGames { get; } = [];

    public string? SelectedFolder
    {
        get => _selectedFolder;
        set { if (Set(ref _selectedFolder, value)) RemoveFolderCommand.Refresh(); }
    }

    public CustomGameRow? SelectedCustom
    {
        get => _selectedCustom;
        set { if (Set(ref _selectedCustom, value)) RemoveCustomCommand.Refresh(); }
    }

    public string NewCustomName
    {
        get => _newCustomName;
        set { if (Set(ref _newCustomName, value)) AddCustomCommand.Refresh(); }
    }

    public AsyncCommand AddFolderCommand { get; }
    public AsyncCommand RemoveFolderCommand { get; }
    public AsyncCommand AddCustomCommand { get; }
    public AsyncCommand RemoveCustomCommand { get; }

    // ------------------------------------------------------------------ linking by hand (AG-7)

    private UnmatchedRow? _selectedUnmatched;
    private LinkRow? _selectedLink;

    public ObservableCollection<UnmatchedRow> UnmatchedSaves { get; } = [];
    public ObservableCollection<LinkRow> GameLinks { get; } = [];

    public UnmatchedRow? SelectedUnmatched
    {
        get => _selectedUnmatched;
        set { if (Set(ref _selectedUnmatched, value)) LinkCommand.Refresh(); }
    }

    public LinkRow? SelectedLink
    {
        get => _selectedLink;
        set { if (Set(ref _selectedLink, value)) UnlinkCommand.Refresh(); }
    }

    public AsyncCommand LinkCommand { get; }
    public AsyncCommand UnlinkCommand { get; }

    /// <summary>Asks which installed game the selected saves belong to, links them, and
    /// scans so the Games tab shows the result. Games without saves come first: they are
    /// what a link is for.</summary>
    private async Task Link()
    {
        if (SelectedUnmatched is not { } saves) return;
        var games = _snapshot.Games
            .Where(g => global::GameTracker.Agent.Games.GameLinks.Linkable(g.Source))
            .OrderBy(g => g.HasSaves)
            .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (games.Count == 0)
        {
            SettingsError = "No games were found to link these saves to. Add a game folder, then scan.";
            return;
        }
        var pick = _view.PickOne($"Link the saves of {saves.Title}",
            $"Which game on this computer are the saves of \"{saves.Title}\" from? They are backed up as that game's from now on.",
            games.Select(g => StatusText.LinkGameChoice(g.Name, g.Source, g.HasSaves)).ToList(), "Link",
            preselectFirst: false, listName: "Games on this computer");
        if (pick is not { } i || i < 0 || i >= games.Count) return;
        if (Try(() => AgentSetup.LinkGame(_files, games[i].Key, saves.Title))) await RescanAfterSettingsChange().ConfigureAwait(true);
    }

    private async Task Unlink()
    {
        if (SelectedLink is not { } link) return;
        var removed = false;
        if (Try(() => removed = AgentSetup.UnlinkGame(_files, link.GameKey)) && removed) await RescanAfterSettingsChange().ConfigureAwait(true);
    }

    private string _unmatchedEmptyText = "";

    /// <summary>Under an empty unmatched list: before any scan there is nothing to say yet.</summary>
    public string UnmatchedEmptyText
    {
        get => _unmatchedEmptyText;
        private set => Set(ref _unmatchedEmptyText, value);
    }

    /// <summary>The two AG-7 lists: the saves the last scan left unmatched (state.json), and
    /// the links (settings.json), named by the games the last scan found.</summary>
    private void LoadLinkLists()
    {
        try
        {
            var state = _files.LoadState();
            var settings = _files.LoadSettings();
            UnmatchedEmptyText = StatusText.UnmatchedEmpty(state.LastScanAt is not null);
            Replace(UnmatchedSaves, (state.UnmatchedSaves ?? [])
                .Where(u => u is not null)
                .Select(u => new UnmatchedRow(u.Title, StatusText.UnmatchedSave(u.Title, u.Bytes))));
            Replace(GameLinks, (settings.GameLinks ?? [])
                .Where(l => l is not null && l.GameKey is not null && l.Title is not null)
                .Select(l => new LinkRow(l.GameKey, StatusText.GameLink(state.Games.GetValueOrDefault(l.GameKey)?.Name, l.Title))));
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
        {
            SettingsError = $"The saves found could not be read: {e.Message}";
        }
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (_startWithWindows == value) return;
            try
            {
                _autostart.Set(value);
                Set(ref _startWithWindows, value);
                SettingsError = null;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
            {
                SettingsError = $"Windows did not allow that change: {e.Message}";
                Notify(nameof(StartWithWindows));
            }
        }
    }

    private bool SafeAutostart()
    {
        try
        {
            return _autostart.IsEnabled;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            return false;
        }
    }

    private async Task Pair(string password)
    {
        PairError = null;
        ServerAddress server;
        try
        {
            server = ServerAddress.Parse(PairServer.Trim());
        }
        catch (ArgumentException e)
        {
            PairError = e.Message;
            return;
        }
        if (password.Length == 0)
        {
            PairError = "Enter your GameTracker password.";
            return;
        }
        var user = PairUser.Trim();
        var computer = PairComputer.Trim().Length == 0 ? Environment.MachineName : PairComputer.Trim();
        PairButtonText = StatusText.PairButton(true);
        bool ok;
        try
        {
            (ok, _) = await Run(() => _runtime.PairAsync(server, user, password, computer), m => PairError = m).ConfigureAwait(true);
        }
        finally
        {
            PairButtonText = "_" + StatusText.PairButton(false);
        }
        if (!ok) return;
        PairPasswordClearRequested?.Invoke();
        SelectedTab = OverviewTab;
    }

    /// <summary>Asks the view to empty the password box (it is never bound).</summary>
    public event Action? PairPasswordClearRequested;

    private async Task Forget()
    {
        if (!_view.Confirm("Forget this computer?",
                "GameTracker Agent will delete this computer's token and stop backing up its saves.\n\n" +
                "Your backups stay on the server. Unpair the computer on the web app's Computers page as well.")) return;
        await Run(() => _runtime.ForgetAsync(), m => SettingsError = m).ConfigureAwait(true);
    }

    private async Task AddFolder()
    {
        var folder = _view.PickFolder("Choose a folder whose sub-folders are games");
        if (folder is null) return;
        if (Try(() => AgentSetup.AddGameFolder(_files, folder))) await RescanAfterSettingsChange().ConfigureAwait(true);
    }

    private async Task RemoveFolder()
    {
        if (SelectedFolder is not { } folder) return;
        if (Try(() => AgentSetup.RemoveGameFolder(_files, folder))) await RescanAfterSettingsChange().ConfigureAwait(true);
    }

    private async Task AddCustom()
    {
        var name = NewCustomName;
        var folder = _view.PickFolder($"Choose the folder that holds {name.Trim()}'s saves");
        if (folder is null) return;
        if (Try(() => AgentSetup.AddCustomGame(_files, name, folder)))
        {
            NewCustomName = "";
            await RescanAfterSettingsChange().ConfigureAwait(true);
        }
    }

    private async Task RemoveCustom()
    {
        if (SelectedCustom is not { } game) return;
        if (!_view.Confirm($"Remove {game.Name}?", $"{game.Name} will no longer be backed up from this computer. Its backups stay on the server.")) return;
        if (Try(() => AgentSetup.RemoveCustomGame(_files, game.Name))) await RescanAfterSettingsChange().ConfigureAwait(true);
    }

    // What the settings changed only shows after a scan, so run one rather than leave the
    // overview describing the old setup.
    private Task<bool> RescanAfterSettingsChange() => Run(() => _runtime.ScanNowAsync(), m => SettingsError = m);

    private bool Try(Action change)
    {
        try
        {
            change();
            SettingsError = null;
            LoadSettingsLists();
            return true;
        }
        catch (Exception e) when (e is ArgumentException or System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
        {
            SettingsError = e.Message;
            return false;
        }
    }

    private void LoadSettingsLists()
    {
        LoadLinkLists();
        try
        {
            var settings = _files.LoadSettings();
            Replace(GameFolders, settings.GameFolders);
            Replace(CustomGames, settings.CustomGames.Select(c => new CustomGameRow(c.Name, c.SaveFolder)));
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
        {
            SettingsError = $"settings.json could not be read: {e.Message}";
        }
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    // ------------------------------------------------------------------ the one render

    /// <summary>Shows <paramref name="s"/>. Every change, and the self-test, goes through here.</summary>
    public void Render(AgentSnapshot s, PairingInfo pairing)
    {
        _snapshot = s;
        _pairing = pairing;
        var now = _clock.GetUtcNow();
        var c = StatusText.Connection(s, pairing);
        StatusTitle = c.Title;
        StatusDetail = c.Detail;
        Level = c.Level;
        StatusBrush = Brush(c.Level switch
        {
            StatusLevel.Good => "Good",
            StatusLevel.Attention => "Attention",
            _ => "Problem",
        });
        _fix = c.Fix;
        HasFix = c.Fix != FixAction.None;
        FixLabel = c.FixLabel ?? "";
        ServerText = pairing.Server ?? "Not paired";
        AccountText = pairing.Username ?? "–";
        ComputerText = pairing.ComputerName ?? Environment.MachineName;
        HeartbeatText = s.LastHeartbeatAt is null ? "No heartbeat yet" : $"{StatusText.Ago(s.LastHeartbeatAt, now)} · {StatusText.Latency(s.LastLatency)}";
        VersionText = $"Agent {AgentHttp.Version.Split('+')[0]} · Ludusavi {s.LudusaviVersion ?? "–"}";
        Tooltip = StatusText.Tooltip(s, pairing);
        TrayStatus = StatusText.TrayStatusLine(s, pairing);

        ActivityText = StatusText.Activity(s.Activity, s.NextScanAt, now);
        RenderSchedule();
        ScanError = s.LastScanError is null ? null : $"Saves were not checked in the last scan: {s.LastScanError}";
        IsBusy = s.Activity.Kind != ActivityKind.Idle;
        IsIndeterminate = IsBusy && s.Activity.Progress is null;
        Progress = (s.Activity.Progress ?? 0) * 100;
        Discovered = s.Summary.Discovered.ToString(System.Globalization.CultureInfo.InvariantCulture);
        DiscoveredBySource = s.Summary.BySource.Count == 0 ? "No launchers found yet"
            : string.Join(" · ", s.Summary.BySource.OrderByDescending(kv => kv.Value).Select(kv => $"{StatusText.Source(kv.Key)} {kv.Value}"));
        WithSaves = s.Summary.WithSaves.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ChangedCount = s.Summary.Changed.ToString(System.Globalization.CultureInfo.InvariantCulture);
        NeverBackedUp = s.Summary.NeverBackedUp.ToString(System.Globalization.CultureInfo.InvariantCulture);
        FailedCount = s.Summary.Failed.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Amber and red only when there is something there: a healthy first run is not an alarm.
        HasChanged = s.Summary.Changed > 0;
        HasFailed = s.Summary.Failed > 0;
        var upToDate = s.Games.Count(g => g.Status == GameStatus.UpToDate);
        BackedUp = upToDate.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var lastBackup = s.Games.Max(g => g.LastBackupAt);
        BackedUpDetail = $"of {s.Summary.WithSaves} with saves · " + (lastBackup is null ? "nothing backed up yet" : $"last backup {StatusText.Ago(lastBackup, now)}");
        ChangedHint = pairing.Paired ? "Back them up from the Games tab or the web app" : "Pair this computer to back them up";
        LastScanText = s.LastScanAt is null ? "Never scanned" : $"Last scan {StatusText.Ago(s.LastScanAt, now)}";
        HasProblems = s.LastScanProblems.Count > 0;
        ProblemsText = HasProblems
            ? $"The last scan could not read {StatusText.Count(s.LastScanProblems.Count, "place")}:\n" + string.Join("\n", s.LastScanProblems.Take(5))
            : "";

        IsPaired = pairing.Paired && s.Connection != ConnectionState.TokenRevoked;
        if (!IsPaired && PairServer.Length == 0 && pairing.Server is not null) PairServer = pairing.Server;
        if (!IsPaired && PairUser.Length == 0 && pairing.Username is not null) PairUser = pairing.Username;

        // The table is rebuilt only when the list itself changed (a scan or a backup), not on
        // every progress tick, so the selection and scroll position survive.
        if (!ReferenceEquals(_shownGames, s.Games))
        {
            _shownGames = s.Games;
            var selected = SelectedGame?.Key;
            // Read before Clear(): clearing the list empties the view's selection.
            var many = _selectedGames.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            Games.Clear();
            foreach (var g in s.Games) Games.Add(ToRow(g, now));
            SelectedGame = Games.FirstOrDefault(g => g.Key == selected);
            _selectedGames = Games.Where(g => many.Contains(g.Key)).ToList();
            GamesRebuilt?.Invoke(_selectedGames);
            // A scan changes which saves are unmatched and which games the links name.
            LoadLinkLists();
        }
        else
        {
            // Only the "ago" column moves with time; it is updated in place.
            for (var i = 0; i < Games.Count && i < s.Games.Count; i++)
            {
                Games[i].LastBackup = LastBackupText(s.Games[i], now);
            }
        }
        GamesEmptyText = s.LastScanAt is null
            ? "No scan has run yet. Choose Scan now on the Overview tab."
            : "No games were found. Add a game folder or a custom game in Settings.";
        BackupCommand.Refresh();
        BackupAllCommand.Refresh();
        RestoreCommand.Refresh();
        OpenFolderCommand.Refresh();
        Rendered?.Invoke();
    }

    private static GameRow ToRow(GameView g, DateTimeOffset now) => new(
        g.Key, g.Name, StatusText.Source(g.Source),
        g.HasSaves ? AgentService.FormatBytes(g.SaveBytes) : "–",
        LastBackupText(g, now),
        StatusText.Status(g.Status), g.Status.ToString(), g.LastError, g.HasSaves, g.SaveFolder);

    private static string LastBackupText(GameView g, DateTimeOffset now) =>
        g.LastBackupAt is null ? "Never" : StatusText.Ago(g.LastBackupAt, now);

    private static Brush Brush(string key) => Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;

    // ------------------------------------------------------------------ errors

    /// <summary>Runs an action off the UI thread and shows a failure in <paramref name="show"/>
    /// rather than crash: everything an action can fail with is something the owner can read.</summary>
    private static async Task<bool> Run(Func<Task> action, Action<string?> show)
    {
        var (ok, _) = await Run(async () => { await action().ConfigureAwait(false); return true; }, show).ConfigureAwait(true);
        return ok;
    }

    /// <summary>The same, for an action with a result. Returns on the UI thread.</summary>
    private static async Task<(bool Ok, T? Value)> Run<T>(Func<Task<T>> action, Action<string?> show)
    {
        show(null);
        try
        {
            return (true, await Task.Run(action).ConfigureAwait(true));
        }
        catch (Exception e) when (e is ApiException or HttpRequestException or Ludusavi.LudusaviException or ArgumentException
                                       or System.IO.IOException or UnauthorizedAccessException or InvalidOperationException
                                       or UnknownGameException or TaskCanceledException or System.IO.InvalidDataException
                                       or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            show(e is TaskCanceledException ? "The server did not answer in time." : e.Message);
            return (false, default);
        }
    }
}
