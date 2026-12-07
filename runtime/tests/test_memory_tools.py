import asyncio
import json
from unittest.mock import AsyncMock

import pytest
from mcp.server.fastmcp.exceptions import ToolError
from support.mcp_scheduler import _grant_decision
from support.mcp_scheduler import mock_scheduler as _scheduler_fixture

from stardew_ai_runtime.mcp_server import create_mcp_server

mock_scheduler = _scheduler_fixture


@pytest.fixture(autouse=True)
def companion_identity(tmp_path, monkeypatch):
    config = tmp_path / "backend.json"
    config.write_text(json.dumps({"backend": "mcode"}))
    monkeypatch.setenv("STARDEW_CHAT_BACKEND_CONFIG", str(config))
    monkeypatch.setenv("STARDEW_CONNECTION_SOURCE", "builtin")
    (tmp_path / "chat_sessions.json").write_text(json.dumps({"mcode:mock-save-123": "original-session"}))


def test_memory_and_method_survive_server_restart_and_can_be_corrected(tmp_path, mock_scheduler):
    mock_scheduler.run_dir = str(tmp_path)

    async def run():
        server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")
        await server.call_tool("remember", {"entry": {"save_memory": {
            "text": "雨天想和玩家去海边，今天先休息。", "scope": "共同约定"}}})
        await server.call_tool("remember", {"entry": {"save_method": {
            "title": "收获整理", "text": "先看当前收成和可用空间；玩家已收走的部分不用重复处理。"}}})
        restarted = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")
        _, recalled = await restarted.call_tool("consult", {"request": {"recall_memory": {"query": "雨天 海边"}}})
        note = next(n for n in recalled["notes"] if "雨天" in n["text"])
        _, update = await restarted.call_tool("remember", {"entry": {"save_memory": {
            "note_id": note["id"], "text": "雨天有空再去海边，不固定安排。", "scope": "共同约定"}}})
        revised_id = update["note"]["id"]
        _, corrected = await restarted.call_tool("consult", {"request": {"recall_memory": {"note_id": revised_id}}})
        assert corrected["notes"][0]["text"] == "雨天有空再去海边，不固定安排。"
        _, methods = await restarted.call_tool("consult", {"request": {"recall_memory": {"kind": "method"}}})
        assert any(n["title"] == "收获整理" for n in methods["notes"])
        await restarted.call_tool("remember", {"entry": {"forget_memory": {"note_id": revised_id}}})
        _, remaining = await restarted.call_tool("consult", {"request": {"recall_memory": {"query": "雨天 海边"}}})
        assert not any(n["id"] == note["id"] for n in remaining["notes"])
        assert not (tmp_path / "data/work-state.json").exists(), "Notes must not create executable work"

    asyncio.run(run())


def test_notes_can_change_while_work_paused_but_not_from_stale_turn(tmp_path, monkeypatch, mock_scheduler):
    mock_scheduler.run_dir = str(tmp_path)
    data = tmp_path / "data"
    data.mkdir()
    monkeypatch.setenv("STARDEW_LIFE_TURN_ID", "current")
    monkeypatch.setenv("STARDEW_LIFE_SAVE_ID", "mock-save-123")
    lease = data / "life-turn.json"
    lease.write_text(json.dumps({"requestId": "current", "saveId": "mock-save-123", "workBlocked": True}))

    async def run():
        server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")
        await server.call_tool("remember", {"entry": {"save_memory": {"text": "今天只聊天。"}}})
        before = (data / "companion-memory.json").read_bytes()
        lease.write_text(json.dumps({"requestId": "newer", "saveId": "mock-save-123"}))
        with pytest.raises(ToolError, match="STALE_CONVERSATION"):
            await server.call_tool("remember", {"entry": {"save_memory": {"text": "过时回合的修改"}}})
        assert (data / "companion-memory.json").read_bytes() == before

    asyncio.run(run())


def test_pickup_returns_changed_world_without_inferring_inventory_attribution(tmp_path, monkeypatch, mock_scheduler):
    _grant_decision(tmp_path, mock_scheduler)
    monkeypatch.setenv("STARDEW_DECISION_TOKEN", "decision-1")
    mock_scheduler.pickup_items = AsyncMock(return_value={
        "status": "completed", "terminalState": "succeeded", "completedCount": 0,
        "skippedCount": 1, "effects": [{"reasonCode": "no-item"}]})
    mock_scheduler.query_production = AsyncMock(return_value={"locationId": "Farm", "groundItems": [], "groundItemsTruncated": False})
    # The player may have taken items. This observation is not an action delta.
    mock_scheduler.query_inventory = AsyncMock(return_value={"items": [{"itemId": "(O)388", "stack": 2}]})

    async def run():
        server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")
        _, result = await server.call_tool("submit_work", {"action": {"pickup_items": {"tiles": [{"x": 4, "y": 5}]}}})
        assert result["completedCount"] == 0 and result["skippedCount"] == 1
        assert result["afterWork"]["ground"]["groundItems"] == []
        assert result["afterWork"]["inventory"]["items"][0]["stack"] == 2
        assert "not an inventory-delta receipt" in result["afterWork"]["interpretation"]

    asyncio.run(run())


def test_first_memory_call_waits_for_the_actual_provider_session(tmp_path, monkeypatch, mock_scheduler):
    mock_scheduler.run_dir = str(tmp_path)
    sessions = tmp_path / "chat_sessions.json"
    sessions.write_text("{}")
    data = tmp_path / "data"
    data.mkdir()
    monkeypatch.setenv("STARDEW_LIFE_TURN_ID", "first")
    monkeypatch.setenv("STARDEW_LIFE_SAVE_ID", "mock-save-123")
    (data / "life-turn.json").write_text(json.dumps({"requestId": "first", "saveId": "mock-save-123",
        "memoryProvider": "mcode", "memoryConnectionSource": "builtin"}))

    async def run():
        server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")
        async def provider_started():
            await asyncio.sleep(.08)
            sessions.write_text(json.dumps({"mcode:mock-save-123": "actual-first-session"}))
        arrival = asyncio.create_task(provider_started())
        _, saved = await server.call_tool("remember", {"entry": {"save_memory": {"text": "叫玩家小禾。"}}})
        await arrival
        assert saved["status"] == "confirmed"
        assert "saved" in saved["recordingMeaning"] and "not" in saved["recordingMeaning"]
        assert saved["note"]["scope"] == "未指定；按记录语境判断"
        _, recalled = await server.call_tool("consult", {"request": {"recall_memory": {"query": "小禾"}}})
        assert recalled["notes"][0]["id"] == saved["note"]["id"]
    asyncio.run(run())


def test_clear_receipt_keeps_native_measurements_separate_from_targets(tmp_path, monkeypatch, mock_scheduler):
    """Regression: clearing three weeds does not report three units of fiber."""
    _grant_decision(tmp_path, mock_scheduler)
    monkeypatch.setenv("STARDEW_DECISION_TOKEN", "decision-1")
    mock_scheduler.clear_debris = AsyncMock(return_value={
        "status": "executed", "terminalState": "succeeded", "completedCount": 3,
        "effects": [
            {"state": "cleared-weeds", "tile": {"x": 59, "y": 25}, "itemId": "(O)675", "stack": 1},
            {"state": "cleared-weeds", "tile": {"x": 58, "y": 27}, "itemId": "(O)784", "stack": 1},
            {"state": "cleared-weeds", "tile": {"x": 60, "y": 27}, "itemId": "(O)675", "stack": 1}],
        "details": {"inventoryDelta": [], "inventoryDeltaObserved": True,
                    "inventoryDeltaScope": "bound-native-player-command-interval"}})
    mock_scheduler.query_production = AsyncMock(return_value={
        "locationId": "Farm", "groundItems": [], "groundItemsTruncated": False})
    mock_scheduler.query_inventory = AsyncMock(return_value={"items": []})

    async def run():
        server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")
        _, result = await server.call_tool("submit_work", {"action": {"clear_debris": {
            "tiles": [{"x": 59, "y": 25}, {"x": 58, "y": 27}, {"x": 60, "y": 27}]}}})
        assert result["completedCount"] == 3 and result["completedCountUnit"] == "action-targets"
        assert result["details"]["inventoryDelta"] == []
        assert result["details"]["inventoryDeltaObserved"] is True
        assert "not materials obtained" in result["quantityMeaning"]
        assert result["afterWork"]["inventory"]["items"] == []
        assert result["afterWork"]["ground"]["groundItems"] == []

    asyncio.run(run())


def test_forget_experience_by_note_hides_standing_memory_and_its_diary_growth(tmp_path, mock_scheduler):
    from stardew_ai_runtime.memory_archive import MemoryArchive

    mock_scheduler.run_dir = str(tmp_path)
    mock_scheduler.latest_snapshot = {"payload": {"world": {"year": 1, "season": "summer", "dayOfMonth": 4}}}
    sid = "mock-save-123"
    archive = MemoryArchive(tmp_path)
    original = "共同给小提琴曲取名月光圆舞曲。"
    archive.append(sid, event_id="music:player", game_date="1:summer:4", kind="player_chat",
                   text=original, speaker="player", request_id="music")
    archive.append(sid, event_id="other:player", game_date="1:summer:4", kind="player_chat",
                   text="散步时遇到一只白猫。", speaker="player", request_id="other")

    async def run():
        server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")
        async def remember(operation, **kwargs):
            return (await server.call_tool("remember", {"entry": {operation: kwargs}}))[1]
        async def recall(view):
            return (await server.call_tool("consult", {"request": {"recall_memory": {"view": view}}}))[1]

        saved = await remember("save_memory", text=original, intent="standing", source_event_id="music:player")
        await remember("link_experience", topic_id="music", text="小提琴曲的命名", relation="commitment_made",
                       source_event_ids=["music:player"])
        assert original in json.dumps(await recall("notes"), ensure_ascii=False)
        assert original in json.dumps(await recall("diary"), ensure_ascii=False)
        assert "music:player" in json.dumps(await recall("growth"))
        result = await remember("forget_memory", note_id=saved["note"]["id"], withdraw_experience=True)
        assert result["status"] == "confirmed"
        for view in ("notes", "diary", "growth"):
            payload = json.dumps(await recall(view), ensure_ascii=False)
            assert original not in payload and "music:player" not in payload
        assert "other:player" in json.dumps(await recall("diary"))

    asyncio.run(run())


def test_source_free_method_is_a_branch_scoped_self_report(tmp_path, mock_scheduler):
    from stardew_ai_runtime.memory_archive import MemoryArchive

    mock_scheduler.run_dir = str(tmp_path)
    mock_scheduler.latest_snapshot = {"payload": {"world": {"year": 1, "season": "spring", "dayOfMonth": 9}}}
    archive = MemoryArchive(tmp_path)
    sid = "mock-save-123"
    archive.set_branch(sid, "original")
    checkpoint = archive.save_checkpoint(sid, "1:spring:8")

    async def run():
        server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")
        _, saved = await server.call_tool("remember", {"entry": {"save_method": {"title": "仓库",
                           "text": "今天把工具放在门口的箱子里。"}}})
        note = saved["note"]
        kwargs = {"companion_id": note["companionId"]}
        source = archive.evidence(sid, note["provenance"]["sourceEventId"], **kwargs)
        assert source["kind"] == "companion_note" and source["branchId"] == "original"
        archive.load_checkpoint(sid, "reloaded", "1:spring:8", checkpoint=checkpoint)
        _, current = await server.call_tool("consult", {"request": {"recall_memory": {"kind": "method"}}})
        assert current["results"] == []
        _, past = await server.call_tool("consult", {"request": {"recall_memory": {"note_id": note["id"]}}})
        assert past["results"][0]["status"] == "historical"

    asyncio.run(run())


def test_expired_source_cannot_be_replayed_as_new_standing_rule(tmp_path, mock_scheduler):
    from stardew_ai_runtime.memory_archive import MemoryArchive

    sid = "mock-save-123"
    mock_scheduler.run_dir = str(tmp_path)
    world = {"year": 1, "season": "summer", "dayOfMonth": 12}
    mock_scheduler.latest_snapshot = {"payload": {"world": world}}
    archive = MemoryArchive(tmp_path)
    archive.append(sid, event_id="limited", game_date="1:summer:12", kind="player_chat",
                   speaker="player", text="今天暂停修缮。")

    async def run():
        server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")
        async def save(**kwargs):
            return (await server.call_tool("remember", {"entry": {"save_memory": {
                "intent": "agreement", "source_event_id": "limited", **kwargs}}}))[1]

        assert (await save(text="今日暂停修缮", valid_on="1:summer:12"))["status"] == "confirmed"
        assert (await save(text="无限期暂停修缮"))["reason"] == "PLAYER_EVIDENCE_OUTDATED"
        world["dayOfMonth"] = 13
        rejected = await save(text="从今以后暂停修缮。")
        assert rejected["reason"] == "PLAYER_EVIDENCE_OUTDATED"
        _, current = await server.call_tool("consult", {"request": {"recall_memory": {}}})
        assert not current["results"]

    asyncio.run(run())
