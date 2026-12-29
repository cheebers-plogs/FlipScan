using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FlipScan.Windows;

namespace FlipScan;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;

    private const string CommandName = "/pflip";
    private const string AliasName = "/flipscan";

    public Configuration Configuration { get; init; }
    public readonly WindowSystem WindowSystem = new("FlipScan");
    public FlipScanner Scanner { get; init; }

    private readonly UniversalisClient _client;
    private MainWindow MainWindow { get; init; }
    private ConfigWindow ConfigWindow { get; init; }

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        _client = new UniversalisClient(Log);
        Scanner = new FlipScanner(this, _client);

        MainWindow = new MainWindow(this);
        ConfigWindow = new ConfigWindow(this);
        WindowSystem.AddWindow(MainWindow);
        WindowSystem.AddWindow(ConfigWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage =
                "Toggle the flip window. Subcommands: scan, stop, refresh, tax <pct>, detail <item>."
        });
        CommandManager.AddHandler(AliasName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Alias for /pflip."
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;

        Log.Information($"=== FlipScan loaded ({Scanner.PoolCount:N0} cached items) ===");
    }

    public void Dispose()
    {
        Scanner.Cancel();
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        WindowSystem.RemoveAllWindows();
        CommandManager.RemoveHandler(CommandName);
        CommandManager.RemoveHandler(AliasName);
        _client.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        var trimmed = args.Trim();
        var space = trimmed.IndexOf(' ');
        var sub = (space < 0 ? trimmed : trimmed[..space]).ToLowerInvariant();
        var rest = space < 0 ? "" : trimmed[(space + 1)..].Trim();

        switch (sub)
        {
            case "":
                MainWindow.Toggle();
                break;
            case "scan":
                _ = Task.Run(() => Scanner.RunScanAsync(true));
                break;
            case "stop":
                Scanner.Cancel();
                break;
            case "refresh":
                ChatGui.Print("[FlipScan] Refreshing the marketable item pool...");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var pool = await Scanner.ForceRefreshPoolAsync();
                        ChatGui.Print($"[FlipScan] Pool refreshed: {pool.Count:N0} items.");
                    }
                    catch (Exception ex)
                    {
                        ChatGui.Print($"[FlipScan] Pool refresh failed: {ex.Message}");
                    }
                });
                break;
            case "tax":
                if (double.TryParse(rest, out var tax))
                {
                    Configuration.TaxPercent = tax;
                    Configuration.Save();
                    ChatGui.Print($"[FlipScan] Tax set to {tax}%.");
                }
                else
                {
                    ChatGui.Print("[FlipScan] Usage: /pflip tax <percent>, e.g. /pflip tax 5");
                }
                break;
            case "detail":
                if (rest.Length == 0)
                {
                    ChatGui.Print("[FlipScan] Usage: /pflip detail <item name or id>");
                }
                else
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            foreach (var line in await Scanner.DetailAsync(rest))
                                ChatGui.Print(line);
                        }
                        catch (Exception ex)
                        {
                            ChatGui.Print($"[FlipScan] Detail lookup failed: {ex.Message}");
                        }
                    });
                }
                break;
            default:
                ChatGui.Print("[FlipScan] Commands: /pflip (window), /pflip scan, /pflip stop," +
                              " /pflip refresh, /pflip tax <pct>, /pflip detail <item>.");
                break;
        }
    }

    public void ToggleMainUi() => MainWindow.Toggle();
    public void ToggleConfigUi() => ConfigWindow.Toggle();

    // ------------------------------------------------------------- world helpers

    /// <summary>Name of the logged-in character's home world, or "" if unknown.</summary>
    public static string GetHomeWorldName()
    {
        try
        {
            var hw = PlayerState?.HomeWorld;
            if (hw.HasValue && hw.Value.IsValid)
                return hw.Value.Value.Name.ToString();
        }
        catch
        {
            // not logged in / character data not available yet
        }
        return "";
    }

    /// <summary>All world names from the game's world sheet, for the sell-world dropdown.</summary>
    public static string[] GetAllWorldNames()
    {
        try
        {
            var sheet = DataManager.GetExcelSheet<Lumina.Excel.Sheets.World>();
            return sheet.Select(w => w.Name.ToString())
                .Where(n => n.Length > 0)
                .Distinct()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>If no sell world is set yet, default it to the character's home world.</summary>
    public static void EnsureSellWorldResolved(Configuration cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.SellWorld)) return;
        var home = GetHomeWorldName();
        if (home.Length == 0) return;
        cfg.SellWorld = home;
        cfg.Save();
    }
}