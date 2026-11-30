# Spatial observation and construction

These operations use the existing `skill.execute` envelope and `skill.result` reply.
They do not introduce a layout generator: the caller chooses explicit placements and ordering.

| skillId | parameters | result |
| --- | --- | --- |
| `inspect-location` | `locationId`, optional `region:{x,y,width,height}`, `overviewOnly` | `details.farmSpace` |
| `inspect-map-image` | `locationId` matching the player's rendered map | `details.mapImage` |
| `inspect-crafting` | `locationId`, optional `requiredQuantity` and one of `recipeName`, `itemId`, `buildingType` | `details.crafting` catalog or material quote |
| `place-items` | `locationId`, `itemId`, 1–64 ordered `tiles`, optional zero-based `inventorySlot` | Per-tile `placed` effects |
| `rotate-furniture` | `locationId`, expected `itemId`, 1–64 ordered anchor `tiles` | One native orientation step per accepted target |
| `remove-items` | `locationId`, expected `itemId`, 1–64 ordered `tiles` | Per-tile `removed-and-recovered` effects |
| `craft-items` | `locationId`, `recipeName`, `itemCount` (1–64 craft iterations) | One `crafted` effect per completed iteration |
| `move-building` | `locationId`, `buildingName` (observed building GUID), `tile` (new top-left origin) | One verified `building-moved` effect |

Observation commands return zero completed actions and no resource use, and do not bump the world revision.
Spatial data is on demand, never attached to routine snapshots. `farmSpace` contains:

- `width`, `height`: returned region dimensions; `mapWidth`, `mapHeight`: complete map dimensions.
- `offset:{x,y}`: row-grid origin. A row character at `(column,row)` describes absolute tile `(offset.x+column,offset.y+row)`.
- `rows`, `legend`: complete grid within the requested rectangle. `.` is passable ground, `o` is passable occupied terrain, `#` is blocked, `E` is an entrance/warp. Passability is not a promise that every item can be placed there.
- `occupants`: objects, terrain, resource clumps, furniture and building footprints intersecting the rectangle. All coordinates remain absolute. Buildings include stable `id`, `entrance` and `indoors` when available.
- Furniture has an absolute `anchor`, collision footprint, native `rotation` and number of `rotations`, plus storage/content flags and the qualified ID of an attached item when present. Region clipping preserves absolute coordinates. Passable occupied tiles include furniture.
- `warps`, `capturedRevision`, `placementGuaranteed:false`.

Out-of-bounds regions and regions over 65536 tiles are explicitly rejected; data is never silently truncated. Full-map inspection omits `region`. Follow-up reviews should request the changed region.

### Outdoor farm layout

Farm captures include `outdoorLayers.groundRows`, `objectRows` and intersecting building footprints. The two grids share the capture's absolute offset. `overviewOnly:true` omits individual occupant records on the wire. In `query_game.observe_farm_space`, `overview_only:true` returns `outdoorOverview` with a labelled tile plan, dimensions, capture revision, entrances, building landmarks and the largest fully open rectangle in the observed bounds. Omit the region to see the whole farm, including when the actor is elsewhere.

Each spatial sector reports its bounds, tile counts, distinct improved tiles and largest open rectangle. Paved networks use four-way adjacency including pavement under objects. Their bounds and tile counts describe the eight largest connected components, with the total component count alongside. A route's importance and unpaved paths can be identified from the player's brief and native image. Coverage combines existing paving, crops, tilled soil, fences, lights and equipment once per tile. Compare the same bounds after construction and inspect current native images for scale, views and connections.

### Area actions and supply

On the eight-tool surface, `submit_work.action.outdoor_area` accepts `geometry` and a `work` object containing one of `place_items`, `clear_debris`, `cut_grass`, `hoe_tiles`, `plant_seeds` and `water_tiles`, with that operation's own arguments. For example, `{"action":{"outdoor_area":{"geometry":{"x":10,"y":12,"width":8,"height":1},"work":{"place_items":{"item_id":"(O)328"}}}}}` requests one segment. Direct actions still accept explicit tiles.

Geometry uses absolute `x,y,width,height`. The default `shape:"fill"` samples rows and columns at `spacing` (default 1), including single-width lines. `shape:"border"` samples that interval clockwise around the perimeter. `exclude` takes reserved rectangles. Supplying the same geometry to `observe_farm_space` returns a read-only `placementPreview` with `candidateTargets` for the whole shape and the current page's coordinates. Candidates still require item-specific native placement checks.

Each call takes one page (`offset` default 0, `limit` 1–64). Exclusions and spacing determine stable page boundaries. Observed entrances, building approaches, water, buildings and existing paths are withheld on that page. `allow_on_paths:true` allows intentional native overlays and the other protections still apply. `geometryBatch` reports withheld, submitted and unsubmitted targets separately. A settled batch includes a same-region observation when available. Handle partial or unconfirmed targets using native effects and a fresh regional check before continuing at `nextOffset`. No subsequent page is scheduled automatically.

For `observe_crafting`, supply `quantity` (1–65536 finished units) and one selector. `item_id` quotes finished stock, `recipe_name` also deducts finished stock from demand and rounds up using the learned recipe's native yield, and `building_type` quotes Robin's material costs and gold for the requested number of buildings. Quotes inspect the acting backpack and ordinary outdoor Farm chests in one game-thread read. Each material reports available backpack and stored quantities, exact chest withdrawals and residual shortage. Use the existing withdrawal, crafting, gathering or quoted shop purchase actions. Requote after partial work or shared-stock changes. The building service supplies current unlocks and counter availability.

Only `inspect-*` result envelopes may exceed the ordinary 64 KB outbound limit, up to a bounded 2 MB. An oversized result becomes a terminal `RESPONSE_TOO_LARGE` error before idempotency caching; it is not silently dropped or left running. Incoming command limits stay unchanged.

`mapImage` supplies `locationId`, `path`, `mimeType`, `scale`, `capturedRevision` and `region` description. The native renderer writes a unique PNG under the controlled temporary `StardewAI.Companion/map-images` directory. The caller cannot choose a path. Screenshots never move the player and cannot render an off-screen map; custom maps may define a native `ScreenshotRegion` crop. Files are image artifacts, not part of save data or periodic context.

Construction walks to each target and invokes native rules. Placement consumes the companion's real existing item only after the native placement action; observable placement is verified. Native floor/path, fence/gate, furniture, big craftable, sprinkler and supported sapling predicates determine eligible items. Occupied tiles and entrances are protected; construction does not implicitly clear crops or replace existing objects.

Removal requires an exact expected item identity. Native tool-generated drops are collected by the companion during the same tick, and the received inventory delta is verified. Chests, filled machines, tappers and non-construction objects are protected. In single-player, ordinary empty furniture and empty native storage furniture can be recovered into a free backpack slot or rotated at their anchor. Contents, a busy storage lock, a specialized pickup lifecycle, an incompatible footprint or native refusal produce per-target reasons. Furniture effects include observed orientation, anchor and backpack slot/delta when applicable. An optional zero-based `inventorySlot` on place-items selects the recovered instance when several slots share its ID; a slot/ID mismatch refuses the action. Reobserve after partial results.

Crafting uses player-unlocked recipes as shared farm knowledge and consumes only companion inventory. Native ingredient matching and recipe output creation are retained; no recipe is unlocked and no human inventory is consumed. Reported crafting counts use companion materials; execution revalidates overlapping modded ingredient categories. Building relocation is single-player only, rejects construction-in-progress and occupied destination footprints, and calls the native building move path with safety checks enabled. The companion automatically stands north or west of the new origin. Robin construction and upgrades use separate native building-service operations. Demolition is unavailable.

Mutating actions retain existing pause/resume/cancel and budget handling. A cancellation is not rollback: completed tiles remain real and are returned in `effects`; callers must re-observe and submit only remaining work. Native failure or recovery failure is never converted into fabricated success. Reusing a command's idempotency key with changed identity, recipe, destination, region or construction order is a conflict.
