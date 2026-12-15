using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin;

namespace RoadtoMagicCard.Automation;

/// <summary>TextAdvance 側の ExternalTerritoryConfig と同じフィールド名にする必要があります。</summary>
public sealed class TextAdvanceConfig
{
    public bool? EnableQuestAccept = true;
    public bool? EnableQuestComplete = true;
    public bool? EnableCutsceneEsc = true;
    public bool? EnableCutsceneSkipConfirm = true;
    public bool? EnableTalkSkip = true;
}

internal static class Ipc
{
    private static IDalamudPluginInterface Pi => Plugin.PluginInterface;

    public static bool Loaded(string internalName) =>
        Pi.InstalledPlugins.Any(p => p.InternalName == internalName && p.IsLoaded);

    public static bool NavReady() => Pi.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady").InvokeFunc();

    public static bool MoveCloseTo(Vector3 destination, float range) =>
        Pi.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo")
            .InvokeFunc(destination, false, range);

    public static bool Moving() =>
        Pi.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress").InvokeFunc() ||
        Pi.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning").InvokeFunc();

    public static void StopMoving() => Quietly(() => Pi.GetIpcSubscriber<object>("vnavmesh.Path.Stop").InvokeAction());

    public static bool Teleport(uint aetheryte) =>
        Pi.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport").InvokeFunc(aetheryte, 0);

    public static void AbortTeleport() => Quietly(() => Pi.GetIpcSubscriber<object>("Lifestream.Abort").InvokeAction());

    public static bool DutyHasPath(uint territory) =>
        Pi.GetIpcSubscriber<uint, bool>("AutoDuty.ContentHasPath").InvokeFunc(territory);

    /// <summary>周回の間だけ AutoDuty の設定を一時的に上書きします（Pop で元に戻ります）。</summary>
    public static bool PushDutyOverrides(Dictionary<string, string> overrides) =>
        Pi.GetIpcSubscriber<object, bool>("AutoDuty.PushConfigOverrides").InvokeFunc(overrides);

    public static void PopDutyOverrides() =>
        Quietly(() => Pi.GetIpcSubscriber<bool>("AutoDuty.PopConfigOverrides").InvokeFunc());

    public static void RunDuty(uint territory) =>
        Pi.GetIpcSubscriber<uint, int, bool, object>("AutoDuty.Run").InvokeAction(territory, 1, true);

    public static bool DutyStopped() => Pi.GetIpcSubscriber<bool>("AutoDuty.IsStopped").InvokeFunc();

    public static void StopDuty() => Quietly(() => Pi.GetIpcSubscriber<object>("AutoDuty.Stop").InvokeAction());

    /// <summary>
    /// BossMod のプリセットを有効にします。Presets.SetActive を直接呼び（Get での存在確認はしません。
    /// BossModReborn では Get が当てにならないため）、だめなら AI.SetPreset を試します。結果はログに出します。
    /// </summary>
    public static bool SetBossModPreset(string name)
    {
        try
        {
            var ok = Pi.GetIpcSubscriber<string, bool>("BossMod.Presets.SetActive").InvokeFunc(name);
            var active = ActiveBossModPreset();
            Plugin.Log.Information($"[BossMod] Presets.SetActive(\"{name}\") = {ok}, 有効なプリセット = \"{active}\"");
            if (ok || active == name)
                return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "BossMod Presets.SetActive");
        }

        try
        {
            Pi.GetIpcSubscriber<string, object>("BossMod.AI.SetPreset").InvokeAction(name);
            Plugin.Log.Information($"[BossMod] AI.SetPreset(\"{name}\") を呼びました");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "BossMod AI.SetPreset");
            return false;
        }
    }

    public static string? ActiveBossModPreset()
    {
        try
        {
            return Pi.GetIpcSubscriber<string>("BossMod.Presets.GetActive").InvokeFunc();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>設定に合う BossMod / BossModReborn の内部名。どちらも有効でなければ null。Auto は Reborn を優先します。</summary>
    public static string? BossModName(BossModKind kind) => kind switch
    {
        BossModKind.BossMod => Loaded("BossMod") ? "BossMod" : null,
        BossModKind.Reborn => Loaded("BossModReborn") ? "BossModReborn" : null,
        _ => Loaded("BossModReborn") ? "BossModReborn" : Loaded("BossMod") ? "BossMod" : null,
    };

    /// <summary>プリセットの一時設定を上書きします（AutoDuty と同じ方法）。</summary>
    public static bool SetBossModStrategy(string preset, string module, string track, string value)
    {
        try
        {
            return Pi.GetIpcSubscriber<string, string, string, string, bool>("BossMod.Presets.AddTransientStrategy")
                .InvokeFunc(preset, module, track, value);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "BossMod strategy");
            return false;
        }
    }

    public static void ClearBossModPreset() =>
        Quietly(() => Pi.GetIpcSubscriber<bool>("BossMod.Presets.ClearActive").InvokeFunc());

    /// <summary>指定したクエスト1つだけを Questionable で進めます。対応していないクエストは false。</summary>
    public static bool StartQuest(uint questId) =>
        // Questionable のクエストIDは、ゲームデータの行ID から 65536 を引いた値
        Pi.GetIpcSubscriber<string, bool>("Questionable.StartSingleQuest").InvokeFunc((questId - 65536).ToString());

    public static bool QuestRunning() => Pi.GetIpcSubscriber<bool>("Questionable.IsRunning").InvokeFunc();

    public static void TextAdvance(bool enable) => Quietly(() =>
    {
        if (enable)
        {
            Pi.GetIpcSubscriber<string, TextAdvanceConfig, bool>("TextAdvance.EnableExternalControl")
                .InvokeFunc("RoadtoMagicCard", new TextAdvanceConfig());
        }
        else
        {
            Pi.GetIpcSubscriber<string, bool>("TextAdvance.DisableExternalControl").InvokeFunc("RoadtoMagicCard");
        }
    });

    /// <summary>後始末などで使用。相手のプラグインが無くても失敗しません。</summary>
    private static void Quietly(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug(ex, "IPC call failed");
        }
    }
}
