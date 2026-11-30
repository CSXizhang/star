using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;

namespace StardewAI.Companion.Mod.Observation;

/// <summary>Read-only, uncropped map facts. Placement remains item-specific and is checked at execution.</summary>
internal static class FarmSpaceObserver
{
    // Native warp landing coordinates may themselves be triggers or occupied.
    // Report a nearby checked standing point; this is geometry, not an unlock
    // claim. Execution still validates the entire native route and actual arrival.
    public static Domain.TileCoordinate? FindStandingTile(IWorldObserver observer, string location, Domain.TileCoordinate landing)
    {
        if (!observer.LocationExists(location)) return null;
        for (int radius = 0; radius <= 2; radius++)
            for (int dy = -radius; dy <= radius; dy++)
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (Math.Abs(dx) + Math.Abs(dy) != radius) continue;
                    var tile = new Domain.TileCoordinate(landing.X + dx, landing.Y + dy);
                    if (tile.X >= 0 && tile.Y >= 0 && !observer.IsWarpOrDoorTile(location, tile)
                        && observer.IsTilePassable(location, tile)) return tile;
                }
        return null;
    }

    public static Dictionary<string, object> Capture(GameLocation location, IWorldObserver observer, Rectangle? requestedRegion = null, bool overviewOnly = false)
    {
        var layer = location.Map?.Layers.FirstOrDefault()
            ?? throw new InvalidOperationException("Location has no loaded map.");
        int mapWidth = layer.LayerWidth, mapHeight = layer.LayerHeight;
        var region = requestedRegion ?? new Rectangle(0, 0, mapWidth, mapHeight);
        if (region.Width < 1 || region.Height < 1 || region.X < 0 || region.Y < 0
            || (long)region.X + region.Width > mapWidth || (long)region.Y + region.Height > mapHeight)
            throw new ArgumentException($"Region must fit mapWidth={mapWidth}, mapHeight={mapHeight}; x+width <= mapWidth and y+height <= mapHeight. Omit region for the full map.");
        int width = region.Width, height = region.Height;
        if ((long)width * height > 65536)
            throw new InvalidOperationException("Map exceeds the spatial observation limit (65536 tiles); no truncated map returned.");
        bool farm = location is Farm;
        if (overviewOnly && !farm) throw new ArgumentException("Outdoor overview requires a farm map.");
        var occupants = new List<object>();
        var buildings = new List<object>();
        var footprints = new List<(Rectangle Bounds, char Symbol)>();
        if (!overviewOnly)
        {
            foreach (var pair in location.objects.Pairs)
                occupants.Add(new { kind = pair.Value is Chest { giftbox.Value: true } ? "giftbox" : "object", itemId = pair.Value.QualifiedItemId, name = pair.Value.DisplayName,
                    nativeAction = pair.Value is Chest { giftbox.Value: true } ? "navigate adjacent, open_chest transfers native gift to inventory; advance ordinary dialogue, check inventory. pickup_items only if actual dropped items remain; not clear_debris" : null,
                    x = (int)pair.Key.X, y = (int)pair.Key.Y, width = 1, height = 1 });
            foreach (var pair in location.terrainFeatures.Pairs)
                occupants.Add(new { kind = pair.Value.GetType().Name,
                    itemId = pair.Value is Flooring floor ? floor.GetData()?.ItemId : null,
                    growthStage = pair.Value is Tree tree ? (int?)tree.growthStage.Value : null,
                    stump = pair.Value is Tree trunk ? (bool?)trunk.stump.Value : null,
                    grassDensity = pair.Value is Grass grass ? (int?)grass.numberOfWeeds.Value : null,
                    x = (int)pair.Key.X, y = (int)pair.Key.Y, width = 1, height = 1 });
        }
        var furnitureTiles = new HashSet<Point>();
        foreach (var furniture in location.furniture)
        {
            var box = furniture.GetBoundingBox();
            var bounds = new Rectangle((int)Math.Floor(box.Left / 64d), (int)Math.Floor(box.Top / 64d), 0, 0);
            bounds.Width = Math.Max(1, (int)Math.Ceiling(box.Right / 64d) - bounds.X);
            bounds.Height = Math.Max(1, (int)Math.Ceiling(box.Bottom / 64d) - bounds.Y);
            var clipped = Rectangle.Intersect(bounds, region);
            if (farm) footprints.Add((bounds, 'O'));
            for (int y = clipped.Top; y < clipped.Bottom; y++)
                for (int x = clipped.Left; x < clipped.Right; x++) furnitureTiles.Add(new Point(x, y));
            if (overviewOnly) continue;
            occupants.Add(new { kind = "furniture", itemId = furniture.QualifiedItemId, name = furniture.DisplayName,
                anchor = new { x = (int)furniture.TileLocation.X, y = (int)furniture.TileLocation.Y },
                rotation = furniture.currentRotation.Value, rotations = furniture.rotations.Value,
                heldItemId = furniture.heldObject.Value?.QualifiedItemId,
                isStorage = furniture is StardewValley.Objects.StorageFurniture,
                hasContents = furniture.heldObject.Value is not null
                    || furniture is StardewValley.Objects.StorageFurniture storage && storage.heldItems.Any(i => i is not null),
                x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height });
        }
        foreach (var building in location.buildings)
        {
            var door = building.getPointForHumanDoor();
            var perimeter = new List<Domain.TileCoordinate>();
            for (int x = building.tileX.Value - 1; x <= building.tileX.Value + building.tilesWide.Value; x++)
                for (int y = building.tileY.Value - 1; y <= building.tileY.Value + building.tilesHigh.Value; y++)
                    if (x < building.tileX.Value || x >= building.tileX.Value + building.tilesWide.Value
                        || y < building.tileY.Value || y >= building.tileY.Value + building.tilesHigh.Value)
                        perimeter.Add(new(x, y));
            var standing = perimeter.Where(t => observer.IsTilePassable(location.NameOrUniqueName, t)
                    && !observer.IsWarpOrDoorTile(location.NameOrUniqueName, t))
                .OrderBy(t => Math.Abs(t.X - door.X) + Math.Abs(t.Y - door.Y)).Cast<Domain.TileCoordinate?>().FirstOrDefault();
            var bounds = new Rectangle(building.tileX.Value, building.tileY.Value, building.tilesWide.Value, building.tilesHigh.Value);
            if (farm)
            {
                bool livestock = building.GetIndoors() is AnimalHouse;
                footprints.Add((bounds, livestock ? 'A' : 'B'));
                if (building.humanDoor.X >= 0)
                    footprints.Add((new Rectangle(door.X, door.Y, 1, 2), 'E'));
                if (livestock && building.GetData()?.AnimalDoor is { Width: > 0, Height: > 0 } animalDoor)
                    footprints.Add((new Rectangle(bounds.X + animalDoor.X, bounds.Y + animalDoor.Y,
                        animalDoor.Width, animalDoor.Height + 1), 'E'));
            }
            var landmark = new { kind = "building", id = building.id.Value.ToString(), name = building.buildingType.Value,
                x = building.tileX.Value, y = building.tileY.Value, width = building.tilesWide.Value, height = building.tilesHigh.Value,
                entrance = new { x = door.X, y = door.Y },
                standingTile = standing.HasValue ? new { x = standing.Value.X, y = standing.Value.Y } : null,
                indoors = building.GetIndoors()?.NameOrUniqueName };
            occupants.Add(landmark);
            if (bounds.Intersects(region)) buildings.Add(landmark);
        }
        foreach (var feature in location.largeTerrainFeatures)
        {
            var box = feature.getBoundingBox();
            if (farm) footprints.Add((new Rectangle(box.X / 64, box.Y / 64, Math.Max(1, box.Width / 64), Math.Max(1, box.Height / 64)), '#'));
            if (overviewOnly) continue;
            occupants.Add(new { kind = feature.GetType().Name, x = box.X / 64, y = box.Y / 64,
                width = Math.Max(1, box.Width / 64), height = Math.Max(1, box.Height / 64) });
        }
        foreach (var feature in location.resourceClumps)
        {
            var box = feature.getBoundingBox();
            if (farm) footprints.Add((new Rectangle(box.X / 64, box.Y / 64, Math.Max(1, box.Width / 64), Math.Max(1, box.Height / 64)), 'K'));
            if (overviewOnly) continue;
            var requirement = Adapters.NativeResourceClumps.Requirement(feature.parentSheetIndex.Value);
            occupants.Add(new { kind = "resource-clump", nativeId = feature.parentSheetIndex.Value,
                health = feature.health.Value, requiredTool = requirement.Tool, minimumUpgradeLevel = requirement.Level,
                playerAction = requirement.Tool == "Axe" ? "chop_tree" : requirement.Tool == "Pickaxe" ? "clear_debris" : null,
                targetHint = "Any observed footprint tile identifies this clump; navigation checks reachable native hit edges.",
                x = box.X / 64, y = box.Y / 64,
                width = Math.Max(1, box.Width / 64), height = Math.Max(1, box.Height / 64) });
        }
        var rows = new List<string>();
        var groundRows = new List<string>();
        var overlay = new char[height][];
        for (int y = 0; y < height; y++) overlay[y] = new string(' ', width).ToCharArray();
        if (farm)
        {
            foreach (var (bounds, symbol) in footprints)
            {
                var clipped = Rectangle.Intersect(bounds, region);
                for (int y = clipped.Top; y < clipped.Bottom; y++)
                    for (int x = clipped.Left; x < clipped.Right; x++)
                        if (overlay[y - region.Y][x - region.X] != 'E')
                            overlay[y - region.Y][x - region.X] = symbol;
            }
            // A native exit can be one step outside the layer. Keep its approach on the map.
            foreach (var warp in location.warps.Where(w => !w.npcOnly.Value))
            {
                int x = Math.Clamp(warp.X, 0, mapWidth - 1), y = Math.Clamp(warp.Y, 0, mapHeight - 1);
                if (region.Contains(x, y) && Math.Abs(warp.X - x) + Math.Abs(warp.Y - y) <= 1)
                    overlay[y - region.Y][x - region.X] = 'E';
            }
        }
        for (int y = region.Top; y < region.Bottom; y++)
        {
            var row = new char[width];
            var ground = new char[width];
            for (int x = region.Left; x < region.Right; x++)
            {
                var tile = new Domain.TileCoordinate(x, y);
                bool passable = observer.IsTilePassable(location.NameOrUniqueName, tile);
                bool occupied = furnitureTiles.Contains(new Point(x, y)) || location.objects.ContainsKey(new Vector2(x, y)) || location.terrainFeatures.ContainsKey(new Vector2(x, y));
                row[x - region.Left] = observer.IsWarpOrDoorTile(location.NameOrUniqueName, tile) ? 'E' : !passable ? '#' : occupied ? 'o' : '.';
                if (!farm) continue;
                var point = new Vector2(x, y);
                location.terrainFeatures.TryGetValue(point, out var terrain);
                ground[x - region.X] = terrain switch
                {
                    Flooring => 'P', Grass => 'g', HoeDirt dirt => dirt.crop is null ? 'h' : dirt.crop.dead.Value ? 'd' : 'C',
                    Tree tree => !tree.stump.Value && tree.growthStage.Value >= Tree.treeStage ? 'T' : 't',
                    FruitTree fruit => !fruit.stump.Value && fruit.growthStage.Value >= FruitTree.treeStage ? 'T' : 't',
                    not null => '#', _ => location.isWaterTile(x, y) ? '~' : row[x - region.X] == '.' ? '.' : '#'
                };
                ref char upper = ref overlay[y - region.Y][x - region.X];
                if (row[x - region.X] == 'E') upper = 'E';
                if (upper == ' ' && location.objects.TryGetValue(point, out var obj))
                    upper = obj switch
                    {
                        Fence => 'F', Torch => 'L', _ when obj.IsSprinkler() => 'O',
                        _ when obj.bigCraftable.Value && Game1.bigCraftableData.TryGetValue(obj.ItemId, out var data) => data.IsLamp ? 'L' : 'O',
                        _ when obj.IsWeeds() || obj.IsTwig() || obj.IsBreakableStone() => 'D',
                        _ => 'o'
                    };
            }
            rows.Add(new string(row));
            if (farm) groundRows.Add(new string(ground));
        }
        var result = new Dictionary<string, object>
        {
            ["locationId"] = location.NameOrUniqueName, ["width"] = width, ["height"] = height,
            ["mapWidth"] = mapWidth, ["mapHeight"] = mapHeight, ["offset"] = new { x = region.X, y = region.Y },
            ["capturedRevision"] = observer.WorldRevision, ["rows"] = rows,
            ["legend"] = new Dictionary<string, string> { ["."] = "passable ground; item placement still requires native validation", ["o"] = "passable with object, terrain or furniture", ["#"] = "blocked at capture time; includes moving NPCs/animals, not only permanent obstacles", ["E"] = "entrance/warp: preserve access" },
            ["occupants"] = overviewOnly ? new List<object>() : occupants.Where(o =>
            {
                var data = System.Text.Json.JsonSerializer.SerializeToElement(o);
                return region.Intersects(new Rectangle(data.GetProperty("x").GetInt32(), data.GetProperty("y").GetInt32(),
                    data.GetProperty("width").GetInt32(), data.GetProperty("height").GetInt32()));
            }).ToList(),
            // Native exits can sit just beyond the last drawable map tile.
            // A clipped tile grid must not erase public cross-map connectivity.
            ["warps"] = location.warps.Where(w => !w.npcOnly.Value).Select(w => {
                var standing = FindStandingTile(observer, w.TargetName, new Domain.TileCoordinate(w.TargetX,w.TargetY));
                return new { x=w.X,y=w.Y,targetLocation=w.TargetName,targetX=w.TargetX,targetY=w.TargetY,
                    standingX=standing?.X,standingY=standing?.Y,standingTileAvailable=standing.HasValue,
                    standingEvidence="native collision/trigger geometry; not an unlock or route-success claim" };
            }).ToList(),
            ["placementGuaranteed"] = false
        };
        if (farm)
            result["outdoorLayers"] = new { groundRows, objectRows = overlay.Select(r => new string(r)).ToList(), buildings };
        if (overviewOnly) result.Remove("occupants");
        return result;
    }
}
