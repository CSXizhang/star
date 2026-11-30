"""Small, stable game surface with operation-specific typed payloads."""
from copy import deepcopy
from typing import Any

from mcp.server.fastmcp import Image
from mcp.types import CallToolResult
from pydantic import BaseModel, ConfigDict, Field, create_model, model_validator

from .outdoor_farm import GEOMETRY_GROUND, OutdoorGeometry
from .turn_context import compact_action_result

GAME_TOOLS = frozenset({"get_status", "query_game", "submit_work", "manage_arrangements",
                        "remember", "request_player_decision", "consult", "read_reload_history"})

OPERATION_HELP = {
    "native_advance": "Advance actual dialogue or informational menus; allow_skip only skips a legally skippable event. Natural pass-out overnight information and shipping summaries can continue here; MENU_OWNED_BY_SLEEP_FLOW means resume the existing sleep action. Never dismiss native saving or implicitly choose a profession or dialogue answer.",
    "manage_goal": 'Finite work defaults to stage: {"change":{"manage_goal":{"action":"create","text":"Create a farm"}}}. This marks a finishable project, not a construction phase or workflow. To continue existing work, resume the original goal (including a completed goal), instead of creating a duplicate; list returns goals and player requests. Use project.summary/layout/remaining as brief editable notes for intent, current arrangement and unfinished matters; resume can also update these notes. Choose your own work and observation order, and assess completion from the player-agreed result and actual game state. Unfinished matters prevent completion; describe actual results and limitations accurately. Explicit main stays protected.',
    "pickup_items": "Collect existing loose drops or directly grabbable ground items at observed tiles. effects.collectedItems lists accepted itemId/quality/stack, including partial collection; completedCount counts targets. Drops may move or be collected while walking; no-item means nothing eligible remains there. Current observations do not identify who caused a change. Does not open chests or clear obstacles.",
    "ship_items": "Ship the listed backpack items through the native shipping bin. Call submit_work with {\"action\":{\"ship_items\":{\"items\":[{\"itemId\":\"(O)24\",\"count\":1}]}}}. Use current inventory and the player's request to choose items and counts; do not omit the ship_items wrapper.",
    "refill_watering_can": "Refill once on the companion's current map. Omit tiles to use observed native water sources; max_tiles limits candidate sources, not refills. Explicit tiles are alternative water-source tiles, not standing positions. A full can needs no refill. If unreachable, inspect obstacles and decide whether to clear them before retrying or changing source.",
    "water_auto": "Water currently observed dry crops without enumerating every tile. max_tiles caps this batch; omit target_tiles for all observed work, or supply an observed subset for a restricted area. Does not refill the can. Plan refill steps around the observed water capacity.",
    "water_tiles": "Water an explicit observed tile list on the companion's map. Use water_auto for unrestricted farm watering; exact tiles are useful for a selected area or remaining crops after partial completion.",
    "query_route": "Preview reachability without moving. Supply location_id and tile {x,y}; there is no landmark parameter. Omit tile only for a public adjacent-map exit. A failed route does not prove the obstacle is removable: inspect the area before choosing clearing or another route.",
    "observe_farming_helpers": "Observe nearby native water sources, collectible groundItems, standing groundObjects, fertilizer and choppable trees. groundItems are for pickup; groundObjects include weeds/stones/twigs and placed objects, whose itemId/stack describe the object rather than material yield. Map-wide collectible items: observe_production. Nearby scans may be truncated; coordinates do not guarantee reachability.",
    "clear_debris": "Clear observed weeds, stones or twigs for player-authorized construction/clearing or a route obstruction. Player mode also handles pickaxe resource clumps; observe_farm_space reports their footprint and minimum tool upgrade. Any footprint tile identifies the clump; execution selects a reachable hit edge. completedCount counts removed targets, not drops; use native inventory changes and afterWork observations for yield. Protects crops and placed objects; grass/dead crops use cut_grass, wild trees/stumps/logs use chop_tree.",
    "chop_tree": "Chop explicitly observed wild trees, stumps or logs with the native Axe; fruit trees are protected. Check tool capability, stamina and player preservation preferences before clearing a blocked route. Do not remove valuable or reserved trees just to shorten travel.",
    "read_guidance": "Read one packaged topic: crop-selection, farm-region, livestock-processing, procurement-travel, wiki-lookup, daily-rhythm, player-rhythm, execution. No file or source-code access is needed.",
}


class OneOperation(BaseModel):
    model_config = ConfigDict(extra="forbid")

    @model_validator(mode="before")
    @classmethod
    def named_object(cls, value):
        if isinstance(value, dict):
            selected = [name for name, args in value.items() if args is not None]
            if not selected:
                raise ValueError("Choose exactly one named operation: {operation_name: {parameters}}. An empty object does not select an operation; parameter-free operations still need their name, e.g. {water_auto: {}} in action.")
            unknown = set(value) - set(cls.model_fields)
            if unknown:
                raise ValueError(f"Unknown operation key(s): {', '.join(sorted(unknown))}. Put parameters inside a named operation, not directly in this object. For shipping use action.ship_items.items; consult this tool's schema for available operations.")
        return value

    @model_validator(mode="after")
    def exactly_one(self):
        if sum(value is not None for value in self.__dict__.values()) != 1:
            raise ValueError("Choose exactly one named operation and its own parameter object")
        return self

    def selected(self):
        name, value = next((k, v) for k, v in self.__dict__.items() if v is not None)
        return name, value.model_dump(exclude_unset=True)


def operation_description(declaration, *, full=False):
    """The same concise operation help is used by discovery and the eight tools."""
    text = OPERATION_HELP.get(declaration.name) or declaration.description
    if full:
        return text.removeprefix("Stardew Valley (SMAPI), current saved game. ")
    if declaration.name not in {"save_memory", "save_method", "recall_memory", "forget_memory", "inspect_capabilities", "develop_capability", "manage_capability", "prepare_capability_builder"}:
        text = text.split("\n\n", 1)[0]
    return " ".join(text.split()).removeprefix("Stardew Valley (SMAPI), current saved game. ")


def register_game_tools(mcp, implementations, declarations, operations, *, execute_action):
    def model(label, names, *, area_work=False):
        fields = {}
        for name in sorted(names):
            if name not in declarations:
                continue
            source = declarations[name].fn_metadata.arg_model
            parameters = {key: (field.annotation, deepcopy(field)) for key, field in source.model_fields.items()}
            if area_work:
                parameters = {k: v for k, v in parameters.items() if k not in {"tiles", "location_id", "detail"}}
            arguments = create_model(label + name, __config__=ConfigDict(extra="forbid"), **parameters)
            description = None if area_work else operation_description(declarations[name])
            fields[name] = (arguments | None, Field(default=None, description=description))
        if label == "GameAction":
            work = model("OutdoorWork", GEOMETRY_GROUND.keys() & set(names), area_work=True)
            area = create_model("OutdoorArea", __config__=ConfigDict(extra="forbid"),
                                geometry=(OutdoorGeometry, ...), work=(work, ...))
            fields["outdoor_area"] = (area | None, Field(default=None,
                description="Execute one Farm work operation on a line, rectangle, spaced grid or perimeter. One page per call."))
        return create_model(label, __base__=OneOperation, **fields)

    queries = {name for name in declarations if name.startswith(("query_", "observe_"))
               and name != "query_wiki"} | {"work_plan_overview", "get_work_overview", "autonomy_status", "learned_query"}
    Query = model("GameQuery", queries)
    Action = model("GameAction", operations)
    Arrangement = model("Arrangement", {"manage_milestones", "manage_companion", "remember_intent", "manage_goal", "manage_todo", "set_autonomy", "develop_capability", "manage_capability", "prepare_capability_builder"})
    Memory = model("Memory", {"save_memory", "save_method", "forget_memory", "record_decision_note", "answer_player_decision", "say_to_player"})
    Reference = model("Reference", {"recall_memory", "query_wiki", "read_guidance", "inspect_capabilities", "read_reference_image"})

    async def invoke(value):
        name, args = value.selected()
        return await implementations[name](**args)

    async def query_game(query):
        """Read one named query from the game."""
        result = await invoke(query)
        if isinstance(result, Image):
            return CallToolResult(content=[result.to_image_content()], structuredContent={"kind": "map_image"})
        return result
    query_game.__annotations__ = {"query": Query, "return": dict[str, Any]}

    async def submit_work(action):
        """Execute one named action now and return its native result; no queue is saved.

        Required shape: {"action":{"operation_name":{"parameter":value}}}.
        Examples: {"action":{"water_auto":{}}} or
        {"action":{"ship_items":{"items":[{"itemId":"(O)24","count":1}]}}}.
        action={} selects nothing. Do not put items/tiles directly inside action.
        Waits for the native terminal result; do not poll or sleep to finish this action.
        Harvesting and clearing also return ground items and backpack observations.
        Choose pickup, storage or the next action from the returned facts.
        A partial batch does not complete the player's whole goal.
        World and inventory observations may also reflect player actions; do not
        infer personal output or remaining work solely from inventory differences.
        """
        name, args = action.selected()
        if name == "outdoor_area":
            area = action.outdoor_area
            name, args = area.work.selected()
            args["geometry"] = area.geometry.model_dump()
        return compact_action_result(await execute_action(name, args), detail=bool(args.get("detail")))
    submit_work.__annotations__ = {"action": Action, "return": dict[str, Any]}

    async def manage_arrangements(change):
        """Save or change an arrangement, preference or work control using one named operation."""
        return await invoke(change)
    manage_arrangements.__annotations__ = {"change": Arrangement, "return": dict[str, Any]}

    async def remember(entry):
        """Speak with say_to_player, save/correct a natural-language memory or learned method, or answer a decision.

        Example: {"entry":{"save_memory":{"text":"雨天想一起去海边，今天先休息。","scope":"共同约定"}}}.
        save_method keeps an adaptable approach; save_memory keeps preferences and experiences.
        Notes do not execute actions or prove current world state. Changes stay in this companion's memory.
        """
        return await invoke(entry)
    remember.__annotations__ = {"entry": Memory, "return": dict[str, Any]}

    async def consult(request):
        """Recall companion memories or learned methods, read guidance/selected reference images, or look up wiki knowledge.

        Example: {"request":{"recall_memory":{"query":"雨天 海边"}}}.
        Use kind='method' inside recall_memory to find learned approaches; note_id reads a full note.
        Memories preserve prior context; live game observations describe the current world.
        """
        return await invoke(request)
    consult.__annotations__ = {"request": Reference, "return": dict[str, Any]}

    for fn in (query_game, submit_work, manage_arrangements, remember, consult):
        mcp.add_tool(fn)
