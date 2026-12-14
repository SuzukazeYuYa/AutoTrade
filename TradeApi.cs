using System;
using System.Linq;
using System.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace AutoTrade;

/// <summary>
/// 交易相关的游戏交互封装：交易窗口按钮、数量窗口、确认框、金币与物品放入。
/// 所有调用都必须在 Framework 线程执行。
/// </summary>
internal static unsafe class TradeApi
{
    private const int MaxTradeItemSlots = 5;

    /// <summary>交易窗口「提出条件」按钮的 Addon 行号，与客户端语言无关。</summary>
    private const uint OfferButtonRow = 203;

    /// <summary>交易确认提示「以该条件进行交易吗？」。</summary>
    private const uint ConfirmPromptRow = 102223;

    private static readonly string[] InventoryWindowNames = ["Inventory", "InventoryLarge", "InventoryExpansion"];

    private static readonly string[] ContextMenuTradeLabels = ["交易", "Trade", "トレード", "Échanger", "Handeln"];

    /// <summary>「提出条件」可能的写法，找不到精确匹配时按这些关键字找。</summary>
    private static readonly string[] OfferButtonHints = ["提出条件", "提出條件", "条件提示", "條件提示", "Confirm", "Trade"];

    /// <summary>「中止交易」类按钮的关键字，结构化挑选时排除它们。</summary>
    private static readonly string[] CancelButtonHints = ["中止", "取消", "Cancel", "やめる"];

    private static string _offerButtonText = "提出条件";
    private static string _confirmPromptText = "以该条件进行交易吗？";

    internal static void LoadLocalizedText()
    {
        var sheet = Svc.Data.GetExcelSheet<Addon>();
        if (sheet == null) return;

        _offerButtonText = Text(sheet, OfferButtonRow, _offerButtonText);
        _confirmPromptText = Text(sheet, ConfirmPromptRow, _confirmPromptText);
    }

    private static string Text(ExcelSheet<Addon> sheet, uint row, string fallback)
    {
        var text = sheet.GetRowOrDefault(row)?.Text.ToString();
        return string.IsNullOrWhiteSpace(text) ? fallback : text;
    }

    internal static AtkUnitBase* GetAddon(string name, int index = 1)
        => (AtkUnitBase*)Svc.GameGui.GetAddonByName(name, index).Address;

    /// <summary>
    /// 可见且已 OnSetup 的窗口即可操作。
    /// 不用 IsFullyLoaded 做闸门：交易窗口的文字是 OnSetup 之后填的，等它会把整个接受流程卡死在这里。
    /// </summary>
    internal static bool IsReady(AtkUnitBase* addon) => addon != null && addon->IsVisible && addon->IsReady;

    internal static AtkUnitBase* VisibleTrade
    {
        get
        {
            var addon = GetAddon("Trade");
            return IsReady(addon) ? addon : null;
        }
    }

    internal static nint VisibleTradeAddress => (nint)VisibleTrade;

    internal static bool IsTradeOpen => LocalState is >= 2 and <= 6;

    internal static int LocalState
    {
        get
        {
            var manager = InventoryManager.Instance();
            return manager == null ? 1 : (int)manager->TradeLocalState;
        }
    }

    internal static int RemoteState
    {
        get
        {
            var manager = InventoryManager.Instance();
            return manager == null ? 1 : (int)manager->TradeRemoteState;
        }
    }

    internal static uint Gil
    {
        get
        {
            var manager = InventoryManager.Instance();
            return manager == null ? 0u : manager->GetGil();
        }
    }

    internal static void Request(uint entityId)
        => InventoryManager.Instance()->SendTradeRequest(entityId);

    /// <summary>
    /// 本方交易栏里已经填进去的金币（第 6 格固定是金币）。用来确认 SetTradeGilAmount 真的生效了，
    /// 省掉原来「写完盲等 0.4 秒」的开销。
    /// </summary>
    internal static uint TradeGilInWindow
    {
        get
        {
            var manager = InventoryManager.Instance();
            if (manager == null) return 0;

            var items = manager->TradeItemsLocal;
            if (items.Length <= 5) return 0;

            var gil = items[5].Quantity;
            return gil <= 0 ? 0u : (uint)gil;
        }
    }

    internal static bool SetGil(uint amount)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return false;
        manager->SetTradeGilAmount(amount);
        return true;
    }

    internal static void RefuseTrade() => InventoryManager.Instance()->RefuseTrade();

    // ───────────────────────── 点击 ─────────────────────────

    /// <summary>点「提出条件」的三种办法，按可靠性从轻到重依次尝试。</summary>
    internal const int ClickMethodCount = 3;

    internal static string ClickMethodName(int method) => method switch
    {
        0 => "事件监听者",
        1 => "交易窗口",
        2 => "鼠标点击",
        _ => "未知",
    };

    internal static bool ClickOffer(int method) => ClickTradedButton(_offerButtonText, method);

    /// <summary>
    /// 点「中止交易」把卡死的交易窗口收掉。双方同时提交条件时会互相等成死锁，
    /// 这时候只能中止、重新开一次交易，没有第二条路。
    /// </summary>
    internal static bool CancelOpenTrade()
    {
        var addon = VisibleTrade;
        if (addon != null)
        {
            var button = FindCancelButton(addon);
            if (button != null && ClickButton(addon, button)) return true;
        }

        RefuseTrade();
        return false;
    }

    private static AtkComponentButton* FindCancelButton(AtkUnitBase* addon)
    {
        if (addon == null || addon->UldManager.NodeList == null) return null;

        for (var i = 0; i < addon->UldManager.NodeListCount; i++)
        {
            var node = addon->UldManager.NodeList[i];
            if (node == null || (int)node->Type < 1000) continue;

            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.Button) continue;

            var button = (AtkComponentButton*)component;
            if (!button->IsEnabled || !button->OwnerNode->IsVisible()) continue;
            if (IsCancelButton(ButtonLabel(button))) return button;
        }

        return null;
    }

    /// <summary>本方已提交条件（LockedIn 及以后）说明点击生效了。</summary>
    internal static bool LocalLockedIn => LocalState >= 4;

    private static bool ClickTradedButton(string text, int method)
    {
        var addon = VisibleTrade;
        if (addon == null) return false;

        var button = FindTradeButton(addon, text);
        if (button == null) return false;

        if (method == 2) return NativeInput.MoveAndClick(ButtonCenterX(addon, button), ButtonCenterY(addon, button));

        if (method == 0) return ClickButton(addon, button);

        // 直接派发给交易窗口本身
        var evt = PickClickEvent(button);
        if (evt == null) return false;

        var click = *evt;
        AtkEventData data = default;
        addon->ReceiveEvent(click.State.EventType, (int)click.Param, &click, &data);
        return true;
    }

    private static float ButtonCenterX(AtkUnitBase* addon, AtkComponentButton* button)
        => button->OwnerNode->ScreenX + button->OwnerNode->Width * 0.5f * button->OwnerNode->ScaleX;

    private static float ButtonCenterY(AtkUnitBase* addon, AtkComponentButton* button)
        => button->OwnerNode->ScreenY + button->OwnerNode->Height * 0.5f * button->OwnerNode->ScaleY;

    /// <summary>
    /// 按文字找「提出条件」按钮。找不到精确匹配时退化为结构化挑选：
    /// 交易窗口里排除「中止交易」后剩下的那个按钮。
    /// </summary>
    private static AtkComponentButton* FindTradeButton(AtkUnitBase* addon, string text)
    {
        if (addon == null || addon->UldManager.NodeList == null) return null;

        AtkComponentButton* hinted = null;
        AtkComponentButton* other = null;
        var buttons = 0;

        for (var i = 0; i < addon->UldManager.NodeListCount; i++)
        {
            var node = addon->UldManager.NodeList[i];
            if (node == null || (int)node->Type < 1000) continue;

            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.Button) continue;

            var button = (AtkComponentButton*)component;
            if (!button->IsEnabled || !button->OwnerNode->IsVisible()) continue;
            if (PickClickEvent(button) == null) continue;

            buttons++;
            var label = ButtonLabel(button);
            if (MatchesOffer(label, text))
            {
                if (hinted == null) hinted = button;
                continue;
            }

            if (!IsCancelButton(label) && other == null) other = button;
        }

        if (hinted != null) return hinted;

        // 只有「提出条件」和「中止交易」两个按钮时，非中止的那个就是它
        return buttons == 2 ? other : null;
    }

    private static bool MatchesOffer(string label, string exact)
    {
        if (string.IsNullOrEmpty(label)) return false;
        if (label == exact) return true;
        if (OfferButtonHints.Any(hint => label.Contains(hint, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    private static bool IsCancelButton(string label)
        => !string.IsNullOrEmpty(label)
           && CancelButtonHints.Any(hint => label.Contains(hint, StringComparison.OrdinalIgnoreCase));

    internal static string ButtonLabel(AtkComponentButton* button)
    {
        if (button == null) return string.Empty;

        if (button->ButtonTextNode != null)
        {
            var text = button->ButtonTextNode->NodeText.AsReadOnlySeString().ExtractText();
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }

        // 有些按钮文字挂在子节点上
        if (button->UldManager.NodeList == null) return string.Empty;
        for (var i = 0; i < button->UldManager.NodeListCount; i++)
        {
            var node = button->UldManager.NodeList[i];
            if (node == null || node->Type != NodeType.Text) continue;
            var text = ((AtkTextNode*)node)->NodeText.AsReadOnlySeString().ExtractText();
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }

        return string.Empty;
    }

    /// <summary>取按钮上登记的第一个 ButtonClick 事件，不再要求全局唯一。</summary>
    private static AtkEvent* PickClickEvent(AtkComponentButton* button)
    {
        if (button == null || button->OwnerNode == null) return null;

        var current = button->OwnerNode->AtkEventManager.Event;
        AtkEvent* fallback = null;

        for (var i = 0; current != null && i < 32; i++, current = current->NextEvent)
        {
            if (current->State.EventType != AtkEventType.ButtonClick || current->Listener == null) continue;
            if ((current->State.StateFlags & AtkEventStateFlags.IsGlobalEvent) == 0) return current;
            if (fallback == null) fallback = current;
        }

        return fallback;
    }

    private static bool ClickButton(AtkUnitBase* addon, AtkComponentButton* button)
    {
        if (addon == null || button == null) return false;

        AtkEventData data = default;
        var evt = PickClickEvent(button);

        if (evt != null)
        {
            var click = *evt;
            click.Listener->ReceiveEvent(click.State.EventType, (int)click.Param, &click, &data);
            return true;
        }

        // 没登记事件时按「按钮点击，param=0」直接派发给窗口，两者都是各自的「确认」项
        AtkEvent synthetic = default;
        synthetic.Node = (AtkResNode*)button->OwnerNode;
        synthetic.Listener = (AtkEventListener*)addon;
        synthetic.Param = 0;
        synthetic.State.EventType = AtkEventType.ButtonClick;
        addon->ReceiveEvent(AtkEventType.ButtonClick, 0, &synthetic, &data);
        return true;
    }

    // ───────────────────────── 确认框 ─────────────────────────

    /// <summary>
    /// 交易确认框。交易窗口在场的 SelectYesno 就是「以该条件进行交易吗？」，不再死抠提示文本，
    /// 提示文本对得上或者本方已提交条件时都认。
    /// </summary>
    internal static AddonSelectYesno* TradeConfirmDialog
    {
        get
        {
            AddonSelectYesno* found = null;
            var count = 0;

            for (var i = 1; i <= 16; i++)
            {
                var addon = (AddonSelectYesno*)GetAddon("SelectYesno", i);
                if (addon == null || !addon->IsVisible) continue;
                count++;
                found = addon;
            }

            if (count != 1 || found == null) return null;

            var prompt = found->PromptText != null
                ? found->PromptText->NodeText.AsReadOnlySeString().ExtractText()
                : string.Empty;

            if (prompt == _confirmPromptText) return found;
            if (prompt.Contains("交易", StringComparison.Ordinal)) return found;
            if (prompt.Contains("Trade", StringComparison.OrdinalIgnoreCase)) return found;
            if (LocalLockedIn && VisibleTrade != null) return found;

            return null;
        }
    }

    internal static bool IsTradeConfirmOpen => TradeConfirmDialog != null;

    /// <summary>点确认框「是」的三种办法，从「点和人类似的路径」到「直接回调」依次尝试。</summary>
    internal const int DialogMethodCount = 3;

    internal static string DialogMethodName(int method) => method switch
    {
        0 => "是按钮事件",
        1 => "鼠标点是",
        2 => "窗口回调",
        _ => "未知",
    };

    internal static bool ClickDialogYes(int method)
    {
        var dialog = TradeConfirmDialog;
        if (dialog == null) return false;

        var addon = (AtkUnitBase*)dialog;

        switch (method)
        {
            case 0:
                return ClickButton(addon, dialog->YesButton);

            case 1:
            {
                var button = dialog->YesButton;
                if (button == null || button->OwnerNode == null) return false;

                var node = button->OwnerNode;
                return NativeInput.MoveAndClick(
                    node->ScreenX + node->Width * 0.5f * node->ScaleX,
                    node->ScreenY + node->Height * 0.5f * node->ScaleY);
            }

            case 2:
                // SelectYesno 的回调值 0 就是「是」
                return addon->FireCallbackInt(0);

            default:
                return false;
        }
    }

    /// <summary>确认框长什么样，点不动时写进日志。</summary>
    internal static string DescribeYesNo()
    {
        var sb = new StringBuilder();
        var count = 0;

        for (var i = 1; i <= 16; i++)
        {
            var dialog = (AddonSelectYesno*)GetAddon("SelectYesno", i);
            if (dialog == null || !dialog->IsVisible) continue;

            count++;
            var prompt = dialog->PromptText != null
                ? dialog->PromptText->NodeText.AsReadOnlySeString().ExtractText()
                : "(读不到)";

            sb.AppendLine($"[AutoTrade] SelectYesno#{i} 0x{((ulong)(nint)dialog):X} ready={dialog->IsReady} 提示「{prompt}」");

            var button = dialog->YesButton;
            if (button == null)
            {
                sb.AppendLine("[AutoTrade] 「是」按钮指针为空（ClientStructs 结构与客户端不一致）");
                continue;
            }

            var events = new StringBuilder();
            var current = button->OwnerNode->AtkEventManager.Event;
            for (var n = 0; current != null && n < 32; n++, current = current->NextEvent)
            {
                if (events.Length > 0) events.Append(" | ");
                events.Append($"{current->State.EventType} param={current->Param} listener=0x{((ulong)(nint)current->Listener):X}");
            }

            sb.AppendLine($"[AutoTrade] 「是」按钮 #{button->OwnerNode->NodeId} 可见={button->OwnerNode->IsVisible()} 可用={button->IsEnabled} 事件：[{(events.Length == 0 ? "无" : events.ToString())}]");
        }

        if (count == 0) sb.AppendLine("[AutoTrade] 当前没有可见的 SelectYesno");
        return sb.ToString();
    }

    // ───────────────────────── 数量 / 物品 ─────────────────────────

    internal static bool IsQuantityDialogOpen => IsReady(GetAddon("InputNumeric"));

    internal static bool ConfirmQuantity(int quantity)
    {
        var addon = GetAddon("InputNumeric");
        if (!IsReady(addon)) return false;

        var max = addon->AtkValuesCount > 3 ? (int)addon->AtkValues[3].UInt : quantity;
        addon->FireCallbackInt(Math.Min(quantity, Math.Max(1, max)));
        return true;
    }

    /// <summary>交易栏（本方）里某种物品的累计数量，用于校验是否真的放进去了。</summary>
    internal static int TradeItemQuantity(uint trueItemId)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return 0;

        var total = 0;
        for (var i = 0; i < MaxTradeItemSlots; i++)
        {
            var slot = manager->TradeItemsLocal[i];
            if (slot.ItemId == 0) continue;
            var hq = (slot.Flags & InventoryItem.ItemFlags.HighQuality) != 0;
            if (Inventory.TrueId(slot.ItemId, hq) == trueItemId) total += slot.Quantity;
        }

        return total;
    }

    internal static bool IsInventoryWindowOpen
    {
        get
        {
            foreach (var name in InventoryWindowNames)
                if (IsReady(GetAddon(name))) return true;
            return false;
        }
    }

    internal static bool IsContextMenuOpen => IsReady(GetAddon("ContextMenu"));

    /// <summary>
    /// 直接把物品放进交易栏。
    /// 优先用 AgentInventoryContext 里注册的「交易」右键项（信息自带 Handler 与 CallbackParam，和玩家点菜单等价），
    /// 找不到时退回 AgentTrade 的回调。
    /// </summary>
    internal static bool AddItemDirect(InventoryType container, int slot)
    {
        var info = FindTradeContextInfo();
        if (info != null)
        {
            info.Value.Handler->HandleCallback((uint)slot, container, default, info.Value.CallbackParam);
            return true;
        }

        var agent = TradeAgent;
        if (agent == null) return false;
        agent->HandleCallback((uint)slot, container, default, 0);
        return true;
    }

    /// <summary>右键打开物品菜单（需要背包窗口在场，菜单挂在背包窗口上）。</summary>
    internal static bool OpenItemContext(InventoryType container, int slot)
    {
        var context = AgentInventoryContext.Instance();
        if (context == null) return false;

        var owner = 0u;
        foreach (var name in InventoryWindowNames)
        {
            var addon = GetAddon(name);
            if (!IsReady(addon)) continue;
            owner = addon->Id;
            break;
        }

        if (owner == 0) return false;

        context->OpenForItemSlot(container, slot, 0, owner);
        return true;
    }

    /// <summary>在已打开的物品菜单里点「交易」。</summary>
    internal static bool SelectTradeEntry()
    {
        var menu = GetAddon("ContextMenu");
        if (!IsReady(menu)) return false;

        var count = (int)menu->AtkValues[0].UInt;
        AtkValue* values = stackalloc AtkValue[3];
        values[0].SetInt(0);
        values[2].SetUInt(0);

        for (var i = 0; i < count; i++)
        {
            if (!IsTradeEntry(ContextEntryText(menu, i))) continue;
            values[1].SetInt(i);
            return menu->FireCallback(3, values, false);
        }

        return false;
    }

    internal static void CloseContextMenu()
    {
        var menu = GetAddon("ContextMenu");
        if (IsReady(menu)) menu->Close(true);
    }

    private static bool IsTradeEntry(string text)
        => !string.IsNullOrEmpty(text) && ContextMenuTradeLabels.Any(label => text.Contains(label, StringComparison.Ordinal));

    /// <summary>在客户端注册的物品右键项里找「交易」这一条，回调参数由客户端给出，不用猜。</summary>
    private static AgentInventoryContext.ContextCallbackInfo? FindTradeContextInfo()
    {
        var context = AgentInventoryContext.Instance();
        if (context == null || context->ContextCallbackInfos == null) return null;

        var sheet = Svc.Data.GetExcelSheet<Addon>();
        if (sheet == null) return null;

        for (var i = 0; i < 32; i++)
        {
            var info = context->ContextCallbackInfos[i];
            if (!info.IsCustomItemContextMenu || info.Handler == null) continue;
            if (IsTradeEntry(sheet.GetRowOrDefault(info.LabelId)?.Text.ToString() ?? string.Empty)) return info;
        }

        return null;
    }

    private static string ContextEntryText(AtkUnitBase* menu, int index)
    {
        ref var entry = ref menu->AtkValues[index + 8];
        return entry.Type is AtkValueType.String or AtkValueType.ManagedString && entry.String.Value != null
            ? SeString.Parse(entry.String).TextValue
            : string.Empty;
    }

    private static AgentTrade* TradeAgent
    {
        get
        {
            var module = AgentModule.Instance();
            return module == null ? null : (AgentTrade*)module->GetAgentByInternalId(AgentId.Trade);
        }
    }

    // ───────────────────────── 诊断 ─────────────────────────

    /// <summary>把交易窗口的实际状态写出来，卡住时看日志就知道该点哪个、事件有没有登记。</summary>
    internal static string DescribeTrade()
    {
        var sb = new StringBuilder();
        var addon = GetAddon("Trade");
        var manager = InventoryManager.Instance();

        sb.AppendLine($"[AutoTrade] Trade 窗口 0x{((ulong)(nint)addon):X} visible={addon != null && addon->IsVisible} ready={addon != null && addon->IsReady}");
        if (manager != null)
            sb.AppendLine($"[AutoTrade] LocalState={(int)manager->TradeLocalState} RemoteState={(int)manager->TradeRemoteState} 对方EntityId={manager->TradePartnerEntityId:X}");

        if (addon == null || addon->UldManager.NodeList == null)
        {
            sb.AppendLine("[AutoTrade] 没有可读的节点表");
            return sb.ToString();
        }

        for (var i = 0; i < addon->UldManager.NodeListCount; i++)
        {
            var node = addon->UldManager.NodeList[i];
            if (node == null || (int)node->Type < 1000) continue;

            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.Button) continue;

            var button = (AtkComponentButton*)component;
            var events = new StringBuilder();
            var current = button->OwnerNode->AtkEventManager.Event;
            for (var n = 0; current != null && n < 32; n++, current = current->NextEvent)
            {
                if (events.Length > 0) events.Append(" | ");
                events.Append($"{current->State.EventType} param={current->Param} listener=0x{((ulong)(nint)current->Listener):X} 全局={(int)(current->State.StateFlags & AtkEventStateFlags.IsGlobalEvent) != 0}");
            }

            sb.AppendLine($"[AutoTrade] 按钮 #{node->NodeId} 「{ButtonLabel(button)}」 可见={button->OwnerNode->IsVisible()} 可用={button->IsEnabled} 事件：[{(events.Length == 0 ? "无" : events.ToString())}]");
        }

        return sb.ToString();
    }
}