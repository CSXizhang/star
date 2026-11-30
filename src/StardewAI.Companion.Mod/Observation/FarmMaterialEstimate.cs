using StardewValley;
using StardewValley.GameData.Buildings;
using StardewValley.Objects;
using StardewAI.Companion.Mod.Adapters;
using StardewAI.Companion.Mod.Domain;
using StardewAI.Companion.Mod.Transport;

namespace StardewAI.Companion.Mod.Observation;

/// <summary>One game-thread quote. Only temporary counters are allocated or consumed.</summary>
internal static class FarmMaterialEstimate
{
    internal sealed record Stock(Item Item, TileCoord? Chest);

    internal sealed class Ledger
    {
        private readonly IReadOnlyList<Stock> stock;
        private readonly int[] available;
        public Ledger(IReadOnlyList<Stock> stock)
        {
            this.stock = stock;
            available = stock.Select(s => s.Item.Stack).ToArray();
        }

        public object Allocate(string itemId, long required, Func<Item, bool> matches, out long missing)
        {
            long bag = 0, stored = 0, need = required;
            var transfers = new Dictionary<(TileCoord Tile, string ItemId), long>();
            for (int i = 0; i < stock.Count; i++)
            {
                var slot = stock[i];
                if (available[i] == 0 || !matches(slot.Item)) continue;
                if (slot.Chest is null) bag += available[i]; else stored += available[i];
                int take = (int)Math.Min(need, available[i]);
                if (take == 0) continue;
                available[i] -= take;
                need -= take;
                if (slot.Chest is { } tile)
                {
                    var key = (tile, slot.Item.QualifiedItemId);
                    transfers[key] = transfers.GetValueOrDefault(key) + take;
                }
            }
            missing = need;
            return new { itemId, required, backpack = bag, farmChests = stored, missing,
                withdraw = transfers.Select(t => new { tile = t.Key.Tile, itemId = t.Key.ItemId, count = t.Value }).ToArray() };
        }
    }

    public static Dictionary<string, object> Capture(IFarmerActor actor, WaterZoneParameters p)
    {
        if (p.LocationId != "Farm" || p.RequiredQuantity is not (>= 1 and <= 65536)
            || new[] { p.RecipeName, p.ItemId, p.BuildingType }.Count(s => !string.IsNullOrWhiteSpace(s)) != 1)
            throw new ArgumentException("Farm quote needs quantity 1..65536 and one recipeName, itemId or buildingType.");
        var farmer = actor.GameFarmer ?? throw new InvalidOperationException("Actor inventory unavailable.");
        var stock = farmer.Items.Where(i => i is not null).Select(i => new Stock(i, null)).ToList();
        foreach (var (position, obj) in Game1.getFarm().objects.Pairs.OrderBy(p => p.Key.Y).ThenBy(p => p.Key.X))
        {
            if (obj is not Chest chest || !GameWorldObserver.IsNormalChest(chest) || chest.giftbox.Value) continue;
            var tile = new TileCoord((int)position.X, (int)position.Y);
            stock.AddRange(chest.Items.Where(i => i is not null).Select(i => new Stock(i, tile)));
        }
        var ledger = new Ledger(stock);
        long quantity = p.RequiredQuantity.Value;
        var materials = new List<object>();
        var quote = new Dictionary<string, object> { ["quantity"] = quantity, ["materials"] = materials,
            ["locationId"] = "Farm", ["inventoryOwner"] = ActorGuards.IsPlayerBound(actor) ? "player" : "companion" };
        if (p.BuildingType is { } type)
        {
            if (!Game1.buildingData.TryGetValue(type, out var data) || !NormalNativeActionAdapter.SupportedBlueprint(data))
                throw new ArgumentException("Unknown or unsupported Robin blueprint.");
            quote["buildingType"] = type;
            quote["goldRequired"] = data.BuildCost * quantity;
            quote["goldAvailable"] = Game1.player.team.GetMoney(farmer).Value;
            foreach (var group in (data.BuildMaterials ?? new List<BuildingMaterial>()).GroupBy(m => ItemRegistry.QualifyItemId(m.ItemId)))
                materials.Add(ledger.Allocate(group.Key, quantity * group.Sum(m => (long)m.Amount), i => i.QualifiedItemId == group.Key, out _));
            return quote;
        }
        CraftingRecipe? recipe = null;
        if (p.RecipeName is { } name)
        {
            if (!Game1.player.craftingRecipes.ContainsKey(name) || !CraftingRecipe.craftingRecipes.ContainsKey(name))
                throw new ArgumentException("Recipe is not learned.");
            recipe = new CraftingRecipe(name, false);
            if (recipe.numberProducedPerCraft <= 0 || recipe.itemToProduce.Count != 1)
                throw new ArgumentException("Recipe does not have one predictable output.");
            quote["recipeName"] = name;
        }
        string output = recipe?.GetItemData().QualifiedItemId ?? ItemRegistry.GetData(p.ItemId!)?.QualifiedItemId
            ?? throw new ArgumentException("Unknown finished item ID.");
        quote["finishedItems"] = ledger.Allocate(output, quantity, i => i.QualifiedItemId == output, out long shortage);
        if (recipe is null) return quote;
        int yield = recipe.numberProducedPerCraft;
        long crafts = (shortage + yield - 1) / yield;
        quote["craftIterations"] = crafts;
        quote["countPerCraft"] = yield;
        foreach (var ingredient in recipe.recipeList)
            materials.Add(ledger.Allocate(ingredient.Key, crafts * ingredient.Value,
                i => CraftingRecipe.ItemMatchesForCrafting(i, ingredient.Key), out _));
        return quote;
    }
}
