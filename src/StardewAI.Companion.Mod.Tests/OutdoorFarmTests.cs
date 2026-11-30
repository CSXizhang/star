using System.Runtime.CompilerServices;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Netcode;
using StardewAI.Companion.Mod.Observation;
using StardewAI.Companion.Mod.Transport;
using StardewValley;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using Xunit;

namespace StardewAI.Companion.Mod.Tests;

[Collection("Native tool ambient location")]
public class OutdoorFarmTests
{
    [Fact]
    public void RegionalOverviewKeepsTreeAndOffMapExitApproachInMapCoordinates()
    {
        var previous = Game1.game1;
        try
        {
            var game = (Game1)RuntimeHelpers.GetUninitializedObject(typeof(Game1));
            AccessTools.Field(typeof(Game1), "game1").SetValue(null, game);
            var farm = new Farm();
            farm.name.Value = "Farm";
            AccessTools.Field(typeof(GameLocation), "furniture").SetValue(farm, new NetCollection<Furniture>());
            var map = new xTile.Map();
            map.AddLayer(new xTile.Layers.Layer("Back", map, new(8, 6), new(64, 64)));
            farm.Map = map;
            var tree = new Tree();
            tree.growthStage.Value = Tree.treeStage;
            farm.terrainFeatures.Add(new Vector2(5, 4), tree);
            farm.warps.Add(new Warp(8, 4, "Town", 3, 4, false));
            var result = FarmSpaceObserver.Capture(farm, new SimulatedWorldObserver(), new Rectangle(5, 4, 3, 1), true);
            var layers = JsonSerializer.SerializeToElement(result["outdoorLayers"]);
            Assert.Equal("T..", layers.GetProperty("groundRows")[0].GetString());
            Assert.Equal("  E", layers.GetProperty("objectRows")[0].GetString());
            Assert.False(result.ContainsKey("occupants"));
            Assert.Same(tree, farm.terrainFeatures[new Vector2(5, 4)]);
        }
        finally { AccessTools.Field(typeof(Game1), "game1").SetValue(null, previous); }
    }

    [Fact]
    public void QuoteUsesBagThenNamedChestStacksOnceWithoutChangingEither()
    {
        var bag = new StardewValley.Object { ItemId = "388", Stack = 6 };
        var chest = new StardewValley.Object { ItemId = "388", Stack = 10 };
        var ledger = new FarmMaterialEstimate.Ledger(new FarmMaterialEstimate.Stock[] {
            new(bag, null), new(chest, new TileCoord(11, 4)) });
        bool Matches(Item item) => item.ItemId == "388";
        var first = JsonSerializer.SerializeToElement(ledger.Allocate("(O)388", 9, Matches, out long shortage));
        Assert.Equal(0, shortage);
        var transfer = Assert.Single(first.GetProperty("withdraw").EnumerateArray());
        Assert.Equal(3, transfer.GetProperty("count").GetInt32());
        Assert.Equal(11, transfer.GetProperty("tile").GetProperty("x").GetInt32());
        // A second matching ingredient cannot consume the same allocated stack again.
        ledger.Allocate("overlapping native match", 9, Matches, out shortage);
        Assert.Equal(2, shortage);
        Assert.Equal(6, bag.Stack);
        Assert.Equal(10, chest.Stack);
    }
}
