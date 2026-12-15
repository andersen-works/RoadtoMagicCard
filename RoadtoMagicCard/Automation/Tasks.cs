using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using PlayerState = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState;

namespace RoadtoMagicCard.Automation;

internal sealed class Tasks(Configuration config, CardCatalog catalog, Runner runner)
{
    private const uint GoldSaucer = 144;
    private const uint CardTraderId = 1010478;
    private static readonly Vector3 CardTraderPosition = new(-99.2f, -0.87f, 66.12f);

    public IEnumerator All()
    {
        yield return RegisterCards();
        foreach (var route in config.Priority())
        {
            yield return route switch
            {
                AcquireRoute.Mgp => BuyCards(),
                AcquireRoute.Duty => Duties(),
                AcquireRoute.Pack => BuyPacks(),
                _ => Gemstones(),
            };
        }

        // NPC対戦は手動開始で長時間待つため、実行は最後にする
        yield return PrepareNpcs();
        yield return NpcCards();
        if (!catalog.Missing.Any())
            yield return MountQuest();
    }

    /// <summary>所持品内の未登録カードを使用して登録します。</summary>
    public IEnumerator RegisterCards()
    {
        foreach (var card in catalog.Missing.ToList())
        {
            if (!catalog.CardItems.TryGetValue(card.Id, out var item) || CardCatalog.ItemCount(item) == 0)
                continue;

            runner.Status = $"カードを登録: {card.Name}";
            yield return Game.WaitFor(() => !Game.Busy, 600, "行動可能になるまでの待機");
            Game.UseItem(item);
            yield return Game.WaitFor(() => CardCatalog.Owned(card), 20, "カード登録");
            yield return Game.Delay(2);
        }
    }

    public IEnumerator Duties()
    {
        var targets = Targets(AcquireRoute.Duty);
        if (targets.Count == 0 || !Require("vnavmesh"))
            yield break;

        var autoDuty = Ipc.Loaded("AutoDuty");
        var conditions = Plugin.DataManager.GetExcelSheet<ContentFinderCondition>();
        foreach (var card in targets)
        {
            var options = card.Duties
                .Select(s => (Source: s, Row: conditions.GetRowOrDefault(s.RelatedId)))
                .Where(d => d.Row != null)
                .Select(d => new DutyTarget(
                    d.Row!.Value.RowId,
                    d.Row.Value.TerritoryType.RowId,
                    d.Row.Value.Name.ExtractText(),
                    d.Source.Type switch { "Trial" => "Trial", "Raid" => "Raid", _ => "Regular" }))
                .ToList();

            var withPath = autoDuty ? options.FirstOrDefault(d => Ipc.DutyHasPath(d.Territory)) : default;
            if (withPath.Territory != 0)
            {
                yield return AutoDutyRuns(card, withPath);
                continue;
            }

            // AutoDuty にパスが無い討滅戦・レイドは、自前の周回で回す（通常版を優先）
            var arena = options.FirstOrDefault(ArenaRuns.Supported);
            if (arena.Territory != 0 && config.ArenaRunsEnabled && ArenaRuns.BossModLoaded(config))
            {
                yield return ArenaLoop(card, arena);
                continue;
            }

            var reason = arena.Territory == 0
                ? "AutoDuty にパスが無いため手動です。"
                : !config.ArenaRunsEnabled
                    ? "AutoDuty にパスが無く、討滅戦・レイドの自前周回が設定でオフのため手動です。"
                    : "AutoDuty にパスが無く、BossMod（または BossModReborn）が無効のため手動です。";
            runner.Report($"No.{card.No} {card.Name}: {reason}");
        }

        Ipc.PopDutyOverrides();
    }

    /// <summary>AutoDuty にパスがあるコンテンツを、出るまで AutoDuty で周回します。</summary>
    private IEnumerator AutoDutyRuns(Card card, DutyTarget duty)
    {
        runner.OnExit(Ipc.PopDutyOverrides);
        var shortRuns = 0;
        for (var run = 1; !CardCatalog.Owned(card); run++)
        {
            if (config.MaxDutyRuns > 0 && run > config.MaxDutyRuns)
            {
                runner.Report($"No.{card.No} {card.Name}: 周回上限に達しました。");
                break;
            }

            if (Game.FreeSlots() < 5)
                throw new InvalidOperationException("所持品の空きが少ないため停止します。");

            runner.Status = $"{duty.Name} を周回中（{run}回目、目当て: {card.Name}）";
            yield return Game.WaitFor(() => !Game.Busy, 600, "行動可能になるまでの待機");
            var started = DateTime.UtcNow;
            runner.OnExit(Ipc.StopDuty);

            // AutoDuty は周回が止まるたびに一時設定を元へ戻すため、毎回かけ直す。
            // 制限解除（Unrestricted Party）で1人突入する。
            Ipc.PopDutyOverrides();
            if (!Ipc.PushDutyOverrides(new Dictionary<string, string> { ["Meta.Unsynced"] = "true", ["Meta.DutyModeEnum"] = duty.Mode }))
            {
                runner.Report($"No.{card.No} {card.Name}: AutoDuty の設定を制限解除に切り替えられないためスキップします。");
                break;
            }

            Plugin.Log.Information($"[周回] {duty.Name} territory={duty.Territory} mode={duty.Mode} run={run}");
            Ipc.RunDuty(duty.Territory);
            yield return Game.Delay(15);
            Plugin.Log.Information($"[周回] 開始15秒後 stopped={Ipc.DutyStopped()} territory={Plugin.ClientState.TerritoryType}");
            yield return Game.WaitFor(() => Ipc.DutyStopped() && !Game.Busy, 3600, "コンテンツ周回");
            Plugin.Log.Information($"[周回] 終了 所要={(DateTime.UtcNow - started).TotalSeconds:0}秒 territory={Plugin.ClientState.TerritoryType}");

            // 突入に失敗し続ける状態で回し続けないための保険
            shortRuns = (DateTime.UtcNow - started).TotalSeconds < 60 ? shortRuns + 1 : 0;
            if (shortRuns >= 3)
            {
                runner.Report($"No.{card.No} {card.Name}: {duty.Name} に突入できません。制限解除に対応していないコンテンツかもしれません。手動で確認してください。");
                break;
            }

            yield return Game.Delay(3);
            yield return RegisterCards();
        }

        Ipc.PopDutyOverrides();
    }

    /// <summary>AutoDuty にパスが無い討滅戦・レイドを、出るまで自前で周回します。</summary>
    private IEnumerator ArenaLoop(Card card, DutyTarget duty)
    {
        if (!catalog.CardItems.TryGetValue(card.Id, out var cardItem))
        {
            runner.Report($"No.{card.No} {card.Name}: カードのアイテムが特定できないため手動です。");
            yield break;
        }

        runner.Report($"No.{card.No} {card.Name}: AutoDuty にパスが無いため、{duty.Name} を自前で周回します（制限解除・BossMod）。");
        var arena = new ArenaRuns(config, runner);
        var failures = 0;
        for (var run = 1; !CardCatalog.Owned(card); run++)
        {
            if (config.MaxDutyRuns > 0 && run > config.MaxDutyRuns)
            {
                runner.Report($"No.{card.No} {card.Name}: 周回上限に達しました。");
                break;
            }

            if (Game.FreeSlots() < 5)
                throw new InvalidOperationException("所持品の空きが少ないため停止します。");

            runner.Status = $"{duty.Name} を周回中（{run}回目、目当て: {card.Name}）";
            yield return Game.WaitFor(() => !Game.Busy, 600, "行動可能になるまでの待機");
            Plugin.Log.Information($"[周回/自前] {duty.Name} cfc={duty.Cfc} territory={duty.Territory} run={run}");
            yield return arena.Run(card, duty, cardItem);

            switch (arena.Result)
            {
                case ArenaRuns.RunResult.Fatal:
                    yield break;
                case ArenaRuns.RunResult.NoEntry or ArenaRuns.RunResult.NotCleared:
                    // 突入や撃破に3回続けて失敗したら、このカードは諦める
                    if (++failures >= 3)
                    {
                        runner.Report($"No.{card.No} {card.Name}: {duty.Name} を3回続けてクリアできませんでした。手動で確認してください。");
                        yield break;
                    }

                    break;
                default:
                    failures = 0;
                    break;
            }

            yield return Game.Delay(3);
            yield return RegisterCards();
        }
    }

    public IEnumerator Gemstones()
    {
        var targets = Targets(AcquireRoute.Gem);
        if (targets.Count == 0 || !Require("AutoFateGrind", "vnavmesh", "Lifestream"))
            yield break;

        foreach (var card in targets)
        {
            var (territory, price) = CardCatalog.GemPurchase(card)!.Value;
            if (!catalog.CardItems.TryGetValue(card.Id, out var item))
                continue;

            if (CardCatalog.ItemCount(item) == 0)
            {
                if (CardCatalog.ItemCount(CardCatalog.GemItemId) < price)
                {
                    runner.OnExit(StopFates);
                    Command("/afg start");
                    while (CardCatalog.ItemCount(CardCatalog.GemItemId) < price)
                    {
                        runner.Status = $"FATEでバイカラージェムを収集中 {CardCatalog.ItemCount(CardCatalog.GemItemId)}/{price}";
                        yield return null;
                    }

                    StopFates();
                    yield return Game.Delay(5);
                }

                var vendor = FindGemVendor(territory, item);
                if (vendor == null)
                {
                    runner.Report($"No.{card.No} {card.Name}: 交換NPCを特定できないため手動で交換してください。");
                    continue;
                }

                runner.Status = $"ジェム交換: {card.Name}";
                yield return Buy(territory, vendor.Value.Npc, vendor.Value.Position, item, CardCatalog.GemItemId);
            }

            yield return RegisterCards();
        }
    }

    private static (uint Npc, Vector3 Position)? FindGemVendor(uint territory, uint itemId)
    {
        var shops = Plugin.DataManager.GetExcelSheet<SpecialShop>()
            .Where(s => s.Item.Any(e => e.ReceiveItems[0].Item.RowId == itemId))
            .Select(s => s.RowId)
            .ToHashSet();
        var fateShops = Plugin.DataManager.GetExcelSheet<FateShop>();

        var bg = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRow(territory).Bg.ExtractText();
        var file = Plugin.DataManager.GetFile<LgbFile>($"bg/{bg[..bg.LastIndexOf('/')]}/planevent.lgb");
        if (file == null)
            return null;

        foreach (var layer in file.Layers)
        {
            foreach (var instance in layer.InstanceObjects)
            {
                if (instance.Object is not LayerCommon.ENPCInstanceObject npc)
                    continue;
                var id = npc.ParentData.ParentData.BaseId;
                if (fateShops.GetRowOrDefault(id) is not { } fateShop || !fateShop.SpecialShop.Any(s => shops.Contains(s.RowId)))
                    continue;
                var t = instance.Transform.Translation;
                return (id, new Vector3(t.X, t.Y, t.Z));
            }
        }

        return null;
    }

    /// <summary>未所持で、このルートで取ることになっているカード。</summary>
    private List<Card> Targets(AcquireRoute route) =>
        catalog.Missing.Where(c => catalog.Route(c, config) == route).ToList();

    public IEnumerator BuyCards()
    {
        var targets = Targets(AcquireRoute.Mgp)
            .OrderBy(c => catalog.DirectPurchase(c)!.Price)
            .ToList();
        if (targets.Count == 0 || !Require("vnavmesh", "Lifestream"))
            yield break;

        foreach (var card in targets)
        {
            var entry = catalog.DirectPurchase(card)!;
            if (CardCatalog.ItemCount(entry.ItemId) == 0)
            {
                if (entry.Price > config.MaxDirectPrice)
                {
                    runner.Report($"No.{card.No} {card.Name}: {entry.Price:N0} MGP は購入上限を超えるためスキップします。");
                    continue;
                }

                if (!CardCatalog.QuestDone(entry.QuestId))
                {
                    runner.Report($"No.{card.No} {card.Name}: 交換所の解放クエストが未完了です。");
                    continue;
                }

                yield return EarnMgp(entry.Price);
                if (CardCatalog.ItemCount(CardCatalog.MgpItemId) < entry.Price)
                    yield break;
                runner.Status = $"MGP交換: {card.Name}";
                yield return BuyWithMgp(entry.ItemId);
            }

            yield return RegisterCards();
        }
    }

    public IEnumerator BuyPacks()
    {
        var packs = Targets(AcquireRoute.Pack).Select(c => catalog.Pack(c)!).DistinctBy(p => p.ItemId).ToList();
        if (packs.Count == 0 || !Require("vnavmesh", "Lifestream"))
            yield break;

        var opened = 0;
        foreach (var pack in packs)
        {
            if (!CardCatalog.QuestDone(pack.QuestId))
            {
                runner.Report("解放クエストが未完了のパックがあります。");
                continue;
            }

            while (Targets(AcquireRoute.Pack).Any(c => catalog.Pack(c)!.ItemId == pack.ItemId))
            {
                if (opened >= config.MaxPacksPerRun)
                {
                    runner.Report($"パック開封の上限（{config.MaxPacksPerRun}個）に達しました。");
                    yield break;
                }

                if (Game.FreeSlots() < 3)
                    throw new InvalidOperationException("所持品の空きが少ないため停止します。重複カードを整理してください。");

                // 手持ちのパックが無ければ、指定個数をまとめて買う（上限と所持品の空きも考慮）
                if (CardCatalog.ItemCount(pack.ItemId) == 0)
                {
                    var batch = Math.Max(1, Math.Min(config.PackBatchSize, config.MaxPacksPerRun - opened));
                    yield return EarnMgp(pack.Price * batch);

                    // 稼ぎきれなかった場合も、買える分だけは買う
                    batch = Math.Min(batch, CardCatalog.ItemCount(CardCatalog.MgpItemId) / pack.Price);
                    if (batch < 1)
                        yield break;
                    runner.Status = $"パックを{batch}個購入（開封済み {opened}個）";
                    yield return Buy(GoldSaucer, CardTraderId, CardTraderPosition, pack.ItemId, CardCatalog.MgpItemId, batch);
                }

                var before = CardCatalog.ItemCount(pack.ItemId);
                yield return Game.WaitFor(() => !Game.Busy, 60, "行動可能になるまでの待機");
                Game.UseItem(pack.ItemId);
                yield return Game.WaitFor(() => CardCatalog.ItemCount(pack.ItemId) < before, 20, "パック開封");
                opened++;
                yield return Game.Delay(3);
                yield return RegisterCards();
            }
        }
    }

    private IEnumerator BuyWithMgp(uint itemId) =>
        Buy(GoldSaucer, CardTraderId, CardTraderPosition, itemId, CardCatalog.MgpItemId);

    private IEnumerator Buy(uint territory, uint npc, Vector3 position, uint itemId, uint currency, int quantity = 1)
    {
        yield return Game.TravelTo(runner, territory, position);
        var items = CardCatalog.ItemCount(itemId);
        var money = CardCatalog.ItemCount(currency);

        runner.OnExit(CloseShop);
        Game.Interact(npc);
        yield return Game.WaitFor(() => Game.IsOpen("SelectIconString") || Game.IsOpen("ShopExchangeCurrency"), 15, "交換窓口");
        if (Game.IsOpen("SelectIconString"))
            Game.SelectIcon(0);
        yield return Game.WaitFor(() => Game.IsOpen("ShopExchangeCurrency"), 15, "交換画面");
        yield return Game.Delay(1);

        if (!Game.Buy(itemId, quantity))
            throw new InvalidOperationException("交換画面に目的の品がありません（未解放の可能性）。");
        yield return Game.Delay(1);
        Game.ConfirmPurchase();
        yield return Game.WaitFor(
            () => CardCatalog.ItemCount(itemId) >= items + quantity && CardCatalog.ItemCount(currency) < money,
            15,
            "交換");
        yield return Game.Delay(1);
        CloseShop();
        yield return Game.WaitFor(() => !Game.Busy, 15, "交換画面を閉じる");
    }

    /// <summary>設定の目標MGPに達するまで、MGPだけを稼ぎます。</summary>
    public IEnumerator EarnMgpOnly() => EarnMgp(config.MgpEarnTarget);

    /// <summary>MGPが target 以上になるまで Saucy で稼ぎます。</summary>
    private IEnumerator EarnMgp(int target)
    {
        if (CardCatalog.ItemCount(CardCatalog.MgpItemId) >= target)
            yield break;

        var limb = config.MgpMethod == MgpMethod.OutOnALimb;
        var spot = limb ? config.LimbSpot : config.TriadSpot;
        if (spot == null)
        {
            runner.Report("MGPが不足しています。設定タブで稼ぎ場所を登録してください。");
            yield break;
        }

        if (!Require("Saucy", "vnavmesh", "Lifestream"))
            yield break;

        yield return Game.TravelTo(runner, spot.Territory, spot.Position());
        runner.OnExit(StopSaucy);

        if (limb)
        {
            Command("/saucy");
            runner.Report("Saucy の画面で「Out on a Limb」をオンにしてください。目標MGPに達すると自動で停止します。");
        }
        else
        {
            Command("/saucy tt play 999");
            Command("/saucy tt go");
        }

        var idleSince = DateTime.UtcNow;
        while (CardCatalog.ItemCount(CardCatalog.MgpItemId) < target)
        {
            runner.Status = $"MGP稼ぎ中 {CardCatalog.ItemCount(CardCatalog.MgpItemId):N0}/{target:N0}";

            // トリプルトライアドは、対戦も会話もしていない状態が続いたら話しかけ直す
            if (!limb)
            {
                if (Game.Busy || Game.IsOpen("TripleTriad") || Game.IsOpen("TripleTriadRequest") || Game.IsOpen("TripleTriadResult"))
                {
                    idleSince = DateTime.UtcNow;
                }
                else if ((DateTime.UtcNow - idleSince).TotalSeconds > 5)
                {
                    Game.Interact(spot.ObjectId);
                    idleSince = DateTime.UtcNow;
                }
            }

            yield return null;
        }

        StopSaucy();
        yield return Game.WaitFor(() => !Game.Busy, 300, "ミニゲームの終了");
    }

    /// <summary>未所持カードの対戦NPCを解放するクエストを、Questionable で順に進めます。</summary>
    public unsafe IEnumerator PrepareNpcs()
    {
        var planner = new QuestPlanner(
            Plugin.DataManager.GetExcelSheet<TripleTriad>(),
            Plugin.DataManager.GetExcelSheet<Quest>(),
            CardCatalog.QuestDone,
            PlayerState.Instance()->GrandCompany);
        return PrepareNpcs(planner);
    }

    private IEnumerator PrepareNpcs(QuestPlanner planner)
    {
        // カードごとに、解放済みのNPCがいなければ、残りクエストが一番少ないNPCを選ぶ
        var targets = new Dictionary<uint, (string Name, List<Card> Cards)>();
        var blocked = new Dictionary<string, int>();
        foreach (var card in catalog.Missing.Where(c => c.HasNpc))
        {
            var options = card.Npcs.Select(n => (Npc: n, Plan: planner.ForNpc(n.RelatedId))).ToList();
            if (options.Any(o => o.Plan.Unlocked))
                continue;

            var possible = options.Where(o => o.Plan.Blocker == null).OrderBy(o => o.Plan.Quests.Count).ToList();
            if (possible.Count == 0)
            {
                var reason = $"{options[0].Npc.Text}: {options[0].Plan.Blocker}";
                blocked[reason] = blocked.GetValueOrDefault(reason) + 1;
                continue;
            }

            var npc = possible[0].Npc;
            if (!targets.ContainsKey(npc.RelatedId))
                targets[npc.RelatedId] = (npc.Text, []);
            targets[npc.RelatedId].Cards.Add(card);
        }

        foreach (var (reason, count) in blocked)
            runner.Report($"手動で解放してください（カード{count}枚） {reason}");

        if (targets.Count == 0)
        {
            runner.Report("自動で解放できるNPCはありません。");
            yield break;
        }

        if (!Require("Questionable", "vnavmesh", "Lifestream", "TextAdvance"))
            yield break;

        var quests = Plugin.DataManager.GetExcelSheet<Quest>();
        var failed = new HashSet<uint>();
        var unlocked = 0;
        foreach (var (id, target) in targets.OrderBy(t => planner.ForNpc(t.Key).Quests.Count).ToList())
        {
            // 先に進めたクエストで状況が変わるため、組み直す
            var plan = planner.ForNpc(id);
            foreach (var quest in plan.Quests)
            {
                if (failed.Contains(quest))
                    break;

                var name = quests.GetRow(quest).Name.ExtractText().TrimStart('', ' ');
                runner.Status = $"{target.Name} の解放: 「{name}」（このNPCは残り{planner.ForNpc(id).Quests.Count}個）";
                yield return RunQuest(quest, name);
                if (!CardCatalog.QuestDone(quest))
                {
                    failed.Add(quest);
                    break;
                }
            }

            if (planner.ForNpc(id).Unlocked)
                unlocked++;
            else
                runner.Report($"{target.Name} は解放できませんでした。手動で確認してください。");
        }

        runner.Report($"NPC対戦の準備: {targets.Count}人中{unlocked}人を解放しました。");
    }

    /// <summary>クエストを1つ実行します。失敗した場合は理由を表示して戻ります。</summary>
    private IEnumerator RunQuest(uint questId, string name)
    {
        yield return Game.WaitFor(() => !Game.Busy && !Ipc.QuestRunning(), 600, "行動可能になるまでの待機");
        runner.OnExit(StopQuestionable);
        if (!Ipc.StartQuest(questId))
        {
            runner.Report($"「{name}」は Questionable が対応していないため手動です。");
            yield break;
        }

        Plugin.Log.Information($"[準備] 開始 {name} quest={questId}");
        var started = DateTime.UtcNow;
        var lastRunning = started;
        while (!CardCatalog.QuestDone(questId))
        {
            if (Ipc.QuestRunning() || Game.Busy)
                lastRunning = DateTime.UtcNow;

            if ((DateTime.UtcNow - lastRunning).TotalSeconds > 15)
            {
                runner.Report($"「{name}」の途中で Questionable が停止しました（レベルや受注条件を確認してください）。");
                yield break;
            }

            if ((DateTime.UtcNow - started).TotalMinutes > 30)
            {
                StopQuestionable();
                runner.Report($"「{name}」が30分で終わらないため中断しました。");
                yield break;
            }

            yield return null;
        }

        // 完了演出が終わって Questionable が止まるまで少し待つ
        yield return Game.Delay(5);
        if (Ipc.QuestRunning())
            StopQuestionable();
        yield return Game.WaitFor(() => !Game.Busy, 300, "クエスト完了");
    }

    public IEnumerator NpcCards()
    {
        var count = catalog.Missing.Count(c => c.HasNpc);
        if (count == 0 || !Require("AutoTripleTriadGrind"))
            yield break;

        Command("/attg");
        runner.Report($"NPC対戦で入手できる未所持カードが {count} 枚あります。ATTG の画面で開始してください。");
        while (catalog.Missing.Any(c => c.HasNpc))
        {
            runner.Status = $"ATTGでの収集待ち（残り {catalog.Missing.Count(c => c.HasNpc)} 枚）";
            yield return Game.Delay(5);
        }
    }

    public IEnumerator MountQuest()
    {
        if (CardCatalog.QuestDone(CardCatalog.MountQuestId) || !Require("vnavmesh", "Lifestream", "TextAdvance"))
            yield break;

        var quest = Plugin.DataManager.GetExcelSheet<Quest>().GetRow(CardCatalog.MountQuestId);
        var location = quest.IssuerLocation.Value;
        runner.Status = "クエストを受注しに移動中";
        yield return Game.TravelTo(runner, GoldSaucer, new Vector3(location.X, location.Y, location.Z));

        runner.OnExit(ReleaseTextAdvance);
        Ipc.TextAdvance(true);
        Game.Interact(quest.IssuerStart.RowId);
        yield return Game.Delay(5);
        yield return Game.WaitFor(() => !Game.Busy, 300, "クエスト受注");
        runner.Report("クエストNPCに話しかけました。受注を確認し、カードスクウェア入口の目的地で完了してください。");
    }

    private bool Require(params string[] plugins)
    {
        var missing = plugins.Where(p => !Ipc.Loaded(p)).ToList();
        if (missing.Count == 0)
            return true;
        runner.Report($"必要なプラグインが無効です: {string.Join(", ", missing)}（この工程はスキップ）");
        return false;
    }

    private static void Command(string command) => Plugin.CommandManager.ProcessCommand(command);

    private static void StopFates() => Command("/afg stop");

    private static void StopSaucy() => Command("/saucy stop");

    private static void StopQuestionable() => Command("/qst stop");

    private static void CloseShop() => Game.Close("ShopExchangeCurrency");

    private static void ReleaseTextAdvance() => Ipc.TextAdvance(false);
}
