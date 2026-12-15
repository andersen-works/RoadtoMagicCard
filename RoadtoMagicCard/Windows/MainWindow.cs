using System;
using System.Collections;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RoadtoMagicCard.Automation;

namespace RoadtoMagicCard.Windows;

internal sealed class MainWindow : Window
{
    private readonly Plugin plugin;
    private bool missingOnly = true;

    private Configuration Config => plugin.Configuration;
    private CardCatalog Catalog => plugin.Catalog;

    public MainWindow(Plugin plugin) : base("Road to Magic Card##RoadtoMagicCard")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(520, 420),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public override void Draw()
    {
        if (!Plugin.ClientState.IsLoggedIn)
        {
            ImGui.Text("ログインしてください。");
            return;
        }

        using var tabs = ImRaii.TabBar("tabs");
        if (!tabs)
            return;

        Tab("進捗", DrawProgress);
        Tab("チェックリスト", DrawChecklist);
        Tab("カード一覧", DrawCards);
        Tab("設定", DrawSettings);
    }

    private static void Tab(string label, Action draw)
    {
        using var tab = ImRaii.TabItem(label);
        if (tab)
            draw();
    }

    private void DrawProgress()
    {
        var missing = Catalog.Missing.ToList();
        var owned = Catalog.Cards.Count - missing.Count;
        ImGui.ProgressBar((float)owned / Catalog.Cards.Count, new Vector2(-1, 0), $"{owned} / {Catalog.Cards.Count}（残り {missing.Count} 枚）");

        var mgpNeeded = missing
            .Where(c => Catalog.Route(c, Config) == AcquireRoute.Mgp)
            .Select(Catalog.DirectPurchase)
            .Where(e => e != null && e.Price <= Config.MaxDirectPrice)
            .Sum(e => (long)e!.Price);
        var mgp = CardCatalog.ItemCount(CardCatalog.MgpItemId);
        ImGui.TextWrapped($"MGP: 所持 {mgp:N0} / 直接交換に必要 {mgpNeeded:N0}（不足 {Math.Max(0, mgpNeeded - mgp):N0}、パック代は含まず）");

        var gemNeeded = missing.Where(c => Catalog.Route(c, Config) == AcquireRoute.Gem).Sum(c => CardCatalog.GemPurchase(c)?.Price ?? 0);
        var gems = CardCatalog.ItemCount(CardCatalog.GemItemId);
        ImGui.Text($"バイカラージェム: 所持 {gems:N0} / 必要 {gemNeeded:N0}（不足 {Math.Max(0, gemNeeded - gems):N0}）");

        ImGui.Separator();
        var runner = plugin.Runner;
        var tasks = plugin.Tasks;
        if (runner.Running)
        {
            if (ImGui.Button("停止", new Vector2(120, 0)))
                runner.Stop("停止しました。");
            ImGui.SameLine();
            ImGui.Text($"実行中: {runner.TaskName}");
        }
        else
        {
            Start("開始（すべて）", "すべて", tasks.All);
            ImGui.Text("工程ごとに開始:");
            Start("ダンジョン等", "コンテンツ周回", tasks.Duties);
            ImGui.SameLine();
            Start("ジェム交換", "ジェム交換", tasks.Gemstones);
            ImGui.SameLine();
            Start("MGP交換", "MGP交換", tasks.BuyCards);
            ImGui.SameLine();
            Start("パック", "パック開封", tasks.BuyPacks);
            ImGui.SameLine();
            Start("MGP稼ぎ", "MGP稼ぎ", tasks.EarnMgpOnly);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"所持MGPが {Config.MgpEarnTarget:N0} になるまで稼ぎます（設定タブで変更可）");
            Start("NPC対戦(準備)", "NPC対戦(準備)", tasks.PrepareNpcs);
            ImGui.SameLine();
            Start("NPC対戦", "NPC対戦", tasks.NpcCards);
            ImGui.SameLine();
            Start("登録", "カード登録", tasks.RegisterCards);
            if (missing.Count == 0)
                Start("マウントのクエストを受注", "クエスト", tasks.MountQuest);
        }

        ImGui.TextWrapped($"状態: {runner.Status}");
        ImGui.Separator();
        using var log = ImRaii.Child("log");
        if (log)
        {
            foreach (var message in runner.Messages)
                ImGui.TextWrapped(message);
        }
    }

    private void Start(string label, string name, Func<IEnumerator> routine)
    {
        if (ImGui.Button(label))
            plugin.Runner.Start(name, routine());
    }

    private void DrawChecklist()
    {
        var missing = Catalog.Missing.ToList();

        var routes = missing.Select(c => Catalog.Route(c, Config)).ToHashSet();
        Check("NPC対戦で入手できるカードを集める（ATTG）", !routes.Contains(AcquireRoute.Npc));
        Check("ダンジョン・討滅戦・レイドのカードを集める", !routes.Contains(AcquireRoute.Duty));
        Check("MGP交換・パックのカードを集める", !routes.Contains(AcquireRoute.Mgp) && !routes.Contains(AcquireRoute.Pack));
        Check("バイカラージェム交換のカードを集める", !routes.Contains(AcquireRoute.Gem));
        Check("残り（実績・クエスト・モブハント等、手動）を集める", missing.Count == 0);
        Check("アチーブメント「A Card in the Hand」を達成する（No.1～312）", missing.Count == 0);
        Check("ゴールドソーサー X:5.0 Y:6.7 で「カードコレクターへの贈り物」を完了する", CardCatalog.QuestDone(CardCatalog.MountQuestId));

        ImGui.Separator();
        ImGui.Text("使用するプラグイン");
        foreach (var name in new[] { "vnavmesh", "Lifestream", "TextAdvance", "AutoTripleTriadGrind", "Saucy", "AutoDuty", "AutoFateGrind" })
            Check(name, Ipc.Loaded(name));
    }

    /// <summary>ゲーム内の状態から自動判定する読み取り専用のチェック欄。</summary>
    private static void Check(string label, bool done)
    {
        using var disabled = ImRaii.Disabled();
        ImGui.Checkbox(label, ref done);
    }

    private void DrawCards()
    {
        ImGui.Checkbox("未所持のみ", ref missingOnly);
        using var child = ImRaii.Child("cards");
        if (!child)
            return;

        foreach (var card in Catalog.Cards)
        {
            var owned = CardCatalog.Owned(card);
            if (owned && missingOnly)
                continue;
            var route = Catalog.Route(card, Config) is { } r ? RouteName(r) : "手動";
            ImGui.TextWrapped($"{(owned ? "[済]" : "[未]")} No.{card.No} {card.Name} [{route}] — {card.SourceText}");
        }
    }

    private static string RouteName(AcquireRoute route) => route switch
    {
        AcquireRoute.Npc => "NPC対戦",
        AcquireRoute.Mgp => "MGP直接交換",
        AcquireRoute.Duty => "ダンジョン等の周回",
        AcquireRoute.Pack => "カードパック",
        AcquireRoute.Gem => "ジェム交換",
        _ => route.ToString(),
    };

    private void DrawPriority()
    {
        ImGui.Text("取得ルートの優先順（複数のルートがあるカードは、上にあるものを使います）");
        ImGui.Text($"1. {RouteName(AcquireRoute.Npc)}（固定）");

        // 実行中に対象が入れ替わらないように、並べ替えは停止中だけ
        using var disabled = ImRaii.Disabled(plugin.Runner.Running);
        var order = Config.Priority();
        for (var i = 0; i < order.Length; i++)
        {
            using var id = ImRaii.PushId(i);
            var move = 0;
            using (ImRaii.Disabled(i == 0))
            {
                if (ImGui.ArrowButton("up", ImGuiDir.Up))
                    move = -1;
            }

            ImGui.SameLine();
            using (ImRaii.Disabled(i == order.Length - 1))
            {
                if (ImGui.ArrowButton("down", ImGuiDir.Down))
                    move = 1;
            }

            ImGui.SameLine();
            ImGui.Text($"{i + 2}. {RouteName(order[i])}");

            if (move != 0)
            {
                (order[i], order[i + move]) = (order[i + move], order[i]);
                Config.RoutePriority = order;
                Config.Save();
            }
        }
    }

    private void DrawSettings()
    {
        DrawPriority();
        ImGui.Separator();

        ImGui.Text("MGPの稼ぎ方");
        if (ImGui.RadioButton("孤樹無援 / Out on a Limb（推奨）", Config.MgpMethod == MgpMethod.OutOnALimb))
            SetMethod(MgpMethod.OutOnALimb);
        if (ImGui.RadioButton("トリプルトライアドNPC連戦", Config.MgpMethod == MgpMethod.TripleTriad))
            SetMethod(MgpMethod.TripleTriad);

        var limb = Config.MgpMethod == MgpMethod.OutOnALimb;
        var spot = limb ? Config.LimbSpot : Config.TriadSpot;
        ImGui.TextWrapped(limb
            ? "筐体の目の前に立ち、筐体をターゲットして登録してください。"
            : "対戦するNPCの目の前に立ち、NPCをターゲットして登録してください（デッキはSaucy側の設定）。");
        ImGui.Text($"登録済み: {spot?.Name ?? "なし"}");
        if (ImGui.Button("ターゲット中の対象を稼ぎ場所に登録"))
            RegisterSpot(limb);

        var earn = Config.MgpEarnTarget;
        if (ImGui.InputInt("「MGP稼ぎ」の目標MGP", ref earn, 100000))
        {
            Config.MgpEarnTarget = Math.Max(0, earn);
            Config.Save();
        }

        ImGui.Separator();
        var price = Config.MaxDirectPrice;
        if (ImGui.InputInt("直接交換する1枚の上限MGP", ref price, 10000))
        {
            Config.MaxDirectPrice = Math.Max(0, price);
            Config.Save();
        }

        var batch = Config.PackBatchSize;
        if (ImGui.InputInt("パックを1回でまとめて買う個数", ref batch))
        {
            Config.PackBatchSize = Math.Clamp(batch, 1, 99);
            Config.Save();
        }

        var packs = Config.MaxPacksPerRun;
        if (ImGui.InputInt("1回の実行で開けるパックの上限", ref packs))
        {
            Config.MaxPacksPerRun = Math.Max(0, packs);
            Config.Save();
        }

        var runs = Config.MaxDutyRuns;
        if (ImGui.InputInt("コンテンツ周回の上限（0 = 出るまで）", ref runs))
        {
            Config.MaxDutyRuns = Math.Max(0, runs);
            Config.Save();
        }

        ImGui.Separator();
        ImGui.Text("AutoDuty にパスが無い討滅戦・レイド");
        var arena = Config.ArenaRunsEnabled;
        if (ImGui.Checkbox("自前で周回する（制限解除で1人突入、BossMod のプリセットで戦闘）", ref arena))
        {
            Config.ArenaRunsEnabled = arena;
            Config.Save();
        }

        ImGui.Text("戦闘に使うプラグイン");
        foreach (var (kind, label) in new[] { (BossModKind.Auto, "自動（BossModReborn を優先）"), (BossModKind.BossMod, "BossMod"), (BossModKind.Reborn, "BossModReborn") })
        {
            if (ImGui.RadioButton(label, Config.BossModKind == kind))
            {
                Config.BossModKind = kind;
                Config.Save();
            }
        }

        var preset = Config.DutyBossModPreset;
        if (ImGui.InputText("BossMod のプリセット名", ref preset, 64))
        {
            Config.DutyBossModPreset = preset.Trim();
            Config.Save();
        }

        var reborn = Config.DutyRebornPreset;
        if (ImGui.InputText("BossModReborn のプリセット名（攻撃するのは AutoDuty）", ref reborn, 64))
        {
            Config.DutyRebornPreset = reborn.Trim();
            Config.Save();
        }

        var timeout = Config.DutyTimeoutMinutes;
        if (ImGui.InputInt("1回の戦闘をあきらめるまでの分数", ref timeout))
        {
            Config.DutyTimeoutMinutes = Math.Clamp(timeout, 3, 120);
            Config.Save();
        }
    }

    private void SetMethod(MgpMethod method)
    {
        Config.MgpMethod = method;
        Config.Save();
    }

    private void RegisterSpot(bool limb)
    {
        var player = Plugin.Objects.LocalPlayer;
        var target = Plugin.Targets.Target;
        if (player == null || target == null)
        {
            Plugin.Chat.Print("[RTMC] 対象をターゲットしてください。");
            return;
        }

        var spot = new Spot
        {
            Territory = Plugin.ClientState.TerritoryType,
            X = player.Position.X,
            Y = player.Position.Y,
            Z = player.Position.Z,
            ObjectId = target.BaseId,
            Name = target.Name.TextValue,
        };
        if (limb)
            Config.LimbSpot = spot;
        else
            Config.TriadSpot = spot;
        Config.Save();
    }
}
