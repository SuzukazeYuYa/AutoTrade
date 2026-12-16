using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace AutoTrade;

/// <summary>复刻 RB 版 AutoTradeSettings：左边背包物品多选加入，右边交易清单与金币。</summary>
internal sealed class MainWindow : Window
{
    private const float FieldWidth = 120f;
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(1);

    private readonly Configuration _config;
    private readonly TradeRunner _runner;
    private readonly HashSet<uint> _selected = [];

    private string _filter = string.Empty;
    private List<BagSlotInfo> _inventory = [];
    private DateTime _nextScan = DateTime.MinValue;

    internal MainWindow(Configuration config, TradeRunner runner)
        : base("自动交易###AutoTradeWindow")
    {
        _config = config;
        _runner = runner;

        Size = new Vector2(940, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(720, 420),
            MaximumSize = new Vector2(4096, 2160),
        };
    }

    public override void Draw()
    {
        RefreshIfDue();
        DrawHeader();
        ImGui.Separator();
        DrawToolbar();
        ImGui.Separator();
        DrawBody();
    }

    private void DrawHeader()
    {
        var color = _runner.IsRunning
            ? new Vector4(1f, 0.75f, 0.3f, 1f)
            : new Vector4(0.5f, 0.85f, 0.5f, 1f);

        // 图标放左上，右边竖向排状态文字；纹理还没解码好时这一帧跳过，下一帧自然会出来
        var icon = IconTexture.Wrap;
        if (icon != null)
        {
            var height = MathF.Max(ImGui.GetTextLineHeightWithSpacing() * 3f, 44f);
            ImGui.Image(icon.Handle, new Vector2(height, height));
            ImGui.SameLine();
        }

        ImGui.BeginGroup();
        ImGui.TextColored(color, $"状态：{_runner.Status}");
        ImGui.TextDisabled($"目标：{DescribeTarget()}");
        ImGui.TextDisabled($"交易中：{DescribeRunState()}   待发 {_runner.PendingCount} 组");
        ImGui.EndGroup();
    }

    private string DescribeRunState() => _runner.IsRunning ? "发包中" : "否";

    private static string DescribeTarget()
    {
        var target = Svc.Targets.Target;
        if (target == null) return "未选中";
        var range = target is Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter player && TradeRunner.InRange(player)
            ? "可交易"
            : "距离过远";
        return $"{target.Name}（{range}）";
    }

    private void DrawToolbar()
    {
        // 一个按钮兼作开始与停止，标签跟着当前状态走
        if (ImGui.Button(ActionLabel(), new Vector2(120, 0))) _runner.Toggle();

        ImGui.SameLine();
        ImGui.TextDisabled("金币：");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(FieldWidth);
        var gil = _config.GilToTrade;
        if (ImGui.InputInt("##gil", ref gil, 0, 0))
        {
            _config.GilToTrade = Math.Clamp(gil, 0, 999_999_999);
            _config.Save();
        }

        // 只有确实有钱要发的时候才给清空入口
        if (_config.GilToTrade > 0)
        {
            ImGui.SameLine();
            if (ImGui.Button("清空"))
            {
                _config.GilToTrade = 0;
                _config.Save();
            }
        }
        ImGui.SameLine();
        // 自动接受交易：勾上就常驻生效，和「开始交易」按钮无关
        var accept = _config.AcceptTrades;
        if (ImGui.Checkbox("自动接受交易", ref accept))
        {
            _config.AcceptTrades = accept;
            _config.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("勾上后不需要点「开始交易」：别人发起交易就自动点「提出条件」+「是」。\n" +
                             "「开始交易」只负责按清单与金币主动发货。");

        ImGui.SameLine();
        if (ImGui.Button("刷新背包")) _nextScan = DateTime.MinValue;

        ImGui.SameLine();
        ImGui.TextDisabled("每笔最多 1,000,000 金币，自动拆分");
    }

    private string ActionLabel() => _runner.IsRunning ? "停止交易" : "开始交易";

    private void DrawBody()
    {
        var width = (ImGui.GetContentRegionAvail().X - 12f) * 0.5f;

        ImGui.BeginChild("##inventoryPane", new Vector2(width, -1), true);
        DrawInventoryPane();
        ImGui.EndChild();

        ImGui.SameLine();
        ImGui.BeginChild("##tradePane", new Vector2(-1, -1), true);
        DrawTradePane();
        ImGui.EndChild();
    }

    private void DrawInventoryPane()
    {
        ImGui.TextDisabled("背包（1~4 号包 + 水晶）");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##filter", "过滤物品名", ref _filter, 64);

        var groups = _inventory
            .GroupBy(slot => slot.TrueItemId)
            .Select(group => (Id: group.Key, Name: Inventory.NameOf(group.Key), Quantity: group.Sum(slot => slot.Quantity)))
            .Where(group => _filter.Length == 0 || group.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(group => group.Name, StringComparer.Ordinal)
            .ToList();

        ImGui.TextDisabled($"{groups.Count} 种 / 已选 {_selected.Count} 种（双击物品直接加入清单）");

        ImGui.BeginChild("##inventoryList", new Vector2(-1, -ImGui.GetFrameHeightWithSpacing() - 8f), false);
        foreach (var group in groups)
        {
            var clicked = ImGui.Selectable($"{group.Name}  ×{group.Quantity}", _selected.Contains(group.Id));

            // 双击直接加入交易清单，省掉「选中 → 点加入」两步
            var doubleClicked = ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
            if (doubleClicked)
            {
                AddToTrade(group.Id);

                // 双击的第一下已经把选中状态翻过来了，这里复位，避免和勾选状态打架
                _selected.Remove(group.Id);
            }
            else if (clicked)
            {
                if (!_selected.Remove(group.Id)) _selected.Add(group.Id);
            }
        }

        ImGui.EndChild();

        if (ImGui.Button("加入交易清单", new Vector2(-1, 0))) AddSelectedToTrade();
    }

    private void DrawTradePane()
    {
        ImGui.TextDisabled("交易清单（数量按背包实际可交易量收敛）");

        if (_config.Items.Count == 0)
        {
            ImGui.TextDisabled("清单为空。左边选物品后点「加入交易清单」。");
            return;
        }

        var remove = -1;
        if (ImGui.BeginTable("##tradeItems", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("物品", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("可用", ImGuiTableColumnFlags.WidthFixed, 60f);
            ImGui.TableSetupColumn("数量", ImGuiTableColumnFlags.WidthFixed, 90f);
            ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, 60f);
            ImGui.TableHeadersRow();

            for (var i = 0; i < _config.Items.Count; i++)
            {
                var entry = _config.Items[i];
                var available = Inventory.CountOf(entry.TrueItemId, _inventory);
                ImGui.PushID(i);
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Inventory.NameOf(entry.TrueItemId));

                ImGui.TableNextColumn();
                ImGui.TextDisabled(available.ToString());

                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(-1);
                var quantity = entry.Quantity;
                if (ImGui.InputInt("##qty", ref quantity, 0, 0))
                {
                    entry.Quantity = Math.Max(1, quantity);
                    _config.Save();
                }

                ImGui.TableNextColumn();
                if (ImGui.SmallButton("删除")) remove = i;

                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        if (remove >= 0)
        {
            _config.Items.RemoveAt(remove);
            _config.Save();
        }

        if (ImGui.Button("按库存修正数量"))
        {
            _config.ClampToAvailable(id => Inventory.CountOf(id, _inventory));
            _config.Save();
        }

        ImGui.SameLine();
        if (ImGui.Button("清空清单"))
        {
            _config.Items.Clear();
            _config.Save();
        }
    }

    private void AddSelectedToTrade()
    {
        foreach (var trueItemId in _selected) AddToTrade(trueItemId);
        _selected.Clear();
    }

    /// <summary>把背包装得下的某一种物品加入交易清单（已在清单里就按当前可交易量刷新）。</summary>
    private void AddToTrade(uint trueItemId)
    {
        var available = Inventory.CountOf(trueItemId, _inventory);
        if (available <= 0) return;

        var entry = _config.Find(trueItemId);
        if (entry == null)
        {
            _config.Items.Add(new TradeItemEntry
            {
                ItemId = Inventory.BaseId(trueItemId),
                HighQuality = Inventory.IsHighQuality(trueItemId),
                Quantity = available,
            });
        }
        else
        {
            entry.Quantity = available;
        }

        _config.Save();
    }

    private void RefreshIfDue()
    {
        var now = DateTime.UtcNow;
        if (now < _nextScan) return;
        _nextScan = now + ScanInterval;
        _inventory = Inventory.Scan();
    }
}