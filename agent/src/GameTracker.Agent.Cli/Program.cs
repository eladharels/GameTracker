using System.Globalization;
using GameTracker.Agent;
using GameTracker.Agent.Api;
using GameTracker.Agent.Games;
using GameTracker.Agent.Ludusavi;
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
          backup <game-key>       Back up one game now (keys are listed by `status`).
          run [--once]            Stay connected: heartbeat, scans, web app commands.
          forget                  Delete this computer's token here (unpair it on the web too).

        Options: --data-dir <dir>   (default: %APPDATA%\GameTracker Agent)
                 --ludusavi <exe>   (default: ludusavi.exe next to gt-agent)
                 --ludusavi-unpinned  run a Ludusavi build that is not the pinned one
                                      (development only)
        """;

    public static async Task<int> MainAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }
        var options = Options.Parse(args.Skip(1).ToArray());
        if (options is null)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        try
        {
            return await RunAsync(args[0], options, cts.Token).ConfigureAwait(false);
        }
        catch (TokenRejectedException e)
        {
            Console.Error.WriteLine($"Not paired: {e.Message}");
            return 3;
        }
        catch (Exception e) when (e is ApiException or LudusaviException or ArgumentException or IOException
                                       or InvalidDataException or UnknownGameException or HttpRequestException or InvalidOperationException)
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
        var tokens = TokenStore(files);
        using var http = AgentHttp.Create();
        var settings = files.LoadSettings();

        switch (command)
        {
            case "pair":
            {
                var server = ServerAddress.Parse(o.Get("server") ?? settings.Server);
                var user = o.Get("user") ?? throw new ArgumentException("--user is required.");
                var name = o.Get("name") ?? Environment.MachineName;
                var password = Environment.GetEnvironmentVariable("GT_AGENT_PASSWORD") ?? ReadPassword();
                var paired = await Pairing.PairAsync(http, server, user, password, name, ct).ConfigureAwait(false);
                tokens.Save(paired.Token);
                settings.Server = server.ToString();
                settings.ComputerName = paired.AgentName;
                settings.AgentId = paired.AgentId;
                settings.Username = user.Trim().ToLowerInvariant();
                files.SaveSettings(settings);
                Console.WriteLine($"Paired as \"{paired.AgentName}\" with {server}.");
                return 0;
            }
            case "add-folder":
            {
                var folder = Path.GetFullPath(o.Positional(0) ?? throw new ArgumentException("Name a folder."));
                if (!Directory.Exists(folder)) throw new ArgumentException($"{folder} does not exist.");
                if (!settings.GameFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)) settings.GameFolders.Add(folder);
                files.SaveSettings(settings);
                Console.WriteLine($"Added {folder}. Run `scan` to find its games.");
                return 0;
            }
            case "add-custom":
            {
                var name = o.Positional(0) ?? throw new ArgumentException("Name the game.");
                var folder = Path.GetFullPath(o.Positional(1) ?? throw new ArgumentException("Name its save folder."));
                if (InstalledGame.Create(GameSources.Custom, name, name) is null) throw new ArgumentException("That name cannot be used.");
                if (!Directory.Exists(folder)) throw new ArgumentException($"{folder} does not exist.");
                settings.CustomGames.RemoveAll(c => string.Equals(c.Name, name.Trim(), StringComparison.Ordinal));
                settings.CustomGames.Add(new CustomGame(name.Trim(), folder));
                files.SaveSettings(settings);
                Console.WriteLine($"Added custom game \"{name.Trim()}\" (key custom:{name.Trim()}).");
                return 0;
            }
            case "forget":
                tokens.Delete();
                Console.WriteLine("The token was deleted from this computer. Unpair it on the web app's Computers page as well.");
                return 0;
        }

        using var agent = new AgentService(files, Ludusavi(o), Registry(), EpicManifests(), Console.WriteLine);
        var api = Api(http, settings, tokens);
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
                Console.WriteLine($"Last scan: {state.LastScanAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "never"}");
                foreach (var (key, g) in state.Games.OrderBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var saves = g.HasSaves ? AgentService.FormatBytes(g.SaveBytes) : "no saves found";
                    var last = g.LastBackupAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "never backed up";
                    Console.WriteLine($"  {key,-40} {g.Name,-40} {saves,-14} {last}{(g.LastError is null ? "" : "  FAILED: " + g.LastError)}");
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

    private static AgentApi? Api(HttpClient http, AgentSettings settings, ITokenStore tokens)
    {
        var token = tokens.Load();
        if (token is null || settings.Server is null) return null;
        return new AgentApi(http, ServerAddress.Parse(settings.Server), token);
    }

    private static ITokenStore TokenStore(AgentFiles files)
    {
        if (OperatingSystem.IsWindows()) return new DpapiTokenStore(files.TokenPath);
        return new OwnerOnlyFileTokenStore(files.TokenPath);
    }

    private static WindowsRegistryReader? Registry() => OperatingSystem.IsWindows() ? new WindowsRegistryReader() : null;

    private static string? EpicManifests()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
    }

    private static LudusaviRunner Ludusavi(Options o)
    {
        var exe = o.Get("ludusavi") ?? Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ludusavi.exe" : "ludusavi");
        string? pin = null;
        if (!o.Flag("ludusavi-unpinned"))
        {
            var embedded = LudusaviPin.Embedded;
            pin = embedded.HasExeHash
                ? embedded.ExeSha256
                : throw new LudusaviException("This build has no pinned Ludusavi hash; use --ludusavi-unpinned for development.");
        }
        return new LudusaviRunner(exe, Path.Combine(new AgentFiles(o.Get("data-dir") ?? AgentFiles.DefaultRoot()).LudusaviConfigDir), pin);
    }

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
    private static readonly HashSet<string> Flags = ["once", "ludusavi-unpinned"];
    private static readonly HashSet<string> Valued = ["server", "user", "name", "data-dir", "ludusavi"];

    public static Options? Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--") { o._positional.AddRange(args.Skip(i + 1)); break; }
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var name = a[2..];
                if (Flags.Contains(name)) { o._named[name] = null; continue; }
                if (!Valued.Contains(name) || i + 1 >= args.Length) return null;
                o._named[name] = args[++i];
                continue;
            }
            o._positional.Add(a);
        }
        return o;
    }

    public string? Get(string name) => _named.TryGetValue(name, out var v) ? v : null;
    public bool Flag(string name) => _named.ContainsKey(name);
    public string? Positional(int i) => i < _positional.Count ? _positional[i] : null;
}
