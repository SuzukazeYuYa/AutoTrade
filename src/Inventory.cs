using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace AutoTrade;

/// <summary>背包里的一个可交易物品格子；TrueItemId 用 0x100000 位区分 HQ，与 RB 一致。</summary>
internal readonly record struct BagSlotInfo(
    InventoryType Container,
    int Slot,
    uint TrueItemId,
    int Quantity,
    int StackSize,
    string Name);

/// <summary>主背包（1~4 号包 + 水晶袋）的只读扫描与堆叠整理。</summary>
internal static unsafe class Inventory
{
    internal const uint HqFlag = 0x100000;

    /// <summary>主背包 1~4 号包。水晶袋不参与：水晶无法放进交易窗口。</summary>
    internal static readonly InventoryType[] MainBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    internal static uint TrueId(uint itemId, bool highQuality) => highQuality ? itemId | HqFlag : itemId;

    internal static uint BaseId(uint trueItemId) => trueItemId & ~HqFlag;

    internal static bool IsHighQuality(uint trueItemId) => (trueItemId & HqFlag) != 0;

    internal static string NameOf(uint trueItemId)
    {
        var name = Row(BaseId(trueItemId))?.Name.ToString() ?? $"未知物品({BaseId(trueItemId)})";
        return IsHighQuality(trueItemId) ? name + " [HQ]" : name;
    }

    internal static int StackSizeOf(uint itemId)
    {
        var stack = Row(itemId)?.StackSize ?? 1;
        return stack <= 0 ? 1 : (int)stack;
    }

    internal static List<BagSlotInfo> Scan(bool tradeableOnly = true)
    {
        var result = new List<BagSlotInfo>();
        var manager = InventoryManager.Instance();
        if (manager == null) return result;

        foreach (var type in MainBags)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded) continue;

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId == 0 || item->Quantity <= 0) continue;

                var row = Row(item->ItemId);
                if (row == null) continue;
                if (tradeableOnly && !IsTradeable(row.Value)) continue;

                var hq = (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
                var stack = row.Value.StackSize <= 0 ? 1 : (int)row.Value.StackSize;
                result.Add(new BagSlotInfo(type, i, TrueId(item->ItemId, hq), item->Quantity, stack, row.Value.Name.ToString()));
            }
        }

        return result;
    }

    internal static int CountOf(uint trueItemId, List<BagSlotInfo>? snapshot = null)
        => (snapshot ?? Scan()).Where(slot => slot.TrueItemId == trueItemId).Sum(slot => slot.Quantity);

    /// <summary>物品表里能判定为「可以放进交易窗口」的条件：不可交易、收藏品都排除。</summary>
    private static bool IsTradeable(Item item) => !item.IsUntradable && !item.IsCollectable;

    /// <summary>
    /// 把同物品的零散堆合并到最大的那一堆，这样一轮里 5 个格子能带走尽可能多的量。
    /// </summary>
    internal static void MergeStacks(uint trueItemId)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return;

        // 两次即可把一个包里的零散堆全部压到一堆上（第一次把大部合并，第二次补齐剩余）
        for (var pass = 0; pass < 2; pass++)
        {
            var slots = Scan()
                .Where(slot => slot.TrueItemId == trueItemId && slot.Quantity < slot.StackSize)
                .OrderByDescending(slot => slot.Quantity)
                .ToList();
            if (slots.Count < 2) return;

            var target = slots[0];
            foreach (var slot in slots.Skip(1))
                manager->MoveItemSlot(slot.Container, (ushort)slot.Slot, target.Container, (ushort)target.Slot);
        }
    }

    private static Item? Row(uint itemId)
    {
        if (itemId == 0) return null;
        var sheet = Svc.Data.GetExcelSheet<Item>();
        return sheet?.GetRowOrDefault(itemId);
    }
}