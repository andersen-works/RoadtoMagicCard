using System;
using System.Collections;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.DutyState;
using Dalamud.Plugin.Services;
using ECommons;
using ECommons.Automation;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace RoadtoMagicCard.Automation;

/// <summary>周回するコンテンツ。Cfc は ContentFinderCondition の行ID。</summary>
internal readonly record struct DutyTarget(uint Cfc, uint Territory, string Name, string Mode);

/// <summary>
/// AutoDuty にパスが無い討滅戦・レイドを、自前で周回する処理。
/// 制限解除で申請 → 突入 → BossMod のプリセットで戦闘 → 宝箱を開けてカードを拾う → 退出、を繰り返します。
/// 討滅戦やレイドは突入した場所がそのまま戦闘エリアなので、道順（パス）が無くても戦えます。
/// </summary>
internal sealed class ArenaRuns(Configuration config, Runner runner)
{
    private bool completed;
    private bool presetFailed;

    /// <summary>この周回方法で回せるか（討滅戦・レイドで、BossMod が有効）。</summary>
    public static bool Supported(DutyTarget duty) => duty.Mode is "Trial" or "Raid";

    public static bool BossModLoaded(Configuration config) => Ipc.BossModName(config.BossModKind) != null;

    /// <summary>1回分の周回。戻り値は Result プロパティで確認します。</summary>
    public RunResult Result { get; private set; }

    public enum RunResult
    {
        Done,
        NoEntry,
        NotCleared,
        Fatal,
    }

    public IEnumerator Run(Card card, DutyTarget duty, uint cardItem)
    {
        Result = RunResult.Fatal;

        yield return Queue(duty);
        if (Plugin.ClientState.TerritoryType != duty.Territory)
        {
            Result = RunResult.NoEntry;
            yield break;
        }

        yield return Fight(duty);
        if (presetFailed)
        {
            yield return Leave(duty);
            yield break;
        }

        if (!completed)
        {
            Result = RunResult.NotCleared;
            yield return Leave(duty);
            yield break;
        }

        yield return LootChests(card, cardItem);
        yield return Leave(duty);
        Result = RunResult.Done;
    }

    // ---- 申請 ----

    private IEnumerator Queue(DutyTarget duty)
    {
        var original = GetUnrestricted();
        runner.OnExit(() => RestoreUnrestricted(original));

        var giveUp = DateTime.UtcNow.AddSeconds(90);
        var popTimeout = DateTime.UtcNow.AddMinutes(15);
        while (true)
        {
            if (Plugin.ClientState.TerritoryType == duty.Territory && !Game.Between && Plugin.Objects.LocalPlayer != null)
                break;

            if (DateTime.UtcNow > popTimeout)
            {
                runner.Report($"{duty.Name}: 15分たっても突入できませんでした。");
                break;
            }

            // 突入確認が出たら参加する
            if (AcceptPop())
            {
                yield return Game.Delay(2);
                continue;
            }

            if (Game.Between || Plugin.Condition[ConditionFlag.InDutyQueue] || Plugin.Condition[ConditionFlag.WaitingForDutyFinder])
            {
                giveUp = DateTime.UtcNow.AddSeconds(90);
                yield return null;
                continue;
            }

            if (DateTime.UtcNow > giveUp)
            {
                runner.Report($"{duty.Name} を申請できませんでした（コンテンツファインダーの操作に失敗）。");
                break;
            }

            if (Game.Busy)
            {
                yield return null;
                continue;
            }

            var wait = QueueStep(duty);
            yield return Game.Delay(wait);
        }

        RestoreUnrestricted(original);
    }

    /// <summary>コンテンツファインダーを1手だけ進め、次の操作まで待つ秒数を返します。</summary>
    private static unsafe double QueueStep(DutyTarget duty)
    {
        var finder = ContentsFinder.Instance();
        if (!finder->IsUnrestrictedParty)
        {
            finder->IsUnrestrictedParty = true;
            return 0.5;
        }

        var agent = AgentContentsFinder.Instance();
        if (!GenericHelpers.TryGetAddonByName<AddonContentsFinder>("ContentsFinder", out var addon) ||
            !GenericHelpers.IsAddonReady(&addon->AtkUnitBase) ||
            agent->SelectedDuty.Id != duty.Cfc)
        {
            agent->OpenRegularDuty(duty.Cfc);
            return 1;
        }

        var selected = SelectedDutyName(addon);
        if (string.IsNullOrEmpty(selected))
        {
            // 目的のコンテンツにチェックを入れる
            SelectHighlighted(addon);
            return 1;
        }

        if (!SameName(selected, duty.Name))
        {
            // 別のコンテンツにチェックが入っているので外す
            Plugin.Log.Information($"[周回] 選択を解除: {selected}");
            Callback.Fire(&addon->AtkUnitBase, true, 12, 1);
            return 1;
        }

        Plugin.Log.Information($"[周回] 申請: {duty.Name} cfc={duty.Cfc}");
        Callback.Fire(&addon->AtkUnitBase, true, 12, 0);
        return 3;
    }

    private static unsafe bool AcceptPop()
    {
        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>("ContentsFinderConfirm", out var confirm) || !GenericHelpers.IsAddonReady(confirm))
            return false;
        Callback.Fire(confirm, true, 8);
        return true;
    }

    private static bool SameName(string a, string b) => a == b || a.Contains(b) || b.Contains(a);

    private static unsafe string SelectedDutyName(AddonContentsFinder* addon) => addon->AtkValues[18].GetValueAsString()
        .Replace("\u0002\u001a\u0002\u0002\u0003", string.Empty)
        .Replace("\u0002\u001a\u0002\u0001\u0003", string.Empty)
        .Replace("\u0002\u001f\u0001\u0003", "\u2013");

    /// <summary>リストで選択中（OpenRegularDuty で表示した行）のコンテンツにチェックを入れます。</summary>
    private static unsafe void SelectHighlighted(AddonContentsFinder* addon)
    {
        var list = addon->DutyList;
        var selectedIndex = list->SelectedItemIndex;
        uint headers = 0;
        var index = 0;
        foreach (var item in list->Items)
        {
            if (index++ >= selectedIndex)
                break;
            var kind = item.Value->UIntValues[0];
            if (kind is 0 or 1)
                headers++;
        }

        Callback.Fire(&addon->AtkUnitBase, true, 3, headers + 1);
    }

    private static unsafe bool GetUnrestricted() => ContentsFinder.Instance()->IsUnrestrictedParty;

    private static unsafe void RestoreUnrestricted(bool value)
    {
        if (!Plugin.Condition[ConditionFlag.InDutyQueue] && !Plugin.Condition[ConditionFlag.BoundByDuty])
            ContentsFinder.Instance()->IsUnrestrictedParty = value;
    }

    // ---- 戦闘 ----

    private IEnumerator Fight(DutyTarget duty)
    {
        completed = false;
        presetFailed = false;
        IDutyState.DutyCompletedDelegate onCompleted = _ => completed = true;
        Plugin.DutyState.DutyCompleted += onCompleted;
        runner.OnExit(() => Plugin.DutyState.DutyCompleted -= onCompleted);
        runner.OnExit(Ipc.ClearBossModPreset);

        var bossMod = Ipc.BossModName(config.BossModKind);
        if (bossMod == null)
        {
            Plugin.DutyState.DutyCompleted -= onCompleted;
            presetFailed = true;
            runner.Report("設定で選んだ BossMod（または BossModReborn）が有効ではありません。");
            yield break;
        }

        var presetName = bossMod == "BossModReborn" ? config.DutyRebornPreset : config.DutyBossModPreset;
        if (!Ipc.SetBossModPreset(presetName))
        {
            Plugin.DutyState.DutyCompleted -= onCompleted;
            presetFailed = true;
            runner.Report($"{bossMod} のプリセット「{presetName}」を有効にできません。設定タブでプリセット名を確認してください。");
            yield break;
        }

        // AutoDuty と同じく、ボスまで移動して射程内で戦うようにする
        var preset = presetName;
        runner.Report($"{bossMod} のプリセット「{presetName}」を有効にしました（現在: 「{Ipc.ActiveBossModPreset()}」）。");
        Ipc.SetBossModStrategy(preset, "BossMod.Autorotation.MiscAI.NormalMovement", "Destination", "Pathfind");
        Ipc.SetBossModStrategy(preset, "BossMod.Autorotation.MiscAI.StayCloseToTarget", "range", AttackRange().ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
        Ipc.SetBossModStrategy(preset, "BossMod.Autorotation.MiscAI.AutoTarget", "General", "Aggressive");
        Plugin.CommandManager.ProcessCommand(bossMod == "BossModReborn" ? "/bmrai on" : "/vbmai on");
        runner.OnExit(() => Plugin.CommandManager.ProcessCommand(bossMod == "BossModReborn" ? "/bmrai off" : "/vbmai off"));

        runner.Status = $"{duty.Name}: 戦闘中";
        var started = DateTime.UtcNow;
        DateTime? deadSince = null;
        var lastCheck = DateTime.UtcNow;
        while (!completed)
        {
            // 突入や演出でプリセットが外れることがあるので、数秒ごとに確認して入れ直す
            if ((DateTime.UtcNow - lastCheck).TotalSeconds > 5 && !Plugin.Condition[ConditionFlag.BetweenAreas])
            {
                lastCheck = DateTime.UtcNow;
                if (Ipc.ActiveBossModPreset() != presetName)
                {
                    Plugin.Log.Information($"[BossMod] プリセットが外れていたため入れ直します（現在: 「{Ipc.ActiveBossModPreset()}」）");
                    Ipc.SetBossModPreset(presetName);
                    Ipc.SetBossModStrategy(preset, "BossMod.Autorotation.MiscAI.NormalMovement", "Destination", "Pathfind");
                    Ipc.SetBossModStrategy(preset, "BossMod.Autorotation.MiscAI.StayCloseToTarget", "range", AttackRange().ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            if (Plugin.ClientState.TerritoryType != duty.Territory)
                break;

            if ((DateTime.UtcNow - started).TotalMinutes > config.DutyTimeoutMinutes)
            {
                runner.Report($"{duty.Name}: {config.DutyTimeoutMinutes}分で終わらないため退出します。");
                break;
            }

            // 戦闘不能のまま動けない状態が続いたら諦めて退出する
            var dead = Plugin.Objects.LocalPlayer is { IsDead: true };
            deadSince = dead ? deadSince ?? DateTime.UtcNow : null;
            if (deadSince is { } since && (DateTime.UtcNow - since).TotalSeconds > 60)
            {
                runner.Report($"{duty.Name}: 戦闘不能になったため退出します。");
                break;
            }

            yield return null;
        }

        Ipc.ClearBossModPreset();
        Plugin.DutyState.DutyCompleted -= onCompleted;
        Plugin.Log.Information($"[周回] 戦闘終了 completed={completed} 所要={(DateTime.UtcNow - started).TotalSeconds:0}秒");
    }

    /// <summary>近接・タンクは近づき、遠隔・ヒーラーは離れて戦う距離。</summary>
    private static float AttackRange() =>
        Plugin.Objects.LocalPlayer is { } player && player.ClassJob.Value.Role is 1 or 2 ? 3f : 20f;

    // ---- 宝箱とロット ----

    private IEnumerator LootChests(Card card, uint cardItem)
    {
        runner.Status = $"宝箱を確認中（目当て: {card.Name}）";
        yield return Game.WaitFor(() => !Plugin.Condition[ConditionFlag.InCombat], 60, "戦闘終了");
        yield return Game.Delay(3);

        foreach (var chest in Plugin.Objects
                     .Where(o => o.ObjectKind == ObjectKind.Treasure && o.IsTargetable)
                     .ToList())
        {
            yield return Game.WaitFor(() => !Game.Busy, 30, "行動可能になるまでの待機");
            if (Ipc.NavReady() && Ipc.MoveCloseTo(chest.Position, 2f))
            {
                yield return Game.Delay(1);
                yield return Game.WaitFor(() => !Ipc.Moving(), 60, "宝箱への移動");
            }

            Game.InteractWith(chest);
            yield return Game.Delay(2);
        }

        yield return Game.Delay(2);
        var before = CardCatalog.ItemCount(cardItem);
        if (!LootHas(cardItem))
        {
            runner.Report($"{card.Name}: 今回は出ませんでした。");
            yield break;
        }

        runner.Report($"{card.Name} が出ました。ロットします。");
        if (Ipc.Loaded("LazyLoot"))
            Plugin.CommandManager.ProcessCommand("/lazy need");
        else
            runner.Report("LazyLoot が無効なので、ロット画面で「NEED」を押してください（押さなくても時間切れで入手できます）。");

        // ソロなので、ロットしなくても時間切れ（最大5分）で自分のものになる
        var until = DateTime.UtcNow.AddMinutes(6);
        while (CardCatalog.ItemCount(cardItem) <= before && LootHas(cardItem) && DateTime.UtcNow < until)
            yield return null;
        yield return Game.Delay(2);
    }

    private static unsafe bool LootHas(uint itemId)
    {
        foreach (var item in Loot.Instance()->Items)
        {
            if (item.ItemId % 1_000_000 == itemId && item.RollResult != RollResult.Awarded)
                return true;
        }

        return false;
    }

    // ---- 退出 ----

    private static IEnumerator Leave(DutyTarget duty)
    {
        var until = DateTime.UtcNow.AddSeconds(90);
        while (Plugin.ClientState.TerritoryType == duty.Territory)
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException("コンテンツからの退出がタイムアウトしました。");

            if (Plugin.Condition[ConditionFlag.InCombat] || Game.Between)
            {
                yield return null;
                continue;
            }

            yield return Game.Delay(LeaveStep());
        }

        yield return Game.WaitFor(() => !Game.Between && Plugin.Objects.LocalPlayer != null, 120, "退出後の読み込み");
    }

    /// <summary>「コンテンツから退出」を1手だけ進め、待つ秒数を返します。</summary>
    private static unsafe double LeaveStep()
    {
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("SelectYesno", out var yesno) && GenericHelpers.IsAddonReady(yesno))
        {
            new AddonMaster.SelectYesno(yesno).Yes();
            return 3;
        }

        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("ContentsFinderMenu", out var menu) && GenericHelpers.IsAddonReady(menu))
        {
            Callback.Fire(menu, true, 0);
            Callback.Fire(menu, false, -2);
            return 1;
        }

        AgentModule.Instance()->GetAgentByInternalId(AgentId.ContentsFinderMenu)->Show();
        return 1;
    }
}
