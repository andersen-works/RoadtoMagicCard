using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using RoadtoMagicCard.Automation;

namespace RoadtoMagicCard;

/// <summary>
/// 進捗（所持カード・未所持カードのルート・MGP・実行状態）を status.json に書き出し、
/// Claude Code など外部ツールから読めるようにします。読み取り専用で、ゲームには何も送りません。
/// 出力先: プラグイン設定フォルダ（%APPDATA%\XIVLauncher\pluginConfigs\RoadtoMagicCard\status.キャラ名@ワールド.json）
/// キャラクターごとにファイルを分けるので、複数クライアントを同時に動かしても上書きし合いません。
/// </summary>
internal sealed class StatusExporter : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly Configuration config;
    private readonly CardCatalog catalog;
    private readonly Runner runner;
    private DateTime lastWrite = DateTime.MinValue;

    /// <summary>現在のキャラクターの書き出し先。ログイン前は status.json。</summary>
    public string FilePath
    {
        get
        {
            var name = "status.json";
            if (Plugin.Objects.LocalPlayer is { } p)
            {
                var id = $"{p.Name.TextValue}@{p.HomeWorld.Value.Name}";
                foreach (var c in Path.GetInvalidFileNameChars())
                    id = id.Replace(c, '_');
                name = $"status.{id}.json";
            }
            return Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), name);
        }
    }

    public StatusExporter(Configuration config, CardCatalog catalog, Runner runner)
    {
        this.config = config;
        this.catalog = catalog;
        this.runner = runner;
        Plugin.Framework.Update += Tick;
    }

    private void Tick(IFramework framework)
    {
        if (DateTime.UtcNow - lastWrite < Interval)
            return;

        Write();
    }

    /// <summary>今すぐ書き出します。失敗してもゲームの動作には影響させません。</summary>
    public bool Write()
    {
        lastWrite = DateTime.UtcNow;
        if (!Plugin.ClientState.IsLoggedIn || Plugin.Objects.LocalPlayer == null)
            return false;

        try
        {
            var json = JsonSerializer.Serialize(Build(), JsonOptions);
            var path = FilePath;
            var temp = path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, true);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "status.json の書き出しに失敗しました");
            return false;
        }
    }

    private unsafe object Build()
    {
        var missing = catalog.Missing.ToList();
        var player = Plugin.Objects.LocalPlayer is { } p
            ? new { Name = p.Name.TextValue, World = p.HomeWorld.Value.Name.ToString() }
            : null;
        var mgp = CardCatalog.ItemCount(CardCatalog.MgpItemId);
        var gems = CardCatalog.ItemCount(CardCatalog.GemItemId);

        var emptySlots = 0;
        var inventory = InventoryManager.Instance();
        foreach (var type in new[] { InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4 })
        {
            var container = inventory->GetInventoryContainer(type);
            if (container == null)
                continue;
            for (var i = 0; i < container->Size; i++)
            {
                if (container->GetInventorySlot(i)->ItemId == 0)
                    emptySlots++;
            }
        }

        var cards = missing.Select(card =>
        {
            var route = catalog.Route(card, config);
            var direct = catalog.DirectPurchase(card);
            var pack = catalog.Pack(card);
            var gem = CardCatalog.GemPurchase(card);
            return new
            {
                card.No,
                card.Name,
                Route = route?.ToString() ?? "Manual",
                DirectPriceMgp = direct?.Price,
                OverMaxDirectPrice = direct != null && direct.Price > config.MaxDirectPrice,
                ShopUnlocked = direct == null || CardCatalog.QuestDone(direct.QuestId),
                PackItemId = pack?.ItemId,
                GemPrice = gem?.Price,
                Sources = card.Sources.Select(s => $"{s.Type}: {s.Text}").ToList(),
            };
        }).ToList();

        var byRoute = cards.GroupBy(c => c.Route).ToDictionary(g => g.Key, g => g.Count());
        // 実際に MGP を使うものだけ合計する。
        // 上限超えは自動では買わない。交換品を所持済み（未登録）のカードも MGP を使わない。
        var directTotal = missing
            .Where(c => catalog.Route(c, config) == AcquireRoute.Mgp)
            .Select(c => catalog.DirectPurchase(c)!)
            .Where(d => d.Price <= config.MaxDirectPrice && CardCatalog.ItemCount(d.ItemId) == 0)
            .Sum(d => d.Price);
        var gemTotal = cards.Where(c => c.Route == nameof(AcquireRoute.Gem)).Sum(c => c.GemPrice ?? 0);

        return new
        {
            UpdatedAt = DateTimeOffset.Now,
            Character = player,
            Cards = new
            {
                Total = catalog.Cards.Count,
                Owned = catalog.Cards.Count - missing.Count,
                Missing = missing.Count,
                MissingByRoute = byRoute,
            },
            Resources = new
            {
                Mgp = mgp,
                MgpNeededForDirectPurchases = directTotal,
                Gemstones = gems,
                GemstonesNeeded = gemTotal,
                FreeInventorySlots = emptySlots,
            },
            Runner = new
            {
                runner.Running,
                runner.TaskName,
                runner.Status,
                RecentMessages = runner.Messages.TakeLast(20).ToList(),
            },
            Settings = new
            {
                config.MaxDirectPrice,
                config.MaxPacksPerRun,
                config.PackBatchSize,
                config.MaxDutyRuns,
                RoutePriority = config.Priority().Select(r => r.ToString()).ToList(),
            },
            MissingCards = cards,
        };
    }

    public void Dispose() => Plugin.Framework.Update -= Tick;
}
