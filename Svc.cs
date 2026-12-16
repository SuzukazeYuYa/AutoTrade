using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace AutoTrade;

/// <summary>
/// 集中持有 Dalamud 服务，避免各处重复注入。
/// 只在 Plugin 构造函数里初始化一次。
/// </summary>
internal static class Svc
{
    public static ICommandManager Commands = null!;
    public static ICondition Condition = null!;
    public static ITargetManager Targets = null!;
    public static IGameGui GameGui = null!;
    public static IChatGui Chat = null!;
    public static IFramework Framework = null!;
    public static IPluginLog Log = null!;
    public static IClientState ClientState = null!;
    public static IObjectTable Objects = null!;
    public static IDataManager Data = null!;
    public static ITextureProvider Texture = null!;
    public static IDalamudPluginInterface Plugin = null!;

    public static void Initialize(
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
        IDalamudPluginInterface plugin)
    {
        Commands = commands;
        Condition = condition;
        Targets = targets;
        GameGui = gameGui;
        Chat = chat;
        Framework = framework;
        Log = log;
        ClientState = clientState;
        Objects = objects;
        Data = data;
        Texture = texture;
        Plugin = plugin;
    }
}