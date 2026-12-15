using System;
using System.Collections;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace RoadtoMagicCard.Automation;

/// <summary>ゲーム内の基本操作。すべて通常のクライアント操作で、パケットは扱いません。</summary>
internal static class Game
{
    public static bool Between =>
        Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51];

    public static bool Busy =>
        Between ||
        Plugin.Condition[ConditionFlag.Occupied] ||
        Plugin.Condition[ConditionFlag.OccupiedInQuestEvent] ||
        Plugin.Condition[ConditionFlag.OccupiedInEvent] ||
        Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent] ||
        Plugin.Condition[ConditionFlag.Casting] ||
        Plugin.Condition[ConditionFlag.InCombat];

    public static IEnumerator Delay(double seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
            yield return null;
    }

    /// <summary>条件が成立するまで待ちます。時間切れは例外にして全体を停止します。</summary>
    public static IEnumerator WaitFor(Func<bool> condition, double timeoutSeconds, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"{what} がタイムアウトしました。");
            yield return null;
        }
    }

    public static IEnumerator TravelTo(Runner runner, uint territory, Vector3 destination)
    {
        runner.OnExit(Ipc.StopMoving);
        if (Plugin.ClientState.TerritoryType != territory)
        {
            var aetheryte = Plugin.DataManager.GetExcelSheet<Aetheryte>()
                .FirstOrDefault(a => a.IsAetheryte && a.Territory.RowId == territory);
            if (aetheryte.RowId == 0)
                throw new InvalidOperationException("移動先のエーテライトがありません。手動で移動してください。");

            yield return WaitFor(() => !Busy, 120, "行動可能になるまでの待機");
            runner.OnExit(Ipc.AbortTeleport);
            if (!Ipc.Teleport(aetheryte.RowId))
                throw new InvalidOperationException("テレポできませんでした（未開放、またはギル不足）。");
            yield return WaitFor(
                () => Plugin.ClientState.TerritoryType == territory && !Between && Plugin.Objects.LocalPlayer != null,
                60,
                "テレポ");
        }

        yield return WaitFor(() => Ipc.NavReady() && !Busy, 600, "ナビメッシュの準備");
        if (Distance(destination) <= 3f)
            yield break;

        if (!Ipc.MoveCloseTo(destination, 2.5f))
            throw new InvalidOperationException("vnavmesh が経路を作れませんでした。");
        yield return Delay(1);
        yield return WaitFor(() => !Ipc.Moving(), 600, "移動");
        if (Distance(destination) > 6f)
            throw new InvalidOperationException("目的地に到達できませんでした。");
    }

    private static float Distance(Vector3 point) =>
        Plugin.Objects.LocalPlayer is { } player ? Vector3.Distance(player.Position, point) : float.MaxValue;

    private static IGameObject? Nearest(uint baseId) => Plugin.Objects
        .Where(o => o.BaseId == baseId && o.IsTargetable)
        .OrderBy(o => Distance(o.Position))
        .FirstOrDefault();

    public static unsafe void Interact(uint baseId)
    {
        var target = Nearest(baseId) ?? throw new InvalidOperationException("対象が近くに見つかりません。");
        TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)target.Address, false);
    }

    public static unsafe void InteractWith(IGameObject target) =>
        TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)target.Address, false);

    public static unsafe void UseItem(uint itemId) =>
        ActionManager.Instance()->UseAction(ActionType.Item, itemId, extraParam: 65535);

    public static unsafe uint FreeSlots() => InventoryManager.Instance()->GetEmptySlotsInBag();

    private static unsafe bool TryAddon(string name, out AtkUnitBase* addon) =>
        GenericHelpers.TryGetAddonByName(name, out addon) && GenericHelpers.IsAddonReady(addon);

    public static unsafe bool IsOpen(string name) => TryAddon(name, out _);

    public static unsafe void SelectIcon(int index)
    {
        if (!TryAddon("SelectIconString", out var addon))
            return;
        var entries = new AddonMaster.SelectIconString(addon).Entries;
        if (index < entries.Length)
            entries[index].Select();
    }

    public static unsafe bool Buy(uint itemId, int quantity)
    {
        if (!TryAddon("ShopExchangeCurrency", out var addon))
            return false;
        foreach (var item in new AddonMaster.ShopExchangeCurrency(addon).BasicShopItems)
        {
            if (item.ItemId != itemId)
                continue;
            item.Select(quantity);
            return true;
        }

        return false;
    }

    public static unsafe void ConfirmPurchase()
    {
        if (TryAddon("ShopExchangeCurrencyDialog", out var dialog))
            new AddonMaster.ShopExchangeCurrencyDialog(dialog).Exchange();
        else if (TryAddon("SelectYesno", out var yesno))
            new AddonMaster.SelectYesno(yesno).Yes();
    }

    public static unsafe void Close(string name)
    {
        if (TryAddon(name, out var addon))
            addon->Close(true);
    }
}
