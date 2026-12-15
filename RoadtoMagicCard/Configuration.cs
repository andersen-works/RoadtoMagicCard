using System;
using System.Linq;
using System.Numerics;
using Dalamud.Configuration;

namespace RoadtoMagicCard;

public enum MgpMethod
{
    OutOnALimb,
    TripleTriad,
}

/// <summary>自前の周回で戦闘に使う BossMod の種類。Auto は読み込まれている方を使います。</summary>
public enum BossModKind
{
    Auto,
    BossMod,
    Reborn,
}

/// <summary>カードの取得ルート。Npc は常に最優先で、残りは設定の順に選びます。</summary>
public enum AcquireRoute
{
    Npc,
    Mgp,
    Duty,
    Pack,
    Gem,
}

[Serializable]
public sealed class Spot
{
    public uint Territory { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public uint ObjectId { get; set; }
    public string Name { get; set; } = string.Empty;

    public Vector3 Position() => new(X, Y, Z);
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    public MgpMethod MgpMethod { get; set; } = MgpMethod.OutOnALimb;
    public Spot? LimbSpot { get; set; }
    public Spot? TriadSpot { get; set; }

    public int MaxDirectPrice { get; set; } = 100_000;
    public int MaxPacksPerRun { get; set; } = 50;

    /// <summary>「MGP稼ぎ」ボタンで目指す所持MGP。</summary>
    public int MgpEarnTarget { get; set; } = 1_000_000;

    /// <summary>パックを1回の交換でまとめて買う個数。</summary>
    public int PackBatchSize { get; set; } = 5;

    /// <summary>0 は無制限（出るまで周回）。</summary>
    public int MaxDutyRuns { get; set; }

    /// <summary>AutoDuty にパスが無い討滅戦・レイドを、自前の周回で回すか。</summary>
    public bool ArenaRunsEnabled { get; set; } = true;

    /// <summary>自前の周回で戦闘に使う BossMod のプリセット名（AutoDuty が作るもの）。</summary>
    public string DutyBossModPreset { get; set; } = "AutoDuty";

    /// <summary>BossModReborn で戦闘に使うプリセット名。標準（Default）は攻撃のモジュールが入っていないため、AutoDuty が作るものを使います。</summary>
    public string DutyRebornPreset { get; set; } = "AutoDuty";

    /// <summary>自前の周回で使う BossMod の種類（どちらも IPC は同じ名前なので、有効な方を使えます）。</summary>
    public BossModKind BossModKind { get; set; } = BossModKind.Auto;

    /// <summary>自前の周回で、1回の戦闘をあきらめるまでの分数。</summary>
    public int DutyTimeoutMinutes { get; set; } = 20;

    private static readonly AcquireRoute[] DefaultPriority =
        [AcquireRoute.Mgp, AcquireRoute.Duty, AcquireRoute.Pack, AcquireRoute.Gem];

    /// <summary>NPC対戦以外の取得ルートの優先順（先頭が最優先）。配列なのは、読み込み時に既定値へ追記されないようにするため。</summary>
    public AcquireRoute[] RoutePriority { get; set; } = DefaultPriority;

    /// <summary>保存値に欠けや重複があっても、全ルートが1回ずつ並ぶようにした優先順。</summary>
    public AcquireRoute[] Priority() => RoutePriority
        .Concat(DefaultPriority)
        .Where(r => r != AcquireRoute.Npc)
        .Distinct()
        .ToArray();

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
