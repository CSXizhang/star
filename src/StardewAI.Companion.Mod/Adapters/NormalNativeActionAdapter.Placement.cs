using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using StardewAI.Companion.Mod.Domain;
using StardewAI.Companion.Mod.Execution;

namespace StardewAI.Companion.Mod.Adapters;

public sealed partial class NormalNativeActionAdapter
{
    private static bool SameItem(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
        string.Equals(ItemRegistry.QualifyItemId(first), ItemRegistry.QualifyItemId(second), StringComparison.Ordinal);

    private static Tool? ConstructionRemovalTool(IFarmerActor actor, StardewValley.Object? obj) =>
        new Tool?[] { actor.FindTool<Pickaxe>(), actor.FindTool<Axe>() }.FirstOrDefault(tool => tool != null
            && (obj is not Fence fence || fence.isGate.Value || fence.IsValidRemovalTool(tool)));

    private NativeActionStepResult PlaceItems(IFarmerActor actor, NativeActionRequest request, NativeActionTarget target)
    {
        var loc = ResolveLocation(request.LocationId);
        var farmer = actor.GameFarmer;
        if (loc is null || farmer is null || !ReferenceEquals(farmer.currentLocation, loc))
            return NativeActionStepResult.Precondition("Companion is not on the requested map.", "wrong-map");
        if (!actor.Tile.IsAdjacentTo(target.Tile))
            return NativeActionStepResult.Precondition("Placement requires an adjacent tile.", "not-adjacent");
        StardewValley.Object? source;
        if (request.InventorySlot is int slot)
        {
            if (slot < 0 || slot >= farmer.Items.Count || farmer.Items[slot] is not StardewValley.Object selected
                || !SameItem(selected.QualifiedItemId, request.ItemId) || selected.Stack < 1)
                return NativeActionStepResult.Precondition("The observed inventory slot changed.", "inventory-slot-mismatch");
            source = selected;
        }
        else source = farmer.Items.OfType<StardewValley.Object>().FirstOrDefault(i => SameItem(i.QualifiedItemId, request.ItemId) && i.Stack > 0);
        if (source is null)
            return NativeActionStepResult.Precondition("The companion does not carry the requested item.", "missing-item", playerActionRequired: true);
        if (source is Furniture furniture && FurnitureRestriction(furniture) is { } refusal)
            return refusal;
        if (source.heldObject.Value is not null || source is Chest chest && chest.Items.Any(i => i is not null))
            return NativeActionStepResult.Precondition("Empty stored contents before placing this item.", "protected-contents");
        // Native predicates distinguish placeable construction from consumables (e.g. bombs and totems).
        if (!(source is Furniture || source.bigCraftable.Value || source.IsFloorPathItem() || source.IsFenceItem()
            || source.IsWildTreeSapling() || source.IsFruitTreeSapling() || source.IsTeaSapling() || source.IsSprinkler() || source.QualifiedItemId is "(O)297" or "(O)BlueGrassStarter"))
            return NativeActionStepResult.Precondition("This item is not a supported construction item.", "unsupported-placement-item");
        var tile = new Vector2(target.Tile.X, target.Tile.Y);
        if (_observer.IsWarpOrDoorTile(request.LocationId, target.Tile))
            return NativeActionStepResult.Precondition("Entrance/warp tiles must stay clear.", "protected-entrance");
        loc.terrainFeatures.TryGetValue(tile, out var originalTerrain);
        bool upperItem = source is Furniture || source.bigCraftable.Value || source.IsFenceItem() || source.IsSprinkler();
        // Preserve ground layers: native predicates decide which upper items can
        // coexist with flooring, grass or crop-free soil. Never replace trees,
        // crops or an entity; retain the existing ground after native placement.
        bool compatibleGround = originalTerrain is Flooring or Grass
            || originalTerrain is HoeDirt { crop: null };
        if (loc.objects.ContainsKey(tile) || loc.GetFurnitureAt(tile) is not null
            || originalTerrain is not null && !(upperItem && compatibleGround))
            return NativeActionStepResult.Precondition("Target already contains an object or terrain feature; inspect before changing it.", "occupied");
        if (source is Furniture furnishing)
            return PlaceFurniture(actor, loc, furnishing, tile);
        if (ActorGuards.IsPlayerBound(actor))
        {
            int previous = farmer.CurrentToolIndex;
            int quantityBefore = actor.GetItemCount(source.QualifiedItemId);
            bool accepted;
            try
            {
                farmer.CurrentToolIndex = farmer.Items.IndexOf(source);
                // Placement initializes passive machine output on its argument.
                // Isolate that mutation to one unit of the selected inventory stack.
                var unit = (StardewValley.Object)source.getOne();
                accepted = Utility.tryToPlaceItem(loc, unit, target.Tile.X * 64, target.Tile.Y * 64);
            }
            finally { farmer.CurrentToolIndex = previous; }
            bool changed = loc.objects.TryGetValue(tile, out var nativeObject) && SameItem(nativeObject.QualifiedItemId, source.QualifiedItemId)
                || loc.furniture.Any(f => f.TileLocation == tile && SameItem(f.QualifiedItemId, source.QualifiedItemId))
                || loc.terrainFeatures.TryGetValue(tile, out var nativeFeature) && !ReferenceEquals(nativeFeature, originalTerrain)
                    && nativeFeature is Flooring or Tree or FruitTree or Bush or Grass;
            bool groundPreserved = originalTerrain is null || loc.terrainFeatures.TryGetValue(tile, out var remainingTerrain)
                && ReferenceEquals(remainingTerrain, originalTerrain);
            int consumed = quantityBefore - actor.GetItemCount(source.QualifiedItemId);
            if (!accepted || !changed || !groundPreserved || consumed != 1)
                return NativeActionStepResult.Failed($"Native placement result={accepted}, placed entity={changed}, ground preserved={groundPreserved}, consumed={consumed}. Reobserve; no depletion or recovery was fabricated.");
            return NativeActionStepResult.Succeeded("placed", itemId: source.QualifiedItemId, itemCount: 1);
        }
        var placed = (StardewValley.Object)source.getOne();
        if (!placed.canBePlacedHere(loc, tile))
            return NativeActionStepResult.Precondition("Native placement rules refuse this item at the requested tile.", "native-placement-refused");
        return InvokeIsolated(actor, "place-items", () =>
        {
            bool accepted = placed.placementAction(loc, target.Tile.X * 64, target.Tile.Y * 64, farmer);
            bool changed = loc.objects.TryGetValue(tile, out var obj) && SameItem(obj.QualifiedItemId, source.QualifiedItemId)
                || loc.furniture.Any(f => f.TileLocation == tile && SameItem(f.QualifiedItemId, source.QualifiedItemId))
                || loc.terrainFeatures.TryGetValue(tile, out var feature) && !ReferenceEquals(feature, originalTerrain) && (feature is Flooring floor
                    ? SameItem(floor.GetData()?.ItemId, source.QualifiedItemId)
                    : feature is Tree or FruitTree or Bush or Grass);
            // placementAction creates the placed entity; the native caller consumes the inventory unit.
            // Consume on observed mutation even when a mod's return value disagrees, preventing duplication.
            if (accepted || changed)
            {
                source.Stack--;
                if (source.Stack <= 0) farmer.Items[farmer.Items.IndexOf(source)] = null;
            }
            bool groundPreserved = originalTerrain is null || loc.terrainFeatures.TryGetValue(tile, out var remainingTerrain)
                && ReferenceEquals(remainingTerrain, originalTerrain);
            if (!accepted || !changed || !groundPreserved)
                return NativeActionStepResult.Failed($"Native placement result={accepted}; expected placed entity verified={changed}, ground preserved={groundPreserved}. Re-observe before retrying.");
            return NativeActionStepResult.Succeeded("placed", itemId: request.ItemId, itemCount: 1);
        });
    }

    private NativeActionStepResult PlaceFurniture(IFarmerActor actor, GameLocation loc, Furniture source, Vector2 tile)
    {
        var farmer = actor.GameFarmer!;
        var slot = farmer.Items.IndexOf(source);
        if (slot < 0 || source.Stack != 1)
            return NativeActionStepResult.Precondition("Furniture must be one carried instance.", "unsupported-furniture-stack");
        if (!source.isGroundFurniture() && source.GetModifiedWallTilePosition(loc, (int)tile.X, (int)tile.Y) != tile.Y)
            return NativeActionStepResult.Precondition("Use the native wall anchor tile.", "wall-anchor-required");
        if (!source.canBePlacedHere(loc, tile))
            return NativeActionStepResult.Precondition("Native placement rules refuse this footprint.", "native-placement-refused");
        for (int x = 0; x < source.getTilesWide(); x++)
            for (int y = 0; y < source.getTilesHigh(); y++)
                if (_observer.IsWarpOrDoorTile(loc.NameOrUniqueName, new((int)tile.X + x, (int)tile.Y + y)))
                    return NativeActionStepResult.Precondition("The footprint intersects an entrance.", "protected-entrance");

        return InvokeIsolated(actor, "place-items", () =>
        {
            // Netcode permits only one owner of a furniture instance.
            var orientation = source.currentRotation.Value;
            var previousTile = source.TileLocation;
            var existing = loc.furniture.ToDictionary(f => f, f => f.heldObject.Value);
            bool accepted;
            Furniture? placed = null;
            farmer.Items[slot] = null; // The native furniture placement caller releases the carried item first.
            try
            {
                accepted = source.placementAction(loc, (int)tile.X * 64, (int)tile.Y * 64, farmer);
            }
            finally
            {
                placed = loc.furniture.FirstOrDefault(f => ReferenceEquals(f, source))
                    ?? loc.furniture.FirstOrDefault(f => !existing.ContainsKey(f) && f.TileLocation == tile && SameItem(f.QualifiedItemId, source.QualifiedItemId));
                // Native surface placement can install getOne() on the receiving piece.
                // A newly attached matching item also consumes the carried instance.
                bool attached = placed is null && existing.Any(pair =>
                    pair.Key.heldObject.Value is { } held && !ReferenceEquals(held, pair.Value)
                    && SameItem(held.QualifiedItemId, source.QualifiedItemId));
                if (placed is null && !attached)
                {
                    source.TileLocation = previousTile;
                    farmer.Items[slot] = source;
                }
            }
            if (placed is null)
                return ReferenceEquals(farmer.Items[slot], source)
                    ? NativeActionStepResult.Precondition("No placed furniture observed; item retained.", "native-placement-refused")
                    : NativeActionStepResult.Failed("The backpack slot was consumed by native attachment to other furniture. Inspect its held item before retrying.");
            if (!accepted || !ReferenceEquals(placed, source) || placed.TileLocation != tile || placed.currentRotation.Value != orientation)
                return NativeActionStepResult.Failed("Placed furniture differed from the native placement receipt; reobserve.");
            return NativeActionStepResult.Succeeded("placed", itemId: placed.QualifiedItemId, itemCount: 1,
                furniture: new(placed.currentRotation.Value, (int)tile.X, (int)tile.Y, slot, -1));
        });
    }

    private NativeActionStepResult RemoveItems(IFarmerActor actor, NativeActionRequest request, NativeActionTarget target)
    {
        var loc = ResolveLocation(request.LocationId);
        var farmer = actor.GameFarmer;
        if (loc is null || farmer is null || !ReferenceEquals(farmer.currentLocation, loc))
            return NativeActionStepResult.Precondition("Companion is not on the requested map.", "wrong-map");
        if (!actor.Tile.IsAdjacentTo(target.Tile) && actor.Tile != target.Tile)
            return NativeActionStepResult.Precondition("Removal requires an adjacent tile.", "not-adjacent");
        var tile = new Vector2(target.Tile.X, target.Tile.Y);
        var furniture = loc.GetFurnitureAt(tile);
        if (furniture is not null) return RemoveFurniture(actor, loc, furniture, request.ItemId);
        var obj = loc.getObjectAtTile(target.Tile.X, target.Tile.Y);
        loc.terrainFeatures.TryGetValue(tile, out var terrain);
        var floor = terrain as Flooring;
        if (obj is null && floor is null)
            return NativeActionStepResult.Precondition("No supported removable entity at this tile.", "unsupported-removal-target");
        string? actualId = obj?.QualifiedItemId ?? floor?.GetData()?.ItemId;
        if (!SameItem(actualId, request.ItemId))
            return NativeActionStepResult.Precondition($"Target identity changed: found '{actualId}', expected '{request.ItemId}'.", "target-changed");
        // CanBeGrabbed is also true on ordinary placed fences/machines/sprinklers;
        // spawned forage is protected separately from the construction whitelist.
        if (obj is Chest || obj?.heldObject.Value is not null || obj?.IsTapper() == true || obj?.isSpawnedObject.Value == true)
            return NativeActionStepResult.Precondition("Storage, filled machines, tappers and forage are protected from construction removal.", "protected-object");
        if (obj is not null && !(obj is Fence || obj.bigCraftable.Value || obj.IsSprinkler()))
            return NativeActionStepResult.Precondition("This object is not a supported construction removal target.", "unsupported-removal-target");
        Tool? tool = ConstructionRemovalTool(actor, obj);
        if (tool is null)
            return NativeActionStepResult.Precondition("Removal needs a pickaxe or axe in the companion inventory.", "missing-tool", playerActionRequired: true);
        if (actor.FreeInventorySlots < 1)
            return NativeActionStepResult.Precondition("Keep one inventory slot free for native recovered drops.", "inventory-full", playerActionRequired: true);
        return InvokeIsolated(actor, "remove-items", () =>
        {
            var beforeDebris = loc.debris.ToHashSet();
            var beforeInventory = SnapshotInventoryTotals(farmer);
            float stamina = actor.Stamina;
            tool.DoFunction(loc, target.Tile.X * 64 + 32, target.Tile.Y * 64 + 32, 1, farmer);
            bool gone = obj is not null ? !ReferenceEquals(loc.getObjectAtTile(target.Tile.X, target.Tile.Y), obj)
                : !loc.terrainFeatures.TryGetValue(tile, out var current) || !ReferenceEquals(current, floor);
            // Claim only drops generated by this exact native swing, on the same game tick.
            // Never sweep existing player debris or manufacture replacement items.
            foreach (var debris in loc.debris.Where(d => !beforeDebris.Contains(d) && NativeAnimalHarvestInventoryScope.IsOrdinaryDebris(d)).ToList())
            {
                for (int i = debris.Chunks.Count - 1; i >= 0; i--)
                {
                    var chunk = debris.Chunks[i];
                    bool collected;
                    using (new NativeAnimalHarvestInventoryScope(farmer, loc, debris, chunk))
                        collected = debris.collect(farmer, chunk);
                    if (!collected) return NativeActionStepResult.Failed("Native removal ran, but a generated drop could not enter the companion backpack. Re-observe before retrying.");
                    debris.Chunks.RemoveAt(i);
                }
                if (debris.Chunks.Count == 0) loc.debris.Remove(debris);
            }
            int gained = MeasureGainedStack(beforeInventory, SnapshotInventoryTotals(farmer), ItemRegistry.QualifyItemId(actualId!));
            if (!gone || gained < 1)
                return NativeActionStepResult.Failed($"Native removal verified gone={gone}, recovered expected items={gained}; no recovery was fabricated.");
            return NativeActionStepResult.Succeeded("removed-and-recovered", staminaCost: Math.Max(0, stamina - actor.Stamina), itemId: request.ItemId, itemCount: gained);
        });
    }
}
