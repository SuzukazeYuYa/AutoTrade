using System;
using System.Diagnostics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace AutoTrade;

public sealed class Plugin : IDalamudPlugin
{
    private const string PrimaryCommand = "/autotrade";

    private readonly Configuration _config;
    private readonly TradeRunner _runner;
    private readonly MainWindow _window;
    private readonly WindowSystem _windows = new("AutoTrade");
    private readonly IDalamudPluginInterface _plugin;
    private readonly IFramework _framework;
    private readonly ICommandManager _commands;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private long _lastTick;

    public Plugin(
        ICommandManager commands,
        ICondition condition,
        ITargetManager targets,
        IGameGui gameGui,
        IChatGui chat,
        IFramework framework,
        IPluginLog log,
        IClientState clientState,
        IObjectTable objects,
        IDataManager data,
        ITextureProvider texture,
        IDalamudPluginInterface pluginInterface)
    {
        Svc.Initialize(commands, condition, targets, gameGui, chat, framework, log, clientState, objects, data, texture, pluginInterface);

        _commands = commands;
        _framework = framework;
        _plugin = pluginInterface;

        _config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        _config.Initialize(pluginInterface);

        TradeApi.LoadLocalizedText();
        NativeInput.Initialize();

        _runner = new TradeRunner(_config);
        _window = new MainWindow(_config, _runner);
        _windows.AddWindow(_window);

        _plugin.UiBuilder.Draw += _windows.Draw;
        _plugin.UiBuilder.OpenMainUi += OpenWindow;
        _plugin.UiBuilder.OpenConfigUi += OpenWindow;
        _framework.Update += OnFrameworkUpdate;

        _commands.AddHandler(PrimaryCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开自动交易窗口；/autotrade start | stop | dump",
        });

        log.Information("[AutoTrade] loaded");
    }

    public string Name => "自动交易";

    public void Dispose()
    {
        _runner.Stop("插件已卸载。");

        _framework.Update -= OnFrameworkUpdate;
        _plugin.UiBuilder.Draw -= _windows.Draw;
        _plugin.UiBuilder.OpenMainUi -= OpenWindow;
        _plugin.UiBuilder.OpenConfigUi -= OpenWindow;

        _commands.RemoveHandler(PrimaryCommand);
        _windows.RemoveAllWindows();
    }

    private void OpenWindow() => _window.IsOpen = true;

    private void OnCommand(string command, string arguments)
    {
        switch (arguments.Trim().ToLowerInvariant())
        {
            case "":
                _window.IsOpen = !_window.IsOpen;
                break;
            case "start":
                _runner.Start();
                _window.IsOpen = true;
                break;
            case "stop":
                _runner.Stop();
                break;
            case "dump":
                var report = TradeApi.DescribeTrade();
                Svc.Log.Information(report);
                Svc.Chat.Print("[自动交易] 交易窗口结构已写入日志（/xllog 查看）。");
                break;
            default:
                Svc.Chat.Print("[自动交易] 用法：/autotrade | start | stop | dump");
                break;
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var now = _clock.ElapsedMilliseconds;
        var delta = (now - _lastTick) / 1000f;
        _lastTick = now;

        // 首帧或长时间卡顿时不要给出离谱的 delta，否则等待会被一次性跳过
        _runner.Tick(Math.Clamp(delta, 0f, 0.5f));
    }
}