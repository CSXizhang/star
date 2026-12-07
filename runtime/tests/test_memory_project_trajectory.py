"""Offline trajectory acceptance. The deterministic reader uses the delivered constraint;
the real compact tool/router and scheduler validate what reaches the native boundary.
"""
import asyncio
import json
from unittest.mock import AsyncMock

import pytest
from support.mcp_scheduler import _grant_decision
from support.mcp_scheduler import mock_scheduler as _scheduler_fixture
from support.prompt_reference import apply

from stardew_ai_runtime.chat_bridge import ActiveChatTask, ChatBridge
from stardew_ai_runtime.mcp_server import create_mcp_server
from stardew_ai_runtime.scheduler import CompanionScheduler

mock_scheduler = _scheduler_fixture

SCENARIOS = [
    ("庭院铺装", "庭院地面统一用木地板。", "接下来庭院地面改用石地板。",
     "place_items", {"木地板": "(O)328", "石地板": "(O)329"}),
    ("海滩采集", "采集时去码头东端。", "以后采集去潮池入口。",
     "pickup_items", {"码头东端": {"x": 38, "y": 13}, "潮池入口": {"x": 19, "y": 7}}),
]


@pytest.mark.parametrize("project,old_words,new_words,action,choices", SCENARIOS,
                         ids=["courtyard-paving", "beach-foraging"])
def test_corrected_player_memory_drives_existing_project_native_parameters(
        tmp_path, monkeypatch, mock_scheduler, project, old_words, new_words, action, choices, record_property):
    sid = "mock-save-123"
    session = "original-session"
    store = _grant_decision(tmp_path, mock_scheduler)
    store.record_request(sid, "project-request", project)
    store.begin_decision(sid, "decision-1", request_id="project-request")
    monkeypatch.setenv("STARDEW_DECISION_TOKEN", "decision-1")
    monkeypatch.setenv("STARDEW_LIFE_SAVE_ID", sid)
    monkeypatch.setenv("STARDEW_CONNECTION_SOURCE", "builtin")
    (tmp_path / "chat_sessions.json").write_text(json.dumps({f"mcode:{sid}": session}))
    bridge = ChatBridge(run_dir=tmp_path, backend="mcode", enable_plan_worker=False)
    bridge._current_game_day_key = "1:spring:9"
    world = {"year": 1, "season": "spring", "dayOfMonth": 9, "timeOfDay": 1230}
    bridge._latest_snapshot_payload = {"world": world, "saveId": sid}
    mock_scheduler.latest_snapshot = {"payload": bridge._latest_snapshot_payload}
    native = CompanionScheduler.__new__(CompanionScheduler)
    native._execute_native_action = AsyncMock(return_value={
        "terminalState": "succeeded", "status": "executed", "commandId": "verified-native",
        "completedCount": 1, "effects": []})
    setattr(mock_scheduler, action, getattr(native, action))
    mock_scheduler.query_farm_space = AsyncMock(return_value={"capturedRevision": 3, "occupants": []})
    mock_scheduler.query_inventory = AsyncMock(return_value={"items": []})
    mock_scheduler.query_production = AsyncMock(return_value={"groundItems": []})

    def turn(request, goal=None):
        monkeypatch.setenv("STARDEW_LIFE_TURN_ID", request)
        lease = {"requestId": request, "saveId": sid, "memoryProvider": "mcode",
                 "memoryConnectionSource": "builtin", "goalScope": goal}
        (tmp_path / "data/life-turn.json").write_text(json.dumps(lease))

    async def run():
        server = create_mcp_server(run_dir=tmp_path, scheduler=mock_scheduler, surface="light")
        assert len(await server.list_tools()) == 8

        async def call(name, envelope, operation, arguments):
            _, result = await server.call_tool(name, {envelope: {operation: arguments}})
            return result

        turn("project-request")
        created = await call("manage_arrangements", "change", "manage_goal", {"action": "create", "text": project})
        goal = created["goal"]["id"]
        assert created["goal"]["constraints"]["playerRequestId"] == "project-request"
        bridge._record_player_words(sid, "unrelated", "档案历史" * 6000)
        turn("first", goal)
        bridge._record_player_words(sid, "first", old_words)
        saved = await call("remember", "entry", "save_memory", {"text": old_words, "intent": "agreement"})
        previous = saved["note"]["id"]
        task = ActiveChatTask("first", sid, goal_scope=goal)
        key, full, baseline = bridge._prepare_prompt_delivery(task, session, "实时上下文：{}", None)
        assert "档案历史" not in full
        record_property("initial_context_bytes", len(full.encode()))
        initial = apply(full, None)
        assert initial["effectivePlayerConstraints"]["entries"][0]["text"] == old_words
        bridge._acknowledge_prompt_delivery(key, baseline, sid, session)

        paused = await call("manage_arrangements", "change", "manage_goal", {"action": "pause", "goal_id": goal})
        assert paused["goal"]["status"] == "paused"
        turn("no-source", goal)
        rejected = await call("remember", "entry", "save_memory", {"text": "无依据更改", "note_id": previous})
        assert rejected["reason"] == "PLAYER_EVIDENCE_REQUIRED"

        world["season"] = "summer"
        bridge._current_game_day_key = "1:summer:9"
        turn("edit", goal)
        bridge._record_player_words(sid, "edit", new_words)
        updated = await call("remember", "entry", "save_memory", {"text": new_words, "note_id": previous})
        current = updated["note"]["id"]
        assert updated["note"]["derivedFrom"] == [previous]
        world["season"] = "fall"
        bridge._current_game_day_key = "1:fall:9"
        turn("resume", goal)
        resumed = await call("manage_arrangements", "change", "manage_goal", {"action": "resume", "goal_id": goal})
        assert resumed["goal"]["id"] == goal and resumed["goal"]["status"] == "active"
        task = ActiveChatTask("resume", sid, goal_scope=goal)
        for _ in range(2):  # No acknowledgement for the first attempt.
            key, delta, pending = bridge._prepare_prompt_delivery(task, session, "实时上下文：{}", None)
            assert delta.startswith("上下文增量：") and len(delta.encode()) < 8000
            visible = apply(delta, initial)["effectivePlayerConstraints"]["entries"]
            assert [row["id"] for row in visible] == [current] and old_words not in delta
        record_property("correction_delta_bytes", len(delta.encode()))
        bridge._acknowledge_prompt_delivery(key, pending, sid, session)
        assert new_words not in bridge._prepare_prompt_delivery(task, session, "实时上下文：{}", None)[1]

        turn("resume", goal)
        goals = await call("manage_arrangements", "change", "manage_goal", {"action": "list"})
        assert any(g["id"] == goal for g in goals["goals"])
        assert goals["effectivePlayerConstraints"]["entries"][0]["id"] == current
        old = await call("consult", "request", "recall_memory", {"note_id": previous})
        assert old["results"][0]["superseded_by"] == current
        assert old["results"][0]["provenance"]["gameDate"] == "1:spring:9"
        evidence = await call("consult", "request", "recall_memory", {
            "view": "evidence", "event_id": visible[0]["provenance"]["sourceEventId"]})
        assert evidence["event"]["gameDate"] == "1:summer:9"
        assert evidence["event"]["text"] == new_words and evidence["event"]["requestId"] == "edit"

        # Deterministic substitute for the model: resolve the new prose against scenario observations.
        selected, = [value for label, value in choices.items() if label in visible[0]["text"]]
        if action == "place_items":
            params = {"item_id": selected, "tiles": [{"x": 7, "y": 9}]}
        else:
            params = {"tiles": [selected], "location_id": "Beach"}
        result = await call("submit_work", "action", action, params)
        assert result["commandId"] == "verified-native"
        operation, wire = native._execute_native_action.await_args.args
        assert operation == action.replace("_", "-")
        record_property("native_operation", operation)
        record_property("native_parameters", json.dumps(wire))
        if action == "place_items":
            assert wire["itemId"] == choices["石地板"]
        else:
            assert wire["tiles"] == [choices["潮池入口"]] and wire["locationId"] == "Beach"
        receipt = await call("consult", "request", "recall_memory", {
            "view": "evidence", "event_id": "action:verified-native:succeeded"})
        assert receipt["event"]["gameDate"] == "1:fall:9"
        assert receipt["event"]["goalId"] == goal and receipt["event"]["details"]["receipt"]["completedCount"] == 1

    asyncio.run(run())
