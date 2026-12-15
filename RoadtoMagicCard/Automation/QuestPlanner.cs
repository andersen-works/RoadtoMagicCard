using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace RoadtoMagicCard.Automation;

/// <summary>Quests は未完了のクエスト（実行順）。Blocker が null でなければ自動では進められません。</summary>
internal sealed record QuestPlan(List<uint> Quests, string? Blocker)
{
    public bool Unlocked => Blocker == null && Quests.Count == 0;
}

/// <summary>NPCと対戦できるようになるまでに必要なクエストを、ゲームデータの前提条件から組み立てます。</summary>
internal sealed class QuestPlanner(
    ExcelSheet<TripleTriad> npcs,
    ExcelSheet<Quest> quests,
    Func<uint, bool> done,
    uint grandCompany)
{
    public QuestPlan ForNpc(uint tripleTriadId)
    {
        if (npcs.GetRowOrDefault(tripleTriadId) is not { } npc)
            return new QuestPlan([], "対戦データがありません");

        // Join が 2 なら「どれか1つ」、それ以外は「すべて」
        return Resolve(npc.PreviousQuest.Select(q => q.RowId), npc.PreviousQuestJoin == 2, []);
    }

    private QuestPlan Resolve(IEnumerable<uint> requirements, bool any, HashSet<uint> visiting)
    {
        var ids = requirements.Where(id => id != 0).ToList();
        if (ids.Count == 0 || (any && ids.Any(done)))
            return new QuestPlan([], null);

        if (any)
        {
            // 進められる中で一番短いもの。同数なら廃止された旧クエスト（ジャンル無し）を後回しにする
            var plans = ids.Select(id => (Id: id, Plan: Visit(id, visiting))).ToList();
            return plans
                .OrderBy(p => p.Plan.Blocker != null)
                .ThenBy(p => p.Plan.Quests.Count)
                .ThenBy(p => quests.GetRow(p.Id).JournalGenre.RowId == 0)
                .First().Plan;
        }

        var order = new List<uint>();
        foreach (var id in ids)
        {
            var plan = Visit(id, visiting);
            if (plan.Blocker != null)
                return plan;
            order.AddRange(plan.Quests.Except(order).ToList());
        }

        return new QuestPlan(order, null);
    }

    private QuestPlan Visit(uint id, HashSet<uint> visiting)
    {
        if (done(id))
            return new QuestPlan([], null);

        var quest = quests.GetRow(id);
        var name = quest.Name.ExtractText().TrimStart('', ' ');

        // ジャーナル区分 0 と 1 がメインクエスト
        if (quest.JournalGenre.ValueNullable is { RowId: not 0 } genre &&
            genre.JournalCategory.Value.JournalSection.RowId is 0 or 1)
            return Blocked($"メインクエスト「{name}」が未完了");
        if (quest.BeastTribe.RowId != 0)
            return Blocked($"友好部族クエスト「{name}」は友好度が必要");
        if (quest.GrandCompany.RowId != 0 && quest.GrandCompany.RowId != grandCompany)
            return Blocked($"「{name}」は別のグランドカンパニー用");

        var locks = quest.QuestLock.Select(q => q.RowId).Where(q => q != 0).ToList();
        if (locks.Count > 0 && (quest.QuestLockJoin == 1 ? locks.All(done) : locks.Any(done)))
            return Blocked($"「{name}」は受注できなくなっています");

        if (!visiting.Add(id))
            return Blocked($"「{name}」の前提条件が循環しています");
        var previous = Resolve(quest.PreviousQuest.Select(q => q.RowId), quest.PreviousQuestJoin == 2, visiting);
        visiting.Remove(id);

        return previous.Blocker != null ? previous : new QuestPlan([.. previous.Quests, id], null);
    }

    private static QuestPlan Blocked(string reason) => new([], reason);
}
