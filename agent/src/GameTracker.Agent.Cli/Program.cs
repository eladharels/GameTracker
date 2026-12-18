using System.Globalization;
using GameTracker.Agent;
using GameTracker.Agent.Api;
using GameTracker.Agent.Games;
using GameTracker.Agent.Ludusavi;
using GameTracker.Agent.Presentation;
using GameTracker.Agent.Storage;

// gt-agent: the headless host. Exit codes: 0 ok, 1 failed, 2 usage, 3 not paired / revoked.
return await Cli.MainAsync(args).ConfigureAwait(false);

internal static class Cli
{
    private const string Usage = """
        gt-agent <command> [options]

          pair --server <url> --user <name> [--name <computer>]
                                  Pair this computer. The password is read from the
                                  GT_AGENT_PASSWORD variable, or asked for.
          status                  Show the pairing and the last scan.
          scan                    Find installed games and their saves; report them.
          add-folder <path>       Treat each sub-folder of <path> as a game.
          add-custom <name> <save-folder>
                                  Back up <save-folder> as the game <name>.
          links                   List the saves the last scan found but could not match
                                  to a game, and the games you linked by hand.
          link <game-key> <title> Back up the saves found as <title> for that game (for a
                                  game folder named differently from the game). Applies
                                  at the next scan.
          unlink <game-key>       Remove a game's link.
          backup <game-key>       Back up one game now (keys are listed by `status`).
          restore <backup-id> [--yes]
                                  Restore a stored backup on this computer. Its game's
                                  current saves are backed up first. Asks to confirm
                                  unless --yes is given.
          config [--schedule <off|1|6|12|24>] [--after-exit <on|off>]
                                  Show or change the automatic backups: every N hours
                                  (default daily), and after a game is closed (default on).
          run [--once]            Stay connected: heartbeat, scans, web app commands,
                                  and the automatic backups.
          forget                  Delete this computer's token here (unpair it on the web too).

        Options (before or after the command):
                 --data-dir <dir>   (default: %LOCALAPPDATA%\GameTracker Agent)
                 --ludusavi <exe>   (default: ludusavi.exe next to gt-agent)
                 --ludusavi-unpinned  run a Ludusavi build that is not the pinned one
                                      (development only)
        """;

    public static async Task<int> MainAsync(string[] args)
    {
        if (args.Any(a => a is "-h" or "--help") || args.FirstOrDefault() == "help")
        {
            Console.WriteLine(Usage);
            return 0;
        }
        // Options may come before or after the command: the command is the first word that
        // is not an option, and the words after it are its arguments.
        var options = Options.Parse(args);
        if (options?.Command is null)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        try
        {
            return await RunAsync(options.Command, options, cts.Token).ConfigureAwait(false);
        }
        catch (TokenRejectedException e)
        {
            Console.Error.WriteLine($"Not paired: {e.Message}");
            return 3;
        }
        catch (Exception e) when (e is ApiException or LudusaviException or ArgumentException or IOException
                                       or InvalidDataException or UnknownGameException or HttpRequestException or InvalidOperationException
                                       or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or System.Security.Cryptography.CryptographicException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
        catch (OperationCanceledException)
        {
            return 1;
        }
    }

    private static async Task<int> RunAsync(string command, Options o, CancellationToken ct)
    {
        var files = new AgentFiles(o.Get("data-dir") ?? AgentFiles.DefaultRoot());
        // Everything but `status` (a read) changes the shared files, so it runs only while no
        // other agent (the window, another gt-agent) holds them.
        // `config` with no option only reads.
        var reads = command is "status" or "links" || (command == "config" && o.Get("schedule") is null && o.Get("after-exit") is null);
        using var held = reads ? null : AgentLock.TryAcquire(files);
        if (!reads && held is null) throw new IOException(AgentLock.InUse);
        var tokens = AgentHost.TokenStore(files);
        using var http = AgentHttp.Create();
        var settings = files.LoadSettings();

        switch (command)
        {
            case "pair":
            {
                var server = ServerAddress.Parse(o.Get("server") ?? settings.Server);
                var user = o.Get("user") ?? throw new ArgumentException("--user is required.");
                var name = o.Get("name") ?? Environment.MachineName;
                // For CI and automation. Cleared at once, so no child process (Ludusavi) and no
                // later step of this process inherits it.
                var password = Environment.GetEnvironmentVariable("GT_AGENT_PASSWORD");
                Environment.SetEnvironmentVariable("GT_AGENT_PASSWORD", null);
                password ??= ReadPassword();
                var paired = await AgentSetup.PairAsync(files, tokens, http, server, user, password, name, ct).ConfigureAwait(false);
                Console.WriteLine($"Paired as \"{paired.AgentName}\" with {server}.");
                return 0;
            }
            case "add-folder":
            {
                var folder = AgentSetup.AddGameFolder(files, o.Positional(0) ?? throw new ArgumentException("Name a folder."));
                Console.WriteLine($"Added {folder}. Run `scan` to find its games.");
                return 0;
            }
            case "add-custom":
            {
                var game = AgentSetup.AddCustomGame(files,
                    o.Positional(0) ?? throw new ArgumentException("Name the game."),
                    o.Positional(1) ?? throw new ArgumentException("Name its save folder."));
                Console.WriteLine($"Added custom game \"{game.Name}\" (key custom:{game.Name}).");
                return 0;
            }
            case "config":
            {
                if (o.Get("schedule") is { } schedule) AgentSetup.SetSchedule(files, GameTracker.Agent.Automation.BackupSchedule.Parse(schedule));
                if (o.Get("after-exit") is { } afterExit)
                {
                    AgentSetup.SetAfterExit(files, GameTracker.Agent.Automation.BackupSchedule.ParseOnOff(afterExit, "--after-exit"));
                }
                var now = files.LoadSettings();
                Console.WriteLine($"Scheduled backups: {StatusText.Schedule(now.ScheduleHours)}");
                Console.WriteLine($"Back up after a game is closed: {(now.AfterExitEnabled ? "On" : "Off")}");
                return 0;
            }
            case "links":
            {
                var state = files.LoadState();
                var unmatched = state.UnmatchedSaves ?? [];
                Console.WriteLine(unmatched.Count == 0
                    ? "The last scan found no saves that are not matched to a game."
                    : "Saves found but not matched to a game (link one with `link <game-key> \"<title>\"`):");
                foreach (var u in unmatched.Where(u => u is not null))
                {
                    Console.WriteLine($"  {u.Title,-50} {AgentService.FormatBytes(u.Bytes)}");
                }
                var links = (settings.GameLinks ?? []).Where(l => l is not null).ToList();
                if (links.Count > 0) Console.WriteLine("Linked by you:");
                foreach (var l in links)
                {
                    var name = state.Games.GetValueOrDefault(l.GameKey ?? "")?.Name ?? "(not installed now)";
                    Console.WriteLine($"  {l.GameKey,-40} {name,-40} -> {l.Title}");
                }
                return 0;
            }
            case "link":
            {
                var link = AgentSetup.LinkGame(files,
                    o.Positional(0) ?? throw new ArgumentException("Name the game's key (`status` lists them)."),
                    o.Positional(1) ?? throw new ArgumentException("Name the saves' title (`links` lists them)."));
                Console.WriteLine($"Linked {link.GameKey} to \"{link.Title}\". Run `scan` to apply it.");
                // A title another game took by its name moves to this one: say so, never silently.
                var from = files.LoadState().Games
                    .Where(g => g.Key != link.GameKey && g.Value.LudusaviTitle == link.Title)
                    .Select(g => g.Value.Name ?? g.Key)
                    .FirstOrDefault();
                if (from is not null) Console.WriteLine($"{from} matched these saves by its name; after the scan it has none.");
                return 0;
            }
            case "unlink":
            {
                var key = o.Positional(0) ?? throw new ArgumentException("Name the game's key.");
                Console.WriteLine(AgentSetup.UnlinkGame(files, key)
                    ? $"Unlinked {key}. Run `scan` to apply it."
                    : $"{key} has no link.");
                return 0;
            }
            case "forget":
                tokens.Delete();
                Console.WriteLine("The token was deleted from this computer. Unpair it on the web app's Computers page as well.");
                return 0;
        }

        // What the window's Activity tab shows goes to agent.log as well, for both hosts.
        var toFile = command == "status" ? null : AgentHost.FileLogSink(files);
        void Log(string line)
        {
            Console.WriteLine(line);
            toFile?.Invoke(line);
        }
        using var agent = AgentHost.Service(files, AgentHost.Ludusavi(files, http, o.Get("ludusavi"), o.Flag("ludusavi-unpinned"), Log), Log);
        var api = AgentHost.Api(http, settings, tokens);
        switch (command)
        {
            case "status":
            {
                var state = files.LoadState();
                Console.WriteLine($"Server:   {settings.Server ?? "(not paired)"}");
                Console.WriteLine($"Computer: {settings.ComputerName ?? "-"}   Paired: {(api is null ? "no" : "yes")}");
                if (api is not null)
                {
                    var me = await api.MeAsync(ct).ConfigureAwait(false);
                    Console.WriteLine($"Account:  {me.Username}");
                }
                Console.WriteLine($"Agent:    {GameTracker.Agent.Updates.UpdateCheck.OwnVersion()}");
                // AG-6 part 2: a newer agent on the server is announced, never fetched.
                if (settings.Server is { Length: > 0 } server)
                {
                    var address = ServerAddress.Parse(server);
                    var update = await new GameTracker.Agent.Updates.UpdateCheck(http, GameTracker.Agent.Updates.UpdateCheck.OwnVersion())
                        .CheckIfDueAsync(address, ct, force: true).ConfigureAwait(false);
                    if (StatusText.UpdateAvailable(update) is { } notice)
                    {
                        Console.WriteLine(notice);
                        Console.WriteLine($"          {GameTracker.Agent.Updates.UpdateCheck.InstallerUri(address, update)}");
                    }
                }
                Console.WriteLine($"Last scan: {state.LastScanAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "never"}");
                if (state.LastScanError is not null) Console.WriteLine($"Saves were not checked: {state.LastScanError}");
                foreach (var p in state.LastScanProblems) Console.WriteLine($"Problem: {p}");
                foreach (var (key, g) in state.Games.OrderBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase))
                {
                    // The state in the window's words (StatusText): one source for both hosts.
                    var status = StatusText.Status(AgentService.StatusOf(g));
                    var saves = g.HasSaves ? AgentService.FormatBytes(g.SaveBytes) : "-";
                    var last = g.LastBackupAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "-";
                    Console.WriteLine($"  {key,-40} {g.Name,-40} {status,-16} {saves,-10} {last}{(g.LastError is null ? "" : "  " + g.LastError)}");
                }
                return 0;
            }
            case "scan":
                await agent.ScanAsync(api, ct).ConfigureAwait(false);
                return 0;
            case "backup":
            {
                var key = o.Positional(0) ?? throw new ArgumentException("Name the game's key.");
                var report = await agent.BackupAsync(Require(api), key, SaveTriggers.Manual, ct).ConfigureAwait(false);
                Console.WriteLine(report.Outcome switch
                {
                    BackupOutcome.Uploaded => $"Uploaded backup {report.Backup!.Id} ({report.Backup.SizeBytes} bytes, sha256 {report.Backup.Sha256}).",
                    BackupOutcome.Unchanged => "Unchanged since the last backup; nothing uploaded.",
                    _ => "No save files were found for this game.",
                });
                return report.Outcome == BackupOutcome.NoSaves ? 1 : 0;
            }
            case "restore":
            {
                var paired = Require(api);
                var text = o.Positional(0) ?? throw new ArgumentException("Name the backup's id (the web app's Computers page lists them).");
                if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var backupId) || backupId <= 0)
                {
                    throw new ArgumentException("A backup id is a positive number.");
                }
                var backup = (await paired.ListBackupsAsync(null, ct).ConfigureAwait(false)).FirstOrDefault(b => b.Id == backupId)
                    ?? throw new ArgumentException($"There is no backup {backupId} on the server.");
                var name = files.LoadState().Games.GetValueOrDefault(backup.GameKey)?.Name ?? backup.GameName;
                Console.WriteLine(StatusText.RestoreConfirmation(name, backup));
                if (!o.Flag("yes"))
                {
                    if (Console.IsInputRedirected) throw new ArgumentException("Add --yes to restore without a question.");
                    Console.Write("Type yes to restore: ");
                    if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("Nothing was restored.");
                        return 1;
                    }
                }
                try
                {
                    var report = await agent.RestoreAsync(paired, backupId, backup.GameKey, null, ct).ConfigureAwait(false);
                    Console.WriteLine(StatusText.RestoreDone(report));
                    return 0;
                }
                catch (GameTracker.Agent.Restore.RestoreFailedException e)
                {
                    Console.Error.WriteLine($"{e.Message} ({e.ErrorCode})");
                    return 1;
                }
            }
            case "run":
            {
                var paired = Require(api);
                if (o.Flag("once"))
                {
                    var beat = await agent.HeartbeatAsync(paired, ct).ConfigureAwait(false);
                    foreach (var c in beat.Commands) await agent.ExecuteAsync(paired, c, ct).ConfigureAwait(false);
                    Console.WriteLine($"Heartbeat OK; {beat.Commands.Count} command(s).");
                    return 0;
                }
                await agent.RunAsync(paired, ct).ConfigureAwait(false);
                return agent.Connection == ConnectionState.TokenRevoked ? 3 : 0;
            }
            default:
                Console.Error.WriteLine($"Unknown command '{command}'.\n\n{Usage}");
                return 2;
        }
    }

    private static AgentApi Require(AgentApi? api) =>
        api ?? throw new TokenRejectedException("This computer is not paired yet. Run `gt-agent pair` first.");

    private static string ReadPassword()
    {
        if (Console.IsInputRedirected) throw new ArgumentException("Set GT_AGENT_PASSWORD, or run this in a terminal.");
        Console.Write("Password: ");
        var chars = new List<char>();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (chars.Count > 0) chars.RemoveAt(chars.Count - 1); continue; }
            chars.Add(key.KeyChar);
        }
        Console.WriteLine();
        return new string(chars.ToArray());
    }
}

internal sealed class Options
{
    private readonly Dictionary<string, string?> _named = new(StringComparer.Ordinal);
    private readonly List<string> _positional = [];
    private static readonly HashSet<string> Flags = ["once", "ludusavi-unpinned", "yes"];
    private static readonly HashSet<string> Valued = ["server", "user", "name", "data-dir", "ludusavi", "schedule", "after-exit"];

    public static Options? Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--")
            {
                var rest = args.Skip(i + 1).ToList();
                if (o.Command is null && rest.Count > 0) { o.Command = rest[0]; rest.RemoveAt(0); }
                o._positional.AddRange(rest);
                break;
            }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var name = a[2..];
                if (Flags.Contains(name)) { o._named[name] = null; continue; }
                if (!Valued.Contains(name) || i + 1 >= args.Length) return null;
                o._named[name] = args[++i];
                continue;
            }
            if (o.Command is null) o.Command = a;
            else o._positional.Add(a);
        }
        return o;
    }

    public string? Command { get; private set; }

    public string? Get(string name) => _named.TryGetValue(name, out var v) ? v : null;
    public bool Flag(string name) => _named.ContainsKey(name);
    public string? Positional(int i) => i < _positional.Count ? _positional[i] : null;
}
