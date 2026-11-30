import asyncio
from unittest.mock import AsyncMock

import pytest
from mcp.server.fastmcp.exceptions import ToolError
from support.mcp_scheduler import _grant_decision
from support.mcp_scheduler import mock_scheduler as _scheduler_fixture

from stardew_ai_runtime.mcp_server import create_mcp_server
from stardew_ai_runtime.scheduler import CompanionScheduler

mock_scheduler = _scheduler_fixture


def test_overview_and_preview_keep_paving_under_lights_and_observe_far_side(
    tmp_path, mock_scheduler
):
    native = {
        "locationId": "Farm",
        "width": 6,
        "height": 3,
        "mapWidth": 30,
        "mapHeight": 20,
        "offset": {"x": 10, "y": 5},
        "capturedRevision": 12,
        "warps": [],
        "outdoorLayers": {
            "groundRows": ["...PPP", "...~gT", ".C.###"],
            "objectRows": ["    L ", "  E   ", "   AAB"],
            "buildings": [],
        },
    }
    sched = CompanionScheduler.__new__(CompanionScheduler)
    sched._execute_native_action = AsyncMock(return_value={"details": {"farmSpace": native}})
    mock_scheduler.query_farm_space = sched.query_farm_space
    _grant_decision(tmp_path, mock_scheduler)
    server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")

    async def run():
        _, result = await server.call_tool(
            "query_game",
            {
                "query": {
                    "observe_farm_space": {"geometry": {"x": 10, "y": 5, "width": 6, "height": 3}}
                }
            },
        )
        view = result["outdoorOverview"]
        assert view["scope"] == "region" and view["rows"] == ["...PLP", "..E~gT", ".C.AAB"]
        assert view["improvedTiles"] == 4  # Three paved tiles (one under a lamp) and one crop.
        assert view["pavedNetworks"]["largest"] == [
            {"x": 13, "y": 5, "width": 3, "height": 1, "tiles": 3}
        ]
        assert view["largestOpenRectangle"] == {"x": 10, "y": 5, "width": 2, "height": 2}
        assert {"x": 12, "y": 6, "reason": "entrance or approach"} in result["placementPreview"][
            "withheld"
        ]
        sched._execute_native_action.assert_awaited_once_with(
            "inspect-location",
            {
                "locationId": "Farm",
                "overviewOnly": True,
                "region": {"x": 10, "y": 5, "width": 6, "height": 3},
            },
            tiles=[],
        )

    asyncio.run(run())


def test_geometry_partial_preserves_gate_and_road_and_reports_unattempted_tail(
    tmp_path, mock_scheduler
):
    store = _grant_decision(tmp_path, mock_scheduler)
    rows = ["..E.", "P...", "...."]
    view = {
        "offset": {"x": 0, "y": 0},
        "width": 4,
        "height": 3,
        "mapWidth": 4,
        "mapHeight": 3,
        "capturedRevision": 8,
        "improvedTiles": 1,
        "rows": rows,
    }
    mock_scheduler.query_farm_space = AsyncMock(
        side_effect=[
            {"outdoorOverview": view},
            {
                "outdoorOverview": {
                    **view,
                    "rows": ["F.E.", *rows[1:]],
                    "capturedRevision": 9,
                    "improvedTiles": 2,
                }
            },
            {"capturedRevision": 9, "occupants": []},
        ]
    )
    mock_scheduler.place_items = AsyncMock(
        return_value={
            "terminalState": "partially-succeeded",
            "completedCount": 1,
            "effects": [
                {"state": "placed", "tile": {"x": 0, "y": 0}},
                {"state": "skipped", "tile": {"x": 3, "y": 0}, "reason": "missing-materials"},
            ],
        }
    )
    server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")

    async def run():
        shape = {
            "shape": "border",
            "x": 0,
            "y": 0,
            "width": 4,
            "height": 3,
            "limit": 5,
            "exclude": [{"x": 1, "y": 0, "width": 1, "height": 1}],
        }
        action = {"geometry": shape, "work": {"place_items": {"item_id": "(O)322"}}}
        with pytest.raises(ToolError):
            await server.call_tool(
                "submit_work",
                {
                    "action": {
                        "outdoor_area": {
                            **action,
                            "work": {
                                "place_items": {"item_id": "(O)322", "tiles": [{"x": 1, "y": 2}]}
                            },
                        }
                    }
                },
            )
        _, result = await server.call_tool("submit_work", {"action": {"outdoor_area": action}})
        batch = result["geometryBatch"]
        assert (
            batch["footprintTargets"],
            batch["candidateTargets"],
            batch["nextOffset"],
            batch["unsubmittedCount"],
        ) == (9, 7, 5, 4)
        assert batch["withheld"] == [{"x": 2, "y": 0, "reason": "entrance or approach"}]
        assert batch["regionReview"]["improvedTilesAfter"] == 2
        assert batch["regionReview"]["visibleChanges"] == [{"from": ".", "to": "F", "tiles": 1}]
        assert result["remainingWork"]["unresolvedTargets"] == [
            {"x": 3, "y": 0, "reason": "missing-materials"},
            {"x": 3, "y": 1, "reason": "completion-unconfirmed"},
            {"x": 3, "y": 2, "reason": "completion-unconfirmed"},
        ]
        assert mock_scheduler.place_items.await_args.kwargs["tiles"] == batch["submittedTiles"]
        mock_scheduler.place_items.assert_awaited_once()
        assert not store.state("mock-save-123").tasks

    asyncio.run(run())


def test_material_quote_reaches_native_without_crafting_or_spending(tmp_path, mock_scheduler):
    sched = CompanionScheduler.__new__(CompanionScheduler)
    quote = {
        "quantity": 144,
        "craftIterations": 30,
        "countPerCraft": 4,
        "materials": [
            {
                "itemId": "388",
                "required": 60,
                "backpack": 15,
                "farmChests": 28,
                "missing": 17,
                "withdraw": [{"tile": {"x": 3, "y": 8}, "itemId": "(O)388", "count": 28}],
            }
        ],
    }
    sched._execute_native_action = AsyncMock(return_value={"details": {"crafting": quote}})
    mock_scheduler.query_crafting = sched.query_crafting
    _grant_decision(tmp_path, mock_scheduler)
    server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")

    async def run():
        query = {"quantity": 144, "recipe_name": "Wood Path"}
        with pytest.raises(ToolError):
            await server.call_tool(
                "query_game", {"query": {"observe_crafting": {**query, "building_type": "Barn"}}}
            )
        _, result = await server.call_tool("query_game", {"query": {"observe_crafting": query}})
        assert result == quote
        sched._execute_native_action.assert_awaited_once_with(
            "inspect-crafting",
            {"locationId": "Farm", "requiredQuantity": 144, "recipeName": "Wood Path"},
            tiles=[],
        )

    asyncio.run(run())


def test_resumed_spaced_batch_rechecks_changed_tiles_and_keeps_legal_overlays(
    tmp_path, mock_scheduler
):
    _grant_decision(tmp_path, mock_scheduler)
    view = {
        "offset": {"x": 7, "y": 3},
        "width": 7,
        "height": 1,
        "improvedTiles": 2,
        "capturedRevision": 10,
        "rows": ["..T.P.C"],
    }
    mock_scheduler.query_farm_space = AsyncMock(return_value={"outdoorOverview": view})
    mock_scheduler.place_items = AsyncMock(
        return_value={"terminalState": "succeeded", "completedCount": 1}
    )
    server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")

    async def run():
        shape = {"x": 7, "y": 3, "width": 7, "height": 1, "spacing": 2, "offset": 2}
        area = {"geometry": shape, "work": {"place_items": {"item_id": "(O)93"}}}
        _, closed = await server.call_tool("submit_work", {"action": {"outdoor_area": area}})
        assert closed["status"] == "no-work"
        assert [t["reason"] for t in closed["geometryBatch"]["withheld"]] == ["paving", "crop"]
        mock_scheduler.place_items.assert_not_awaited()
        shape["allow_on_paths"] = True
        _, result = await server.call_tool("submit_work", {"action": {"outdoor_area": area}})
        assert result["geometryBatch"]["nextOffset"] is None
        mock_scheduler.place_items.assert_awaited_once_with(
            tiles=[{"x": 11, "y": 3}], item_id="(O)93", location_id="Farm"
        )

    asyncio.run(run())
