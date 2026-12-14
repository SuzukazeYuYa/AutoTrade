using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Dalamud.Configuration;
using Dalamud.Plugin;

namespace AutoTrade;

/// <summary>交易清单里的一条：物品（可含 HQ）+ 要交易的数量。</summary>
public sealed class TradeItemEntry
{
    public uint ItemId { get; set; }

    public bool HighQuality { get; set; }

    public int Quantity { get; set; }

    /// <summary>与 RB 的 TrueItemId 一致：HQ 物品按 0x100000 位区分。</summary>
    [JsonIgnore]
    public uint TrueItemId => HighQuality ? ItemId | Inventory.HqFlag : ItemId;
}

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>本次要交付的金币总数（按每笔 1,000,000 拆分）。</summary>
    public int GilToTrade { get; set; }

    public List<TradeItemEntry> Items { get; set; } = [];

    /// <summary>
    /// 自动接受交易：勾上就一直生效（不需要启动按钮），对方发起交易后自动点「提出条件」+「是」。
    /// 「开始交易」按钮只负责主动发货。
    /// </summary>
    public bool AcceptTrades { get; set; }

    [NonSerialized]
    private IDalamudPluginInterface _plugin = null!;

    public void Initialize(IDalamudPluginInterface plugin) => _plugin = plugin;

    public void Save() => _plugin.SavePluginConfig(this);

    public TradeItemEntry? Find(uint trueItemId) => Items.FirstOrDefault(x => x.TrueItemId == trueItemId);

    /// <summary>超过可交易数量时收敛，避免交易时才发现数量不够。</summary>
    public void ClampToAvailable(Func<uint, int> available)
    {
        Items.RemoveAll(entry => entry.Quantity <= 0);
        foreach (var entry in Items)
        {
            var max = available(entry.TrueItemId);
            if (entry.Quantity > max) entry.Quantity = max;
        }
    }
}