using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace AutoTrade;

internal readonly record struct QueuedTradeItem(uint TrueItemId, int Quantity, string Name);

/// <summary>
/// 交易流程：按清单构建队列 → 逐轮向目标发起交易 → 放金币与物品 → 提交 → 确认 → 校验成交。
/// 对应 RB 版 AutoTrade.Run / TradeItems 的行为，差别是这里按帧驱动协程推进。
/// </summary>
internal sealed class TradeRunner(Configuration config)
{
    private const int MaxItemsPerRound = 5;
    private const int MaxGilPerTrade = 1_000_000;
    private const int MaxFailures = 5;
    private const float InteractRange = 6f;
    private const int MaxDeadlockRetries = 6;

    /// <summary>自动接受时，本方已锁定但对方一直没锁，超过这个秒数判定为锁包互撞。给人留足操作时间。</summary>
    private const double AcceptLockedWaitSeconds = 15;

    /// <summary>主动发货时同样的判定，比接受路径短，因为等确认框的总时长只有 12 秒。</summary>
    private const double SendLockedWaitSeconds = 10;

    private readonly List<QueuedTradeItem> _pending = [];
    private Coroutine? _routine;
    private Coroutine? _pressRoutine;
    private PressTarget _pressTarget;
    private nint _acceptWindow;
    private AcceptStep _acceptStep;
    private int _acceptState;
    private DateTime _acceptNextAction;
    private DateTime _acceptLockedAt;
    private bool _roundOk;
    private int _roundSentGil;
    private string _roundError = string.Empty;
    private bool _roundDeadlock;

    // 点「提出条件」用哪种办法：记住上次成功的那个，下次直接用
    private int _offerMethod = -1;
    private bool _pressOk;
    private bool _dialogAnswered;
    private bool _acceptDumped;

    /// <summary>当前这次点击协程在点什么。</summary>
    private enum PressTarget
    {
        Offer,
        DialogYes,
    }

    /// <summary>
    /// 接受一笔交易只要两步：点「提出条件」把本方内容锁住，再点确认框的「是」。
    /// 交易窗口里的「确定」是状态文字不是按钮，点它永远不会有用。
    /// </summary>
    private enum AcceptStep
    {
        None,
        Pressing,
        Offered,
    }

    internal bool IsRunning => _routine is { IsDone: false };

    internal string Status { get; private set; } = "空闲";

    internal int PendingCount => _pending.Count;

    internal void Tick(float delta)
    {
        try
        {
            TickPress(delta);
            TickAcceptIncoming();

            if (_routine == null) return;
            _routine.Tick(delta);
            if (_routine.IsDone) _routine = null;
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[AutoTrade] 交易流程异常");
            _routine?.Cancel();
            _routine = null;
            _pressRoutine?.Cancel();
            _pressRoutine = null;
            Status = "已停止：交易流程异常（详见日志）。";
        }
    }

    internal void Start()
    {
        if (_routine is { IsDone: false })
        {
            Status = "已经在交易中。";
            return;
        }

        // 从「已经发货完」或「停止后」再点开始，先把上一个点击协程清掉
        _pressRoutine?.Cancel();
        _pressRoutine = null;

        if (config.GilToTrade <= 0 && config.Items.Count == 0)
        {
            Status = "清单为空、金币为 0：没有内容可发。要只收不发，请勾上「自动接受交易」。";
            return;
        }

        var partner = Svc.Targets.Target as IPlayerCharacter;
        if (partner == null)
        {
            Status = "没有目标：请先选中要交易的玩家。";
            return;
        }

        if (partner.GameObjectId == Svc.Objects.LocalPlayer?.GameObjectId)
        {
            Status = "不能和自己交易。";
            return;
        }

        if (!InRange(partner))
        {
            Status = "目标距离太远，无法交易。";
            return;
        }

        BuildQueue();

        // 插件可能在人还没进游戏时加载，这里再取一次按钮文本（Addon 表那时才有）
        TradeApi.LoadLocalizedText();
        if (_pending.Count == 0 && config.GilToTrade <= 0)
        {
            Status = "清单里没有可交易的物品。";
            return;
        }

        _routine = new Coroutine(Run(partner).GetEnumerator());
        Status = "开始交易";

        var gilRounds = (config.GilToTrade + MaxGilPerTrade - 1) / MaxGilPerTrade;
        Svc.Log.Information($"[AutoTrade] 开始与 {partner.Name} 交易：金币 {config.GilToTrade:N0}（{gilRounds} 笔，单笔上限 {MaxGilPerTrade:N0}），物品 {_pending.Count} 组");
    }

    /// <summary>开始/停止合并成一个入口：正在跑就停，没跑就起。</summary>
    internal void Toggle()
    {
        if (IsRunning)
        {
            Stop();
            return;
        }

        Start();
    }

    internal void Stop(string? message = null)
    {
        var wasSending = _routine != null;
        _routine?.Cancel();
        _routine = null;
        _pressRoutine?.Cancel();
        _pressRoutine = null;
        _acceptStep = AcceptStep.None;
        _pending.Clear();
        _roundOk = false;
        _roundDeadlock = false;

        // 停止时把还开着的交易窗口中止掉，否则勾着「自动接受交易」会把这半笔接过去确认
        if (wasSending && TradeApi.IsTradeOpen) TradeApi.CancelOpenTrade();

        Status = message ?? "已停止：手动停止。";
    }

    internal static bool InRange(IPlayerCharacter partner)
    {
        var local = Svc.Objects.LocalPlayer;
        return local != null && Vector3.Distance(partner.Position, local.Position) <= InteractRange;
    }

    private IEnumerable<float> Run(IPlayerCharacter partner)
    {
        var failures = 0;
        var deadlocks = 0;
        var rounds = 0;

        // 金币直接以配置值为准：每轮发出去多少就扣多少，界面上的数字跟着变
        while (_pending.Count > 0 || config.GilToTrade > 0)
        {
            if (++rounds > 300)
            {
                Fail("交易轮次超过 300 轮，异常中止。");
                yield break;
            }

            if (failures >= MaxFailures)
            {
                Fail($"连续 {MaxFailures} 次交易失败（最后一次：{_roundError}）");
                yield break;
            }

            if (!InRange(partner))
            {
                Fail("交易对象已经离开交互范围。");
                yield break;
            }

            var roundItems = _pending.Take(MaxItemsPerRound).ToList();
            var roundGil = (uint)Math.Clamp(config.GilToTrade, 0, MaxGilPerTrade);

            _roundOk = false;
            _roundDeadlock = false;
            _roundError = "交易失败。";

            if (!TradeApi.IsTradeOpen)
            {
                Status = $"向 {partner.Name} 申请交易";
                TradeApi.Request(partner.EntityId);
                foreach (var delay in WaitFor(() => TradeApi.IsTradeOpen, 10f)) yield return delay;
            }

            if (!TradeApi.IsTradeOpen)
            {
                failures++;
                _roundError = "交易窗口没有打开。";
                Status = $"交易窗口没有打开，1.5 秒后重试（失败 {failures}/{MaxFailures}）";
                yield return 1.5f;
                continue;
            }

            Status = "填写交易内容";
            foreach (var delay in TradeRound(roundGil, roundItems)) yield return delay;

            if (!_roundOk)
            {
                // 锁包互撞中止不算普通失败，它有自己的一套重试预算，否则几次就停了
                if (_roundDeadlock)
                {
                    deadlocks++;
                    Svc.Log.Warning($"[AutoTrade] 本轮卡住中止（{deadlocks}/{MaxDeadlockRetries}）：{_roundError}");
                    Status = $"{_roundError}（卡住重试 {deadlocks}/{MaxDeadlockRetries}）";

                    if (deadlocks >= MaxDeadlockRetries)
                    {
                        Fail($"连续 {MaxDeadlockRetries} 次双方同时提交条件导致交易卡死，已停止。");
                        yield break;
                    }
                }
                else
                {
                    failures++;
                    Status = $"{_roundError}（失败 {failures}/{MaxFailures}）";
                    Svc.Log.Warning($"[AutoTrade] 本轮失败：{_roundError}");
                }

                // 窗口还挂着就取消掉，否则下一轮会把物品重复塞进同一个交易栏
                if (TradeApi.IsTradeOpen)
                {
                    TradeApi.RefuseTrade();
                    foreach (var delay in WaitFor(() => !TradeApi.IsTradeOpen, 5f)) yield return delay;
                }

                yield return 0.5f;
                continue;
            }

            failures = 0;
            deadlocks = 0;
            if (roundGil > 0)
            {
                // 以实际扣掉的钱为准（身上钱不够时客户端会少给），避免配置里凭空消失一截
                var sent = _roundSentGil > 0 ? _roundSentGil : (int)roundGil;
                config.GilToTrade = Math.Max(0, config.GilToTrade - sent);
                config.Save();
            }

            _pending.RemoveRange(0, roundItems.Count);
            Status = $"完成一轮：金币 {roundGil:N0}，物品 {roundItems.Count} 组（剩余金币 {config.GilToTrade:N0}）";

            // 只留够让客户端把交易窗口状态收干净的时间，下一轮的「申请交易」自己会等开窗
            yield return 0.35f;
        }

        Status = "已停止：清单与金币已全部交易完成。";
        Svc.Log.Information("[AutoTrade] 清单与金币已全部交易完成，流程结束。");
    }

    private IEnumerable<float> TradeRound(uint gil, List<QueuedTradeItem> items)
    {
        var beforeGil = TradeApi.Gil;
        _roundSentGil = 0;
        var beforeCounts = items.Select(item => item.TrueItemId)
            .Distinct()
            .ToDictionary(id => id, id => Inventory.CountOf(id));

        if (gil > 0)
        {
            if (!TradeApi.SetGil(gil))
            {
                _roundError = "无法填写交易金币。";
                yield break;
            }

            // 读回交易栏第 6 格确认金币真的填进去了；读不到就退化成极短的盲等
            foreach (var delay in WaitFor(() => TradeApi.TradeGilInWindow == gil, 0.5f)) yield return delay;
        }

        var expected = new Dictionary<uint, int>();
        var usedSlots = new HashSet<(InventoryType, int)>();
        foreach (var item in items)
        {
            var slot = FindSlot(item.TrueItemId, usedSlots);
            if (slot == null)
            {
                _roundError = $"背包里找不到 {item.Name}。";
                yield break;
            }

            usedSlots.Add((slot.Value.Container, slot.Value.Slot));
            var target = expected.GetValueOrDefault(item.TrueItemId) + item.Quantity;
            expected[item.TrueItemId] = target;

            Status = $"放入 {item.Name} ×{item.Quantity}";
            if (!TradeApi.AddItemDirect(slot.Value.Container, slot.Value.Slot))
            {
                _roundError = "无法把物品放进交易栏。";
                yield break;
            }

            foreach (var delay in WaitFor(() => TradeApi.IsQuantityDialogOpen || TradeApi.TradeItemQuantity(item.TrueItemId) >= target, 1.5f))
                yield return delay;

            if (TradeApi.IsQuantityDialogOpen)
            {
                TradeApi.ConfirmQuantity(item.Quantity);
                foreach (var delay in WaitFor(() => TradeApi.TradeItemQuantity(item.TrueItemId) >= target, 1.2f))
                    yield return delay;
            }

            if (TradeApi.TradeItemQuantity(item.TrueItemId) < target)
                foreach (var delay in AddItemViaContext(slot.Value, item, target))
                    yield return delay;

            var placed = TradeApi.TradeItemQuantity(item.TrueItemId);
            if (placed != target)
            {
                _roundError = placed < target
                    ? $"{item.Name} 没有进入交易栏。"
                    : $"{item.Name} 放入了 {placed} 个，超过计划的 {target} 个，已中止。";
                yield break;
            }

            yield return 0.05f;
        }

        Status = "提交交易条件";
        foreach (var delay in PressOffer(false)) yield return delay;

        if (!TradeApi.LocalLockedIn && !TradeApi.IsTradeConfirmOpen)
        {
            _roundError = "「提出条件」点了没反应，交易内容没有提交成功。";
            Svc.Log.Error($"[AutoTrade] 交易窗口结构：\n{TradeApi.DescribeTrade()}");
            yield break;
        }

        Status = "等待对方确认";
        var remaining = 12f;
        var stalled = 0f;
        while (!TradeApi.IsTradeConfirmOpen)
        {
            if (!TradeApi.IsTradeOpen)
            {
                _roundError = "对方取消了交易。";
                yield break;
            }

            if (remaining <= 0f)
            {
                _roundError = "对方一直没有确认交易。";
                yield break;
            }

            // 本方已锁定、对方却没跟上：双方同时提交会把锁包撞掉，只能中止重来
            if (TradeApi.LocalLockedIn && TradeApi.RemoteState < 4)
            {
                stalled += 0.2f;
                if (stalled > (float)SendLockedWaitSeconds)
                {
                    Svc.Log.Warning($"[AutoTrade] 交易卡住：本方已锁定，对方 RemoteState={TradeApi.RemoteState}，中止本笔");
                    TradeApi.CancelOpenTrade();
                    _roundDeadlock = true;
                    _roundError = "双方同时提交条件互相等待（对方未确认），已中止本笔。";
                    yield break;
                }
            }
            else
            {
                stalled = 0f;
            }

            remaining -= 0.2f;
            yield return 0.2f;
        }

        foreach (var delay in PressDialogYes()) yield return delay;

        if (TradeApi.IsTradeConfirmOpen)
        {
            _roundError = "确认框的「是」点不动。";
            Svc.Log.Error($"[AutoTrade] 窗口结构：\n{TradeApi.DescribeTrade()}{TradeApi.DescribeYesNo()}");
            yield break;
        }

        Status = "等待交易结束";
        foreach (var delay in WaitFor(() => !TradeApi.IsTradeOpen, 30f)) yield return delay;
        if (TradeApi.IsTradeOpen)
        {
            _roundError = "交易没有结束。";
            yield break;
        }

        // 交易结束后客户端数值有几帧延迟：等数字真的动了就往下走，不再死等 1.5 秒
        foreach (var delay in WaitFor(CountsChanged, 2f)) yield return delay;
        yield return 0.1f;

        if (gil > 0 && TradeApi.Gil >= beforeGil)
        {
            _roundError = "金币没有扣除，交易可能失败。";
            yield break;
        }

        _roundSentGil = (int)Math.Max(0, beforeGil - TradeApi.Gil);

        foreach (var (trueItemId, count) in beforeCounts)
        {
            if (Inventory.CountOf(trueItemId) >= count)
            {
                _roundError = "物品数量没有变化，交易可能失败。";
                yield break;
            }
        }

        _roundOk = true;

        bool CountsChanged()
        {
            if (gil > 0 && TradeApi.Gil < beforeGil) return true;
            return beforeCounts.Any(pair => Inventory.CountOf(pair.Key) < pair.Value);
        }
    }

    /// <summary>直接回调没把物品放进交易栏时，退回「右键物品 → 交易」的原生菜单路径。</summary>
    private IEnumerable<float> AddItemViaContext(BagSlotInfo slot, QueuedTradeItem item, int target)
    {
        if (!TradeApi.IsInventoryWindowOpen) yield break;
        if (!TradeApi.OpenItemContext(slot.Container, slot.Slot)) yield break;

        foreach (var delay in WaitFor(() => TradeApi.IsContextMenuOpen, 1f)) yield return delay;
        if (!TradeApi.SelectTradeEntry())
        {
            TradeApi.CloseContextMenu();
            yield break;
        }

        foreach (var delay in WaitFor(() => TradeApi.IsQuantityDialogOpen || TradeApi.TradeItemQuantity(item.TrueItemId) >= target, 1.5f))
            yield return delay;

        if (TradeApi.IsQuantityDialogOpen)
        {
            TradeApi.ConfirmQuantity(item.Quantity);
            foreach (var delay in WaitFor(() => TradeApi.TradeItemQuantity(item.TrueItemId) >= target, 1.2f))
                yield return delay;
        }

        foreach (var delay in WaitFor(() => TradeApi.TradeItemQuantity(item.TrueItemId) >= target, 1.5f)) yield return delay;
    }

    private void BuildQueue()
    {
        _pending.Clear();
        var snapshot = Inventory.Scan();

        foreach (var entry in config.Items)
        {
            if (entry.Quantity <= 0) continue;

            var name = Inventory.NameOf(entry.TrueItemId);
            var slots = snapshot.Where(slot => slot.TrueItemId == entry.TrueItemId).ToList();
            if (slots.Count == 0)
            {
                Svc.Log.Warning($"[AutoTrade] 背包里没有 {name}，已跳过。");
                continue;
            }

            if (slots.Count > slots.Count(slot => slot.Quantity >= slot.StackSize))
            {
                Inventory.MergeStacks(entry.TrueItemId);
                slots = Inventory.Scan().Where(slot => slot.TrueItemId == entry.TrueItemId).ToList();
            }

            var stack = Math.Max(1, slots[0].StackSize);
            var wanted = Math.Min(entry.Quantity, slots.Sum(slot => slot.Quantity));
            if (wanted < entry.Quantity)
                Svc.Log.Warning($"[AutoTrade] {name} 库存不足，按 {wanted}/{entry.Quantity} 交易。");

            var full = Math.DivRem(wanted, stack, out var rest);
            for (var i = 0; i < full; i++) _pending.Add(new QueuedTradeItem(entry.TrueItemId, stack, name));
            if (rest > 0) _pending.Add(new QueuedTradeItem(entry.TrueItemId, rest, name));
        }
    }

    private static BagSlotInfo? FindSlot(uint trueItemId, HashSet<(InventoryType, int)> used)
    {
        BagSlotInfo? best = null;
        foreach (var slot in Inventory.Scan())
        {
            if (slot.TrueItemId != trueItemId || used.Contains((slot.Container, slot.Slot))) continue;
            if (best == null || slot.Quantity > best.Value.Quantity) best = slot;
        }

        return best;
    }

    /// <summary>
    /// 自动接受交易（勾选框驱动，不需要启动按钮）：对方开窗后点「提出条件」，本方内容锁住后
    /// 确认框就会出来，再点「是」。主动发货时让位给交易流程。
    /// </summary>
    private void TickAcceptIncoming()
    {
        if (!config.AcceptTrades)
        {
            if (_acceptWindow != 0) ResetAcceptState();
            return;
        }

        // 主动发货时由 TradeRound 自己走完，这里不插手
        if (_routine is { IsDone: false }) return;

        var window = TradeApi.VisibleTradeAddress;
        if (window == 0)
        {
            ResetAcceptState();
            return;
        }

        if (window != _acceptWindow)
        {
            _acceptWindow = window;
            _acceptStep = AcceptStep.None;
            _acceptState = 0;
            _acceptDumped = false;
            _dialogAnswered = false;
            TradeApi.LoadLocalizedText();

            // 每次开窗都记一份窗口结构，出问题时日志里有据可查
            Svc.Log.Information(TradeApi.DescribeTrade());
        }

        var state = TradeApi.LocalState;
        if (state != _acceptState)
        {
            Svc.Log.Information($"[AutoTrade] 交易状态 {_acceptState} → {state}（对方 {TradeApi.RemoteState}）");
            _acceptState = state;
        }

        var now = DateTime.UtcNow;

        // 确认框优先：它一出来就点「是」，别的都不重要
        if (TradeApi.IsTradeConfirmOpen)
        {
            if (now < _acceptNextAction) return;

            if (_pressRoutine == null)
            {
                _pressTarget = PressTarget.DialogYes;
                _pressOk = false;
                _pressRoutine = new Coroutine(PressDialogYes().GetEnumerator());
            }

            return;
        }

        // 已经锁住了，等对方确认；等到明显不对劲就中止本笔，避免双方互相干等
        if (TradeApi.LocalLockedIn)
        {
            if (_acceptStep != AcceptStep.Offered)
            {
                _acceptStep = AcceptStep.Offered;
                _acceptLockedAt = now;
                Status = "已提出条件，等待对方确认";
                return;
            }

            if (TradeApi.RemoteState < 4 && (now - _acceptLockedAt).TotalSeconds > AcceptLockedWaitSeconds)
            {
                Svc.Log.Warning($"[AutoTrade] 交易卡住：本方已锁定，对方 RemoteState={TradeApi.RemoteState}，超过 {AcceptLockedWaitSeconds:0} 秒仍未锁，中止本笔");
                _acceptLockedAt = now;
                TradeApi.CancelOpenTrade();
                Status = "交易卡住（对方未确认），已中止本笔，等对方重新发起。";
                ResetAcceptState();
                return;
            }

            // 双方都锁住了却迟迟没有确认框，同样按卡死处理（已经点过「是」的不算，那是在等交易收尾）
            if (!_dialogAnswered && TradeApi.RemoteState >= 4 && (now - _acceptLockedAt).TotalSeconds > AcceptLockedWaitSeconds)
            {
                Svc.Log.Warning($"[AutoTrade] 交易卡住：双方都已锁定（{TradeApi.LocalState}/{TradeApi.RemoteState}）但确认框没出来，中止本笔");
                _acceptLockedAt = now;
                TradeApi.CancelOpenTrade();
                Status = "交易卡住（双方已锁定但没有确认框），已中止本笔，等对方重新发起。";
                ResetAcceptState();
            }

            return;
        }

        if (state < 3) return;

        if (now < _acceptNextAction) return;
        if (_pressRoutine != null) return;

        // 还在选物品（3）：本方什么都没提交，点「提出条件」把条件提交上去
        _acceptStep = AcceptStep.Pressing;
        _pressOk = false;
        _pressTarget = PressTarget.Offer;
        _pressRoutine = new Coroutine(PressOffer(true).GetEnumerator());
    }

    /// <summary>推进点击协程，结束后按「点的是什么」更新状态。</summary>
    private void TickPress(float delta)
    {
        if (_pressRoutine == null) return;

        if (!_pressRoutine.IsDone) _pressRoutine.Tick(delta);
        if (!_pressRoutine.IsDone) return;

        _pressRoutine = null;
        var now = DateTime.UtcNow;

        if (_pressTarget == PressTarget.DialogYes)
        {
            if (_pressOk)
            {
                _dialogAnswered = true;
                _acceptNextAction = now.AddMilliseconds(250);
                Status = "已确认交易";
                return;
            }

            // 主动发货失败由 TradeRound 自己报错，这里只管接收方模式
            if (_routine is { IsDone: false }) return;

            DumpOnce("确认框的「是」点不动");
            _acceptNextAction = now.AddSeconds(2);
            Status = "未能确认交易：点不动确认框的「是」，2 秒后重试（结构已写日志）。";
            return;
        }

        if (_pressOk)
        {
            _acceptStep = AcceptStep.Offered;
            _acceptNextAction = now.AddMilliseconds(300);
            Status = "已提出条件，等待对方确认";
            return;
        }

        // 主动发货失败由 TradeRound 自己报错，这里只管接受/接收方模式
        if (_routine is { IsDone: false }) return;

        DumpOnce("「提出条件」点了没反应");
        _acceptStep = AcceptStep.None;
        _acceptNextAction = now.AddSeconds(3);
        Status = "未能提交条件：点不动「提出条件」，3 秒后重试（结构已写日志）。";
    }

    /// <summary>
    /// 按「事件监听者 → 交易窗口 → 鼠标」的顺序点，点完用 LocalState 验证真的生效了。
    /// 点之前先错开双方：等对方锁定、带上随机延迟，避免两边同时提交条件把锁包撞掉。
    /// </summary>
    private IEnumerable<float> PressOffer(bool waitForPartner)
    {
        // 自动接受侧先等对方锁定（让对方先锁，本方后锁就不会撞）；发货侧只有自己在操作，只做极短错峰
        var stagger = waitForPartner
            ? 3.0f + Random.Shared.NextSingle() * 0.8f
            : 0.15f + Random.Shared.NextSingle() * 0.2f;

        foreach (var delay in WaitFor(() => TradeApi.RemoteState >= 4, stagger)) yield return delay;
        yield return 0.05f;

        var start = _offerMethod >= 0 ? _offerMethod : 0;

        for (var method = start; method < TradeApi.ClickMethodCount; method++)
        {
            var sent = TradeApi.ClickOffer(method);
            Svc.Log.Information($"[AutoTrade] 点「提出条件」用{TradeApi.ClickMethodName(method)}：{(sent ? "已派发" : "找不到按钮或事件")}");
            if (!sent) continue;

            yield return 0.05f;
            foreach (var delay in WaitFor(() => TradeApi.LocalLockedIn || TradeApi.IsTradeConfirmOpen, 1.2f))
                yield return delay;

            if (TradeApi.LocalLockedIn || TradeApi.IsTradeConfirmOpen)
            {
                _offerMethod = method;
                _pressOk = true;
                Svc.Log.Information($"[AutoTrade] 「{TradeApi.ClickMethodName(method)}」生效，本方条件已提交");
                yield break;
            }

            Svc.Log.Warning($"[AutoTrade] 「{TradeApi.ClickMethodName(method)}」没有效果，换下一种办法");
        }

        _pressOk = false;
    }

    /// <summary>按「是按钮事件 → 鼠标点是 → 窗口回调」的顺序点确认框，点完看对话框是否真的关掉了。</summary>
    private IEnumerable<float> PressDialogYes()
    {
        for (var method = 0; method < TradeApi.DialogMethodCount; method++)
        {
            if (!TradeApi.IsTradeConfirmOpen)
            {
                // 已经没了（对方取消或上一次点成功了）
                _pressOk = true;
                yield break;
            }

            var sent = TradeApi.ClickDialogYes(method);
            Svc.Log.Information($"[AutoTrade] 点确认框「是」用{TradeApi.DialogMethodName(method)}：{(sent ? "已派发" : "找不到按钮")}");
            if (!sent) continue;

            yield return 0.05f;
            foreach (var delay in WaitFor(() => !TradeApi.IsTradeConfirmOpen, 1.2f)) yield return delay;

            if (!TradeApi.IsTradeConfirmOpen)
            {
                _pressOk = true;
                Svc.Log.Information($"[AutoTrade] 「{TradeApi.DialogMethodName(method)}」生效，确认框已关闭");
                yield break;
            }

            Svc.Log.Warning($"[AutoTrade] 「{TradeApi.DialogMethodName(method)}」没有效果，换下一种办法");
        }

        _pressOk = false;
    }

    private void DumpOnce(string reason)
    {
        if (_acceptDumped) return;
        _acceptDumped = true;
        Svc.Log.Error($"[AutoTrade] {reason}，窗口结构：\n{TradeApi.DescribeTrade()}{TradeApi.DescribeYesNo()}");
    }

    private void ResetAcceptState()
    {
        _acceptWindow = 0;
        _acceptStep = AcceptStep.None;
        _acceptState = 0;
        _acceptDumped = false;
        _dialogAnswered = false;
        _pressRoutine?.Cancel();
        _pressRoutine = null;
        _pressOk = false;
    }

    private static IEnumerable<float> WaitFor(Func<bool> condition, float timeout)
    {
        var remaining = timeout;
        while (!condition())
        {
            if (remaining <= 0f) yield break;
            remaining -= 0.02f;
            yield return 0.02f;
        }
    }

    private void Fail(string message)
    {
        Status = $"已停止：{message}";
        Svc.Log.Error($"[AutoTrade] {message}");
    }
}