using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons;
using RoadtoMagicCard.Automation;
using RoadtoMagicCard.Windows;

namespace RoadtoMagicCard;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IObjectTable Objects { get; private set; } = null!;
    [PluginService] internal static ITargetManager Targets { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IDutyState DutyState { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/roadtomagiccard";
    private const string ShortCommandName = "/rtmc";

    private readonly WindowSystem windowSystem = new("RoadtoMagicCard");
    private readonly MainWindow mainWindow;

    internal Configuration Configuration { get; }
    internal CardCatalog Catalog { get; }
    internal Runner Runner { get; }
    internal Tasks Tasks { get; }
    internal StatusExporter Status { get; }

    public Plugin()
    {
        ECommonsMain.Init(PluginInterface, this);
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        // 以前の既定値（標準 = Default）は攻撃しないため、AutoDuty のプリセットに移行する
        if (Configuration.DutyRebornPreset == "Default")
        {
            Configuration.DutyRebornPreset = "AutoDuty";
            Configuration.Save();
        }

        Catalog = new CardCatalog();
        Runner = new Runner();
        Tasks = new Tasks(Configuration, Catalog, Runner);
        Status = new StatusExporter(Configuration, Catalog, Runner);

        mainWindow = new MainWindow(this);
        windowSystem.AddWindow(mainWindow);

        const string help = "ウィンドウを開閉します。start: 自動化を開始 / stop: 停止 / status: 進捗を status.*.json に書き出し";
        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand) { HelpMessage = help });
        CommandManager.AddHandler(ShortCommandName, new CommandInfo(OnCommand) { HelpMessage = help });

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi += mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += mainWindow.Toggle;
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= mainWindow.Toggle;
        windowSystem.RemoveAllWindows();
        CommandManager.RemoveHandler(CommandName);
        CommandManager.RemoveHandler(ShortCommandName);
        Status.Dispose();
        Runner.Dispose();
        ECommonsMain.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "start":
                Runner.Start("すべて", Tasks.All());
                break;
            case "stop":
                Runner.Stop("停止しました。");
                break;
            case "status":
                Chat.Print(Status.Write()
                    ? $"[RTMC] 進捗を書き出しました: {Status.FilePath}"
                    : "[RTMC] 進捗の書き出しに失敗しました（ログイン中か確認してください）。");
                break;
            default:
                mainWindow.Toggle();
                break;
        }
    }
}
