using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

namespace RoadtoMagicCard;

internal sealed record CardSource(string Type, string Text, uint RelatedId);

internal sealed record Card(uint Id, int No, string Name, List<CardSource> Sources)
{
    public bool HasNpc => Npcs.Any();

    /// <summary>対戦で入手できるNPC。RelatedId は TripleTriad シートの行ID。</summary>
    public IEnumerable<CardSource> Npcs => Sources.Where(s => s.Type == "NPC");

    public IEnumerable<CardSource> Duties =>
        Sources.Where(s => s.Type is "Dungeon" or "Trial" or "Raid" && s.RelatedId != 0);

    public string SourceText => string.Join(" / ", Sources.Select(s => $"{s.Type}: {s.Text}"));
}

internal sealed record ShopEntry(uint ItemId, int Price, uint QuestId);

/// <summary>カード一覧（FFXIV Collect 由来）と、ゲームデータ側の価格・アイテムID。</summary>
internal sealed class CardCatalog
{
    public const uint MgpItemId = 29;
    public const uint GemItemId = 26807;
    public const uint MountQuestId = 69617;
    private const uint CardShopId = 1769545;
    private const uint CardItemAction = 3357;

    public IReadOnlyList<Card> Cards { get; }

    /// <summary>カードID → カードのアイテムID。</summary>
    public Dictionary<uint, uint> CardItems { get; } = new();

    /// <summary>MGP交換所の商品（アイテムIDがキー）。</summary>
    public Dictionary<uint, ShopEntry> MgpShop { get; } = new();

    public CardCatalog()
    {
        using var stream = typeof(CardCatalog).Assembly.GetManifestResourceStream("cards.json")!;
        Cards = JsonSerializer.Deserialize<List<Card>>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        foreach (var item in Plugin.DataManager.GetExcelSheet<Item>())
        {
            if (item.ItemAction.ValueNullable is { } action && action.Action.RowId == CardItemAction)
                CardItems[action.Data[0]] = item.RowId;
        }

        foreach (var entry in Plugin.DataManager.GetExcelSheet<SpecialShop>().GetRow(CardShopId).Item)
        {
            var itemId = entry.ReceiveItems[0].Item.RowId;
            if (itemId != 0)
                MgpShop[itemId] = new ShopEntry(itemId, (int)entry.ItemCosts[0].CurrencyCost, entry.Quest.RowId);
        }
    }

    public static unsafe bool Owned(Card card) => UIState.Instance()->IsTripleTriadCardUnlocked((ushort)card.Id);

    public static unsafe int ItemCount(uint itemId) => InventoryManager.Instance()->GetInventoryItemCount(itemId);

    public IEnumerable<Card> Missing => Cards.Where(c => !Owned(c));

    public ShopEntry? DirectPurchase(Card card) =>
        CardItems.TryGetValue(card.Id, out var item) && MgpShop.TryGetValue(item, out var entry) ? entry : null;

    /// <summary>このカードが出る、MGPで買えるパック（安い順の先頭）。</summary>
    public ShopEntry? Pack(Card card) => card.Sources
        .Select(s => s.Text switch
        {
            "Bronze Triad Card" => 10128u,
            "Silver Triad Card" => 10129u,
            "Gold Triad Card" => 10130u,
            "Mythril Triad Card" => 13380u,
            "Imperial Triad Card" => 17702u,
            "Dream Triad Card" => 28652u,
            _ => 0u,
        })
        .Where(MgpShop.ContainsKey)
        .Select(id => MgpShop[id])
        .OrderBy(e => e.Price)
        .FirstOrDefault();

    /// <summary>バイカラージェム交換の情報（テキストは "NPC - 町 (エリア) - 60 Bicolor Gemstones" 形式）。</summary>
    public static (uint Territory, int Price)? GemPurchase(Card card)
    {
        foreach (var source in card.Sources)
        {
            var match = Regex.Match(source.Text, @"([\d,]+) Bicolor Gemstones");
            if (!match.Success)
                continue;

            var territory =
                source.Text.Contains("Lakeland") ? 813u :
                source.Text.Contains("Kholusia") ? 814u :
                source.Text.Contains("Il Mheg") ? 816u :
                source.Text.Contains("Rak'tika") ? 817u :
                source.Text.Contains("Tempest") ? 818u : 0u;
            if (territory != 0)
                return (territory, int.Parse(match.Groups[1].Value.Replace(",", string.Empty)));
        }

        return null;
    }

    /// <summary>
    /// このカードをどのルートで取るか。NPC対戦があれば常にそれ、無ければ優先順で最初に使えるもの。
    /// null は自動化できるルートが無い（手動）。
    /// </summary>
    public AcquireRoute? Route(Card card, Configuration config)
    {
        if (card.HasNpc)
            return AcquireRoute.Npc;

        var routes = config.Priority().Where(r => Has(card, r)).ToList();
        if (routes.Count == 0)
            return null;

        // どれも使えないときは最優先のルートを返し、実行時に理由を表示させる
        var usable = routes.Where(r => Usable(card, r, config)).ToList();
        return usable.Count > 0 ? usable[0] : routes[0];
    }

    private bool Has(Card card, AcquireRoute route) => route switch
    {
        AcquireRoute.Npc => card.HasNpc,
        AcquireRoute.Mgp => DirectPurchase(card) != null,
        AcquireRoute.Duty => card.Duties.Any(),
        AcquireRoute.Pack => Pack(card) != null,
        AcquireRoute.Gem => GemPurchase(card) != null,
        _ => false,
    };

    /// <summary>購入上限や解放クエストで今は使えないルートを除くための判定。</summary>
    private bool Usable(Card card, AcquireRoute route, Configuration config) => route switch
    {
        AcquireRoute.Mgp => DirectPurchase(card) is { } entry
            && (ItemCount(entry.ItemId) > 0 || (entry.Price <= config.MaxDirectPrice && QuestDone(entry.QuestId))),
        AcquireRoute.Pack => Pack(card) is { } pack && QuestDone(pack.QuestId),
        _ => true,
    };

    public static bool QuestDone(uint questId) => questId == 0 || QuestManager.IsQuestComplete(questId);
}
