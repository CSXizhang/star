"""Life-chat service and ChatBridge life.* wiring tests (contract §1/§2/§4)."""
import asyncio
import json
import os
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

from stardew_ai_runtime.chat_bridge import ActiveChatTask, ChatBridge
from stardew_ai_runtime.life_chat import (
    LifeChatService,
    _life_session_key,
)
from stardew_ai_runtime.mcp_server import LIFE_TOOLS, create_mcp_server
from stardew_ai_runtime.plan_executor import (
    StepExecution,
    classify_step_outcome,
    normalise_native_result,
)


def _bridge(tmp_path) -> ChatBridge:
    return ChatBridge(run_dir=tmp_path, enable_plan_worker=False)


def _sent_payloads(ws) -> list[dict]:
    return [json.loads(call[0][0]) for call in ws.send_text.call_args_list]


# ---------------------------------------------------------------- life_chat unit

def test_chat_and_work_share_provider_save_key() -> None:
    assert _life_session_key("kimi", "Save1") == "kimi:Save1"
    assert _life_session_key("mcode", "Save1") != _life_session_key("kimi", "Save1")


def test_life_session_survives_revision_change(tmp_path) -> None:
    sessions: dict[str, str] = {}
    fingerprints: dict[str, str] = {}
    svc = LifeChatService(
        backend_name="kimi",
        sessions=sessions,
        sessions_file=tmp_path / "chat_sessions.json",
        fingerprints=fingerprints,
        fingerprints_file=tmp_path / "life_fp.json",
    )
    assert svc.rotate_if_needed("Save1", 0, 0) is None
    svc.record_session_id("Save1", "cid-1")
    assert svc.rotate_if_needed("Save1", 0, 0) == "cid-1"
    # Current profile/memory facts refresh without replacing conversation history.
    assert svc.rotate_if_needed("Save1", 1, 0) == "cid-1"
    assert svc.get_session_id("Save1") == "cid-1"


def test_life_unknown_context_checkpoint_counts_only_consecutive_unknown_turns(tmp_path) -> None:
    svc = LifeChatService("agy", {}, tmp_path / "chat_sessions.json", {}, tmp_path / "life_fp.json")
    svc.record_fingerprint("Save1", 0, 0)
    svc.record_session_id("Save1", "cid-1")
    for _ in range(19):
        svc.record_context("Save1", "cid-1", 1000)
    svc.record_context("Save1", "cid-1", None)
    assert svc.rotate_if_needed("Save1", 0, 0) == "cid-1"
    state = json.loads((tmp_path / "life-context.json").read_text(encoding="utf-8"))["agy:Save1"]
    assert state["turns"] == 20
    assert state["unmeasuredTurns"] == 1
    for _ in range(18):
        svc.record_context("Save1", "cid-1", None)
    assert svc.rotate_if_needed("Save1", 0, 0) == "cid-1"
    svc.record_context("Save1", "cid-1", None)
    assert svc.rotate_if_needed("Save1", 0, 0) == "cid-1"


def test_life_measured_context_resets_unknown_streak_across_restart_and_session_change(tmp_path) -> None:
    sessions, fingerprints = {}, {}
    svc = LifeChatService("agy", sessions, tmp_path / "chat_sessions.json", fingerprints,
                          tmp_path / "life_fp.json", request_checkpoint=3)
    svc.record_fingerprint("Save1", 0, 0)
    svc.record_session_id("Save1", "cid-1")
    for size in (None, None, 1000, None):
        svc.record_context("Save1", "cid-1", size)
    restarted = LifeChatService("agy", sessions, tmp_path / "chat_sessions.json", fingerprints,
                                tmp_path / "life_fp.json", request_checkpoint=3)
    assert restarted.rotate_if_needed("Save1", 0, 0) == "cid-1"
    restarted.record_context("Save1", "cid-1", None)
    assert restarted.rotate_if_needed("Save1", 0, 0) == "cid-1"
    restarted.record_session_id("Save1", "cid-2")
    restarted.record_context("Save1", "cid-2", None)
    assert restarted.rotate_if_needed("Save1", 0, 0) == "cid-2"
    restarted.record_context("Save1", "cid-2", None)
    assert restarted.rotate_if_needed("Save1", 0, 0) == "cid-2"
    restarted.record_context("Save1", "cid-2", None)
    assert restarted.rotate_if_needed("Save1", 0, 0) == "cid-2"


def test_life_legacy_context_retains_unknown_turn_checkpoint_fallback(tmp_path) -> None:
    context_path = tmp_path / "life-context.json"
    context_path.write_text(json.dumps({"life:agy:Save1": {
        "session": "cid-1", "latestInput": None, "turns": 19,
    }}), encoding="utf-8")
    sessions, fingerprints = {}, {}
    svc = LifeChatService("agy", sessions, tmp_path / "chat_sessions.json", fingerprints,
                          tmp_path / "life_fp.json")
    svc.record_fingerprint("Save1", 0, 0)
    svc.record_session_id("Save1", "cid-1")
    assert svc.rotate_if_needed("Save1", 0, 0) == "cid-1"
    svc.record_context("Save1", "cid-1", None)
    assert svc.rotate_if_needed("Save1", 0, 0) == "cid-1"
    # A legacy state already at the checkpoint still rotates without a new turn.
    state = json.loads(context_path.read_text(encoding="utf-8"))
    state["agy:Save1"].pop("unmeasuredTurns")
    context_path.write_text(json.dumps(state), encoding="utf-8")
    restarted = LifeChatService("agy", sessions, tmp_path / "chat_sessions.json", fingerprints,
                                tmp_path / "life_fp.json")
    restarted.record_session_id("Save1", "cid-1")
    assert restarted.rotate_if_needed("Save1", 0, 0) == "cid-1"


def test_life_system_prompt_contains_profile_memory_and_work() -> None:
    profile = {"companionName": "小星", "personality": "tsundere", "playStyle": "earn"}
    memory = {"agreements": [{"text": "每天浇水"}], "preferences": []}
    work = {"mode": "free", "goal": "优先赚钱"}
    prompt = LifeChatService.build_system_prompt(profile, memory, work, mode="chat")
    facts = json.loads(prompt.split("实时上下文：", 1)[1])
    assert facts["profile"]["companionName"] == "小星"
    assert "嘴硬心软" in facts["profile"]["personalityStyle"]
    assert facts["memory"] == memory and facts["work"] == work
    assert prompt == LifeChatService.build_system_prompt(profile, memory, work, mode="plan")


def test_plan_prompt_contains_current_milestones_as_data() -> None:
    milestones = [{"id": "spring-egg-festival-strawberry:y1", "status": "suggested", "daysUntil": 2}]
    prompt = LifeChatService.build_system_prompt(None, None, {"mode": "free"}, mode="plan", milestones=milestones)
    facts = json.loads(prompt.split("实时上下文：", 1)[1])
    assert facts["milestones"] == milestones
    assert "node_id使用真实节点id" not in prompt


def test_milestone_care_prompt_mentions_node_details() -> None:
    profile = {"companionName": "阿星", "personality": "gentle", "playStyle": "earn",
               "careFrequency": "chatty", "onboarded": True, "skipped": False}
    prompt = LifeChatService.build_care_prompt(
        profile,
        None,
        "milestone",
        "1:spring:12",
        None,
        "节点「蛋蛋节买草莓种子」目标1:spring:13（还有1天），首个准备缺口：预留资金",
    )
    assert "计划提醒" in prompt
    assert "蛋蛋节买草莓种子" in prompt
    assert "刚刚完成的事情" not in prompt


# ---------------------------------------------------------------- mcp life surface
def test_chat_and_work_expose_the_same_tools() -> None:
    async def run():
        chat = create_mcp_server(scheduler=MagicMock(), surface="life")
        work = create_mcp_server(scheduler=MagicMock(), surface="light")
        assert {t.name for t in await chat.list_tools()} == {t.name for t in await work.list_tools()} == LIFE_TOOLS
        assert "submit_work" in LIFE_TOOLS and "query_game" in LIFE_TOOLS
        assert "dispatch_plan_operation" not in LIFE_TOOLS
    asyncio.run(run())


def test_occupied_round_uses_live_tools_without_inheriting_decision_token(tmp_path, monkeypatch) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        captured: dict[str, object] = {}

        class _FakeBackend:
            def run(self, active_task, session_id, prompt):
                captured["surface"] = os.environ.get("STARDEW_MCP_SURFACE")
                captured["token"] = os.environ.get("STARDEW_DECISION_TOKEN")
                captured["session_id"] = session_id
                captured["prompt"] = prompt
                return {"success": True, "response": "早上好呀", "conversation_id": "life-cid-1"}

        monkeypatch.setattr(bridge, "_get_backend", lambda: _FakeBackend())
        begin_decision = MagicMock()
        monkeypatch.setattr(bridge._work_store, "begin_decision", begin_decision)
        monkeypatch.setenv("STARDEW_DECISION_TOKEN", "work-token")
        monkeypatch.setenv("STARDEW_MCP_SURFACE", "internal")
        with patch("stardew_ai_runtime.compatibility.assert_native_compatible"):
            result = await asyncio.get_running_loop().run_in_executor(
                None,
                bridge._execute_life_turn,
                ActiveChatTask(request_id="life-1", save_id="Save1", execution_deferred=True),
                None,
                "prompt",
            )
        assert result["success"] is True
        assert captured["surface"] == "light"
        assert captured["token"] is None
        assert begin_decision.call_count == 0
        # The surrounding work-token env is restored after the life turn.
        assert os.environ.get("STARDEW_DECISION_TOKEN") == "work-token"
        assert os.environ.get("STARDEW_MCP_SURFACE") == "internal"
        # Scheduler/autonomy state untouched: no autonomy state file was created.
        assert not (tmp_path / "data" / "autonomy-state.json").exists()

    asyncio.run(run())


# ---------------------------------------------------------------- life chat turn
def test_life_chat_turn_replies_completed_without_token_fields(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        bridge._profile_store.set(
            "Save1", {"onboarded": True, "personality": "gentle"}, expected_revision=0
        )
        ws = AsyncMock()
        with patch.object(
            bridge, "_execute_life_turn",
            return_value={"success": True, "response": "今天过得怎么样？", "conversation_id": "life-cid-9"},
        ) as turn:
            await bridge._handle_life_chat_submit(ws, {
                "payload": {"requestId": "life-req-1", "saveId": "Save1",
                            "mode": "chat", "text": "在吗", "source": "life-menu"},
            }, "Save1")
        assert turn.call_count == 1
        prompt = turn.call_args[0][2]
        assert "玩家说：在吗" in prompt
        replies = _sent_payloads(ws)
        assert [r["payload"]["status"] for r in replies if r["messageType"] == "life.chat.reply"] == ["processing", "completed"]
        assert any(r["messageType"] == "autonomy.state" and "usageTodayText" in r["payload"] for r in replies)
        final = replies[-1]["payload"]
        assert final["requestId"] == "life-req-1"
        assert final["replyText"] == "今天过得怎么样？"
        assert "tokensUsed" not in final
        assert "conversationId" not in final
        # The life session id is persisted under the life: namespaced key.
        assert bridge._life_chat.get_session_id("Save1") == "life-cid-9"

    asyncio.run(run())


def test_life_chat_turn_failed_model_still_reaches_terminal(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        ws = AsyncMock()
        with patch.object(
            bridge, "_execute_life_turn",
            return_value={"success": False, "response": "", "error": "RESOURCE_EXHAUSTED"},
        ):
            await bridge._handle_life_chat_submit(ws, {
                "payload": {"requestId": "life-req-2", "saveId": "Save1",
                            "mode": "chat", "text": "嗨"},
            }, "Save1")
        replies = _sent_payloads(ws)
        assert replies[-1]["payload"]["status"] == "failed"
        assert replies[-1]["payload"]["error"] == "RESOURCE_EXHAUSTED"

    asyncio.run(run())


def test_life_session_keeps_history_when_memory_changes(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        ws = AsyncMock()
        seen_cids: list[object] = []

        def _fake_turn(task, cid, prompt, mode="chat"):
            seen_cids.append(cid)
            return {"success": True, "response": "好", "conversation_id": f"cid-{len(seen_cids)}"}

        with patch.object(bridge, "_execute_life_turn", side_effect=_fake_turn):
            await bridge._handle_life_chat_submit(ws, {
                "payload": {"requestId": "r1", "saveId": "Save1", "mode": "chat", "text": "你好"},
            }, "Save1")
            assert seen_cids == [None]
            # A memory revision is current context, not a new provider session.
            bridge._memory_store.add("Save1", kind="agreement", text="晚上八点上线",
                                     source="player", game_date="1:spring:1",
                                     expected_revision=0)
            await bridge._handle_life_chat_submit(ws, {
                "payload": {"requestId": "r2", "saveId": "Save1", "mode": "chat", "text": "记住啦"},
            }, "Save1")
            assert seen_cids[1] == "cid-1"

    asyncio.run(run())


# ---------------------------------------------------------------- queueing
def test_life_submit_while_busy_queues_then_drains_to_terminal(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        ws = AsyncMock()
        await bridge._busy_lock.acquire()
        try:
            for i, req in enumerate(["q-1", "q-2"]):
                await bridge._handle_life_chat_submit(ws, {
                    "payload": {"requestId": req, "saveId": "Save1",
                                "mode": "chat", "text": f"消息{i}"},
                }, "Save1")
                queued = _sent_payloads(ws)[-1]["payload"]
                assert queued["status"] == "queued"
                assert queued["queuePosition"] == i + 1
            assert len(bridge._life_queue) == 2
        finally:
            bridge._busy_lock.release()
        with patch.object(
            bridge, "_execute_life_turn",
            side_effect=lambda task, cid, prompt: {
                "success": True, "response": f"回复{task.request_id}", "conversation_id": None,
            },
        ):
            await bridge._drain_life_queue(ws)
        # FIFO: both queued submits reached a terminal state, in order.
        terminals = [
            r["payload"] for r in _sent_payloads(ws)
            if r["payload"]["status"] in {"completed", "failed"}
        ]
        assert [t["requestId"] for t in terminals] == ["q-1", "q-2"]
        assert bridge._life_queue == []

    asyncio.run(run())


def test_queued_life_submit_drains_after_work_turn_finishes(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        ws = AsyncMock()
        # A life message arrives while the single model slot is taken.
        await bridge._busy_lock.acquire()
        try:
            await bridge._handle_life_chat_submit(ws, {
                "payload": {"requestId": "life-q", "saveId": "Save1",
                            "mode": "chat", "text": "排队消息"},
            }, "Save1")
            assert _sent_payloads(ws)[-1]["payload"]["status"] == "queued"
        finally:
            bridge._busy_lock.release()

        with patch.object(
            bridge, "_execute_turn",
            return_value={"success": True, "response": "作业完成",
                          "conversation_id": None, "usage": None},
        ), patch.object(
            bridge, "_execute_life_turn",
            return_value={"success": True, "response": "排到你啦", "conversation_id": None},
        ):
            await bridge.handle_chat_submit(ws, "work-req", "把南瓜收一下", "Save1")
            # The work turn's finally schedules the drain; give it a few loop ticks.
            for _ in range(20):
                await asyncio.sleep(0.01)
        statuses = [
            (r["payload"].get("requestId"), r["payload"]["status"])
            for r in _sent_payloads(ws)
        ]
        assert ("life-q", "queued") in statuses
        assert ("life-q", "completed") in statuses
        assert bridge._life_queue == []

    asyncio.run(run())


# ---------------------------------------------------------------- profile / memory messages
def test_life_profile_get_set_roundtrip(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        ws = AsyncMock()
        await bridge._handle_life_message(ws, "life.profile.get", {
            "payload": {"requestId": "g1", "saveId": "Save1"},
        }, "Save1")
        state = next(r for r in _sent_payloads(ws) if r["messageType"] == "life.profile.state")
        assert state["messageType"] == "life.profile.state"
        assert state["payload"]["status"] == "confirmed"
        assert state["payload"]["profile"] is None
        work = state["payload"]["work"]
        assert work["mode"] in {"free", "command"}
        assert "activeGoals" in work and "recentTodos" in work and "waitingConditions" in work

        await bridge._handle_life_message(ws, "life.profile.set", {
            "payload": {"requestId": "s1", "saveId": "Save1", "expectedRevision": 0,
                        "patch": {"onboarded": True, "companionName": "阿星"}},
        }, "Save1")
        state = _sent_payloads(ws)[-1]["payload"]
        assert state["status"] == "confirmed"
        assert state["profileRevision"] == 1
        assert state["profile"]["onboarded"] is True

        # Stale revision is rejected without overwriting.
        await bridge._handle_life_message(ws, "life.profile.set", {
            "payload": {"requestId": "s2", "saveId": "Save1", "expectedRevision": 0,
                        "patch": {"companionName": "篡改"}},
        }, "Save1")
        state = _sent_payloads(ws)[-1]["payload"]
        assert state["status"] == "rejected"
        assert state["reason"] == "STALE_REVISION"
        assert bridge._profile_store.get("Save1")["profile"]["companionName"] == "阿星"

    asyncio.run(run())


def test_life_memory_list_and_edit(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        ws = AsyncMock()
        await bridge._handle_life_message(ws, "life.memory.list", {
            "payload": {"requestId": "m1", "saveId": "Save1"},
        }, "Save1")
        state = _sent_payloads(ws)[-1]
        assert state["messageType"] == "life.memory.state"
        assert state["payload"]["entries"] == []
        assert state["payload"]["memoryRevision"] == 0

        await bridge._handle_life_message(ws, "life.memory.edit", {
            "payload": {"requestId": "m2", "saveId": "Save1", "expectedRevision": 0,
                        "op": "add", "kind": "agreement", "text": "每天给鸡喂食"},
        }, "Save1")
        state = _sent_payloads(ws)[-1]["payload"]
        assert state["status"] == "confirmed"
        assert state["memoryRevision"] == 1
        assert state["entries"][0]["source"] == "player"

        # Invalid edits are rejected with a reason on the wire, not an exception.
        await bridge._handle_life_message(ws, "life.memory.edit", {
            "payload": {"requestId": "m4", "saveId": "Save1", "expectedRevision": 99,
                        "op": "delete", "id": "不存在"},
        }, "Save1")
        state = _sent_payloads(ws)[-1]["payload"]
        assert state["status"] == "rejected"
        assert state["reason"] in {"STALE_REVISION", "NOT_FOUND"}

    asyncio.run(run())


def test_f8_diary_links_revisions_and_keeps_player_words_after_withdrawal(tmp_path):
    async def run():
        bridge = _bridge(tmp_path)
        bridge._current_game_day_key = "1:spring:7"
        bridge._latest_snapshot_payload = {"world": {"timeOfDay": 910}}
        ws = AsyncMock()

        async def send(request, op=None, journal=None, **fields):
            payload = dict(requestId=request, saveId="Save1", **fields)
            if op:
                payload["op"] = op
            if journal is not None:
                payload["journal"] = journal
            await bridge._handle_life_message(ws, "life.memory.edit" if op else "life.memory.list",
                                              {"payload": payload}, "Save1")
            state = _sent_payloads(ws)[-1]["payload"]
            assert state["status"] == "confirmed", state
            return state["entries"]

        added = await send("source", "add", kind="agreement", text="保留南边的树", expectedRevision=0)
        old = added[0]["id"]
        await send("change", "correct", {"view": "notes"}, id=old, text="保留东边的树")
        current, = await send("find", journal={"view": "notes"})
        versions = await send("versions", journal={"view": "versions", "sourceRef": current["id"]})
        assert {row["text"] for row in versions} == {"保留南边的树", "保留东边的树"}
        source, = await send("open", journal={"view": "evidence", "sourceRef": current["sourceEventId"]})
        assert "910" in source["detail"] and source["text"] == "保留东边的树"
        await send("hide", "delete", {"view": "notes"}, id=current["id"])
        assert not await send("again", journal={"view": "notes"})
        raw = await send("raw", journal={"view": "date", "gameDate": "1:spring:7"})
        original = next(row for row in raw if row["text"] == "保留南边的树")
        await send("withdraw-event", "delete", {"view": "events"}, id=original["id"])
        assert not await send("hidden", journal={"view": "evidence", "sourceRef": original["id"]})
        await send("another", "add", kind="agreement", text="保留果树", expectedRevision=3)
        await send("hide-basis", "delete", {"view": "events"}, id="memory-edit:another")
        assert not await send("legacy-list")
        edited = await send("surviving", "add", kind="preference", text="多种春花", expectedRevision=4)
        assert [item["text"] for item in edited] == ["多种春花"]

    asyncio.run(run())


def test_f8_season_opens_day_summary_then_original_receipt(tmp_path):
    from stardew_ai_runtime.diary_bridge import diary_reply
    from stardew_ai_runtime.memory_archive import MemoryArchive
    bridge = _bridge(tmp_path)
    archive = MemoryArchive(tmp_path)
    day = "1:spring:7"
    archive.append("Save1", event_id="a1", game_date=day, kind="action_receipt", action_id="command",
                   text="清除树桩，实际完成二处", details={"completedCount": 2})
    archive.maintain("Save1", day)

    def query(view, **filters):
        state = diary_reply(bridge, "life.memory.list", {"saveId": "Save1", "requestId": "r",
                            "journal": {"view": view, **filters}}, "Save1")
        return state.payload["entries"]

    season, = query("date", gameDate="1:spring")
    assert season["kind"] == "季度回顾"
    summary, = query("day", sourceRef=season["sourceEventId"])
    assert summary["kind"] == "当日概述"
    original, = query("day-raw", sourceRef=summary["sourceEventId"])
    assert original["id"] == "a1" and original["text"] == "清除树桩，实际完成二处"


def test_life_chat_submit_invalid_payload_gets_failed_terminal(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        ws = AsyncMock()
        await bridge._handle_life_chat_submit(ws, {
            "payload": {"requestId": "bad-1", "saveId": "Save1",
                        "mode": "chat", "text": ""},
        }, "Save1")
        reply = _sent_payloads(ws)[-1]
        assert reply["messageType"] == "life.chat.reply"
        assert reply["payload"]["status"] == "failed"
        assert "error" in reply["payload"]

    asyncio.run(run())


# ---------------------------------------------------------------- memory event hook
def _make_task(bridge: ChatBridge, save_id: str = "Save1") -> str:
    token = "decision-token-1"
    bridge._work_store.begin_decision(save_id, token)
    result = bridge._work_store.submit_plan(
        save_id,
        goal_text="日常农活",
        tasks=[{"title": "给胡萝卜浇水",
                "steps": [{"operation": "water_auto", "params": {"max_tiles": 5}}]}],
        decision_token=token,
    )
    return result["tasks"][0]["id"]


def test_job_success_terminal_writes_memory_event_once(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        task_id = _make_task(bridge)
        execution = StepExecution(
            status="executed", task_id=task_id, command_id="cmd-42",
            operation="water_auto", outcome="completed", task_status="completed",
        )
        await bridge._on_job_terminal("Save1", execution, "settled")
        entries = bridge._memory_store.list("Save1")["entries"]
        events = [e for e in entries if e["kind"] == "event"]
        assert len(events) == 1
        assert "给胡萝卜浇水" in events[0]["text"]
        assert events[0]["source"] == "system"
        # list() is the wire exit (§1.5): commandId is stripped there but must
        # stay persisted for dedup.
        assert "commandId" not in events[0]
        raw = json.loads(
            (tmp_path / "data" / "companion-memory.json").read_text(encoding="utf-8")
        )
        persisted = [e for e in raw["Save1"]["entries"] if e["kind"] == "event"]
        assert persisted[0]["commandId"] == "cmd-42"
        # A duplicated terminal for the same commandId must not write twice.
        await bridge._on_job_terminal("Save1", execution, "settled-again")
        events = [e for e in bridge._memory_store.list("Save1")["entries"] if e["kind"] == "event"]
        assert len(events) == 1

    asyncio.run(run())


def test_failed_job_terminal_writes_no_memory_event(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        task_id = _make_task(bridge)
        execution = StepExecution(
            status="executed", task_id=task_id, command_id="cmd-43",
            operation="water_auto", outcome="partial", task_status="partial",
            reason_code="NATIVE_STEP_FAILED",
        )
        await bridge._on_job_terminal("Save1", execution, "settled")
        assert bridge._memory_store.list("Save1")["entries"] == []

    asyncio.run(run())


def test_partial_native_terminal_with_successful_prose_records_no_completion(tmp_path) -> None:
    """D6/contract顶部: the completion memory event comes from the native terminal only.

    ``_on_job_terminal`` derives job_success from ``StepExecution.outcome``, which
    the plan worker fills via ``normalise_native_result``/``classify_step_outcome``
    over the real native tool result (``terminalState``) — never from model text
    and never from ``commandComplete=true``. A partial native terminal whose
    prose says "全部完成" must not be recorded as a completed shared experience.
    """
    async def run() -> None:
        bridge = _bridge(tmp_path)
        task_id = _make_task(bridge)

        # Reconcile path: the runtime verdict is partial even though the text
        # claims full completion.
        outcome, reason, effects, _rev = normalise_native_result(
            {"terminalState": "partially-succeeded", "message": "全部完成啦！", "commandId": "cmd-44"}
        )
        assert outcome == "partial"
        execution = StepExecution(
            status="executed", task_id=task_id, command_id="cmd-44",
            operation="water_auto", outcome=outcome, task_status="partial", reason_code=reason,
        )
        await bridge._on_job_terminal("Save1", execution, "settled")
        assert bridge._memory_store.list("Save1")["entries"] == []

        # Dispatch path: classification only trusts terminal/status/outcome
        # fields of the real tool result, not success prose.
        assert classify_step_outcome({"terminalState": "partially-succeeded", "message": "完成！"})[0] == "partial"
        assert classify_step_outcome({"terminalState": "succeeded", "message": "done"})[0] == "completed"
        # Model-style chat with commandComplete alone is not even a tool result.
        assert classify_step_outcome({"commandComplete": True, "message": "都干完了"})[0] == "unknown"

        # A task whose steps did not all complete is not a completion either,
        # even if one step's outcome claims completed.
        mixed = StepExecution(
            status="executed", task_id=task_id, command_id="cmd-45",
            operation="water_auto", outcome="completed", task_status="partial",
        )
        await bridge._on_job_terminal("Save1", mixed, "settled")
        assert bridge._memory_store.list("Save1")["entries"] == []

        # Only a real succeeded terminal records the completion event.
        ok_exec = StepExecution(
            status="executed", task_id=task_id, command_id="cmd-46",
            operation="water_auto", outcome="completed", task_status="completed",
        )
        await bridge._on_job_terminal("Save1", ok_exec, "settled")
        events = [e for e in bridge._memory_store.list("Save1")["entries"] if e["kind"] == "event"]
        assert len(events) == 1
        assert "给胡萝卜浇水" in events[0]["text"]

    asyncio.run(run())


# ---------------------------------------------------------------- care hooks
def test_work_done_care_fires_once_and_quiet_blocks(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        bridge._profile_store.set(
            "Save1", {"onboarded": True, "careFrequency": "chatty"}, expected_revision=0
        )
        bridge._current_game_day_key = "1:spring:2"
        bridge._latest_snapshot_payload = {
            "world": {"year": 1, "season": "spring", "dayOfMonth": 2, "timeOfDay": 1200}
        }
        ws = AsyncMock()
        bridge._chat_ws = ws
        with patch.object(
            bridge, "_generate_care_text", new=AsyncMock(return_value="辛苦啦，喝口水吧")
        ) as generate:
            await bridge._maybe_fire_care("Save1", "work-done", "cmd-1",
                                          {"timeOfDay": 1200}, fact="完成了「收获成熟作物」")
            assert generate.await_args.args[4] == "完成了「收获成熟作物」"
        cares = [r["payload"] for r in _sent_payloads(ws) if r["messageType"] == "life.care"]
        assert len(cares) == 1
        assert cares[0]["kind"] == "work-done"
        assert cares[0]["text"] == "辛苦啦，喝口水吧"
        assert cares[0]["gameDate"] == "1:spring:2"
        assert cares[0]["eventKey"] == "work-done:1:spring:2:cmd-1"
        # Same eventKey never re-fires (restart-safe).
        with patch.object(
            bridge, "_generate_care_text", new=AsyncMock(return_value="又来？")
        ):
            await bridge._maybe_fire_care("Save1", "work-done", "cmd-1",
                                          {"timeOfDay": 1300})
        cares = [r["payload"] for r in _sent_payloads(ws) if r["messageType"] == "life.care"]
        assert len(cares) == 1

        # quiet frequency disables proactive care entirely.
        bridge._profile_store.set(
            "Save1", {"careFrequency": "quiet"}, expected_revision=1
        )
        with patch.object(
            bridge, "_generate_care_text", new=AsyncMock(return_value="x")
        ):
            await bridge._maybe_fire_care("Save1", "evening", "1:spring:2",
                                          {"timeOfDay": 1900})
        cares = [r["payload"] for r in _sent_payloads(ws) if r["messageType"] == "life.care"]
        assert len(cares) == 1

    asyncio.run(run())


def test_care_model_failure_skips_without_template(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        bridge._profile_store.set(
            "Save1", {"onboarded": True, "careFrequency": "chatty"}, expected_revision=0
        )
        bridge._current_game_day_key = "1:spring:2"
        ws = AsyncMock()
        bridge._chat_ws = ws
        with patch.object(
            bridge, "_generate_care_text", new=AsyncMock(return_value=None)
        ):
            await bridge._maybe_fire_care("Save1", "morning", "1:spring:2",
                                          {"timeOfDay": 600})
        assert [r for r in _sent_payloads(ws) if r["messageType"] == "life.care"] == []
        # The consumed eventKey must not re-fire (no catch-up spam).
        assert bridge._care_service.is_fired("Save1", "morning:1:spring:2:1:spring:2")

    asyncio.run(run())


def test_busy_work_defers_care_until_model_slot_is_free(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        bridge._profile_store.set(
            "Save1", {"onboarded": True, "careFrequency": "moderate"}, expected_revision=0
        )
        bridge._current_game_day_key = "1:spring:2"
        ws = AsyncMock()
        bridge._chat_ws = ws
        await bridge._busy_lock.acquire()
        try:
            with patch.object(
                bridge, "_generate_care_text", new=AsyncMock(return_value="今天下雨，作物不用浇水。")
            ) as generate:
                await bridge._maybe_fire_care(
                    "Save1", "morning", "1:spring:2",
                    {"timeOfDay": 600, "weather": {"isRaining": True}},
                )
                assert bridge._care_service.is_fired("Save1", "morning:1:spring:2:1:spring:2")
                assert not [r for r in _sent_payloads(ws) if r["messageType"] == "life.care"]
                bridge._busy_lock.release()
                await asyncio.gather(*bridge._deferred_care_tasks)
                cares = [r["payload"] for r in _sent_payloads(ws) if r["messageType"] == "life.care"]
                assert len(cares) == 1
                assert cares[0]["text"] == "今天下雨，作物不用浇水。"
                assert generate.await_args.args[4] is None
                assert generate.await_args.kwargs["world"]["weather"]["isRaining"] is True
        finally:
            if bridge._busy_lock.locked():
                bridge._busy_lock.release()

    asyncio.run(run())


def test_morning_and_evening_care_hooks(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        bridge._profile_store.set(
            "Save1", {"onboarded": True, "careFrequency": "chatty"}, expected_revision=0
        )
        ws = AsyncMock()
        bridge._chat_ws = ws
        fired: list[tuple[str, str]] = []
        with patch.object(
            bridge, "_maybe_fire_care",
            new=lambda save_id, kind, ref, world: fired.append((kind, ref)) or asyncio.sleep(0),
        ):
            day1 = {"year": 1, "season": "spring", "dayOfMonth": 2, "timeOfDay": 600}
            await bridge._snapshot_care_hooks("Save1", day1, "1:spring:2", None)
            assert ("morning", "1:spring:2") in fired
            bridge._current_game_day_key = "1:spring:2"  # what the receive loop tracks
            # Same day, later snapshot below 1900: nothing new.
            await bridge._snapshot_care_hooks("Save1", dict(day1, timeOfDay=1200), "1:spring:2", "1:spring:2")
            assert len(fired) == 1
            # First snapshot of the day reaching 1900 fires evening exactly once.
            evening_world = dict(day1, timeOfDay=1905)
            await bridge._snapshot_care_hooks("Save1", evening_world, "1:spring:2", "1:spring:2")
            await bridge._snapshot_care_hooks("Save1", dict(day1, timeOfDay=1930), "1:spring:2", "1:spring:2")
            assert fired.count(("evening", "1:spring:2")) == 1
            # Next day everything may fire again.
            day2 = {"year": 1, "season": "spring", "dayOfMonth": 3, "timeOfDay": 610}
            await bridge._snapshot_care_hooks("Save1", day2, "1:spring:3", "1:spring:2")
            assert ("morning", "1:spring:3") in fired

    asyncio.run(run())


def test_deleted_agreement_disappears_from_decision_context(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        _, r = bridge._memory_store.add(
            "Save1", kind="agreement", text="每天去矿洞", source="player",
            game_date="1:spring:1", expected_revision=0,
        )
        ctx = bridge._decision_context("Save1")
        assert any(a["text"] == "每天去矿洞" for a in ctx["agreements"])
        bridge._memory_store.delete("Save1", r["entry"]["id"], r["memoryRevision"])
        ctx = bridge._decision_context("Save1")
        assert "agreements" not in ctx or all(
            a["text"] != "每天去矿洞" for a in ctx["agreements"]
        )

    asyncio.run(run())


def test_decision_context_carries_companion_profile(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        bridge._profile_store.set(
            "Save1", {"onboarded": True, "personality": "calm", "playStyle": "workhorse",
                      "careFrequency": "moderate", "companionName": "稳稳"},
            expected_revision=0,
        )
        ctx = bridge._decision_context("Save1")
        assert ctx["companion"] == {
            "name": "稳稳", "personality": "calm",
            "playStyle": "workhorse", "careFrequency": "moderate",
        }

    asyncio.run(run())


# ---------------------------------------------------------------- milestones (§2)
def test_life_turn_injects_life_mode_env_and_restores(tmp_path, monkeypatch) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        captured: dict[str, object] = {}
        monkeypatch.setenv("STARDEW_LIFE_MODE", "chat")

        class _FakeBackend:
            def run(self, active_task, session_id, prompt):
                captured["mode"] = os.environ.get("STARDEW_LIFE_MODE")
                captured["surface"] = os.environ.get("STARDEW_MCP_SURFACE")
                return {"success": True, "response": "好", "conversation_id": None}

        monkeypatch.setattr(bridge, "_get_backend", lambda: _FakeBackend())
        with patch("stardew_ai_runtime.compatibility.assert_native_compatible"):
            result = await asyncio.get_running_loop().run_in_executor(
                None,
                bridge._execute_life_turn,
                ActiveChatTask(request_id="life-2", save_id="Save1"),
                None,
                "prompt",
                "plan",
            )
        assert result["success"] is True
        assert captured["mode"] == "plan"
        assert captured["surface"] == "light"
        # The surrounding chat-mode env value is restored after the life turn.
        assert os.environ.get("STARDEW_LIFE_MODE") == "chat"

    asyncio.run(run())


def test_life_milestones_get_returns_suggestions(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        bridge._profile_store.set(
            "Save1", {"onboarded": True, "playStyle": "earn"}, expected_revision=0
        )
        bridge._latest_snapshot_payload = {
            "world": {"year": 1, "season": "spring", "dayOfMonth": 11, "timeOfDay": 1200}
        }
        ws = AsyncMock()
        await bridge._handle_life_message(ws, "life.milestones.get", {
            "payload": {"requestId": "lmg-1", "saveId": "Save1"},
        }, "Save1")
        state = _sent_payloads(ws)[-1]
        assert state["messageType"] == "life.milestones.state"
        payload = state["payload"]
        assert payload["requestId"] == "lmg-1"
        assert payload["status"] == "ok"
        assert payload["gameDate"] == "1:spring:11"
        assert payload["nodes"][0]["id"] == "spring-egg-festival-strawberry:y1"
        assert payload["nodes"][0]["status"] == "suggested"
        assert payload["nodes"][0]["daysUntil"] == 2
        assert payload["nodes"][0]["sourceUrl"] == "https://stardewvalleywiki.com/Egg_Festival"

    asyncio.run(run())


def test_life_milestones_get_bad_payload_gets_failed_state(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        ws = AsyncMock()
        await bridge._handle_life_message(ws, "life.milestones.get", {
            "payload": {"requestId": "", "saveId": "Save1"},
        }, "Save1")
        state = _sent_payloads(ws)[-1]
        assert state["messageType"] == "life.milestones.state"
        assert state["payload"]["status"] == "failed"
        assert "error" in state["payload"]

    asyncio.run(run())


def test_plan_turn_pushes_milestones_state_after_revision_change(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        bridge._profile_store.set(
            "Save1", {"onboarded": True, "playStyle": "earn"}, expected_revision=0
        )
        bridge._latest_snapshot_payload = {
            "world": {"year": 1, "season": "spring", "dayOfMonth": 11, "timeOfDay": 1200}
        }
        chat_ws = AsyncMock()
        bridge._chat_ws = chat_ws

        def _fake_turn(task, cid, prompt, mode="chat"):
            # The model confirmed an adopt during the plan turn.
            bridge._milestone_store.adopt(
                "Save1", "spring-egg-festival-strawberry:y1",
                reserved_funds=1000, game_date={"year": 1, "season": "spring", "day": 11},
            )
            return {"success": True, "response": "好，已记下", "conversation_id": None}

        with patch.object(bridge, "_execute_life_turn", side_effect=_fake_turn):
            await bridge._handle_life_chat_submit(AsyncMock(), {
                "payload": {"requestId": "p1", "saveId": "Save1",
                            "mode": "plan", "text": "就按这个计划办吧"},
            }, "Save1")
        pushes = [
            r for r in _sent_payloads(chat_ws)
            if r["messageType"] == "life.milestones.state"
        ]
        assert len(pushes) == 1
        assert pushes[0]["payload"]["requestId"] == ""
        assert pushes[0]["payload"]["nodes"][0]["status"] == "adopted"
        assert pushes[0]["payload"]["nodes"][0]["reservedFunds"] == 1000

    asyncio.run(run())


def test_chat_turn_without_milestone_change_pushes_nothing(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        bridge._profile_store.set(
            "Save1", {"onboarded": True, "playStyle": "earn"}, expected_revision=0
        )
        chat_ws = AsyncMock()
        bridge._chat_ws = chat_ws
        with patch.object(
            bridge, "_execute_life_turn",
            return_value={"success": True, "response": "在的", "conversation_id": None},
        ):
            await bridge._handle_life_chat_submit(AsyncMock(), {
                "payload": {"requestId": "c1", "saveId": "Save1",
                            "mode": "chat", "text": "在吗"},
            }, "Save1")
        assert [
            r for r in _sent_payloads(chat_ws) if r["messageType"] == "life.milestones.state"
        ] == []

    asyncio.run(run())


def test_day_settle_verifies_nodes_and_fires_milestone_reminder(tmp_path) -> None:
    async def run() -> None:
        bridge = _bridge(tmp_path)
        bridge._profile_store.set(
            "Save1", {"onboarded": True, "careFrequency": "chatty"}, expected_revision=0
        )
        ws = AsyncMock()
        bridge._chat_ws = ws
        bridge._milestone_store.adopt(
            "Save1", "spring-egg-festival-strawberry:y1", reserved_funds=1000,
            game_date={"year": 1, "season": "spring", "day": 11},
        )
        # Day 11 is the first observation (recorded, not settled)...
        bridge._current_game_day_key = "1:spring:11"
        bridge._latest_snapshot_payload = {
            "world": {"year": 1, "season": "spring", "dayOfMonth": 11, "timeOfDay": 600}
        }
        await bridge._settle_day_advance("Save1", {"year": 1, "season": "spring", "dayOfMonth": 11})
        assert [
            r for r in _sent_payloads(ws) if r["messageType"] == "life.care"
        ] == []
        # ...day 12 really settles: daysUntil 1 -> reminder care via the model.
        bridge._current_game_day_key = "1:spring:12"
        bridge._latest_snapshot_payload = {
            "world": {"year": 1, "season": "spring", "dayOfMonth": 12, "timeOfDay": 800}
        }
        with patch.object(
            bridge, "_generate_care_text", new=AsyncMock(return_value="明天就是蛋蛋节啦")
        ) as generate:
            await bridge._settle_day_advance("Save1", {"year": 1, "season": "spring", "dayOfMonth": 12})
        cares = [r["payload"] for r in _sent_payloads(ws) if r["messageType"] == "life.care"]
        assert len(cares) == 1
        assert cares[0]["kind"] == "milestone"
        assert cares[0]["gameDate"] == "1:spring:12"
        assert cares[0]["eventKey"] == "milestone:1:spring:12:spring-egg-festival-strawberry:y1"
        fact = generate.await_args.args[4]
        assert "蛋蛋节草莓种子准备" in fact
        assert "1:spring:13" in fact
        # And the model turn for the care text ran in chat (non-plan) mode.
        assert generate.await_args.args[1] == "milestone"

    asyncio.run(run())


def test_plan_context_exposes_separate_wallets_and_proposal_continuity(tmp_path):
    bridge = _bridge(tmp_path)
    bridge._latest_snapshot_payload = {
        "world": {"year": 1, "season": "spring", "dayOfMonth": 11,
                  "playerMoney": 500, "playerStamina": 200, "playerMaxStamina": 270,
                  "playerItems": [{"name": "Parsnip Seeds", "quantity": 4}]},
        "companion": {"availableMoney": 120, "moneyStatus": "ok", "stamina": 80},
    }
    bridge._life_chat.rotate_if_needed("S", 1, 0)
    bridge._life_chat.record_discussion("S", "plan", "今天你觉得做什么？", "我先把缺水的菜浇一小片。")
    context = bridge._decision_context("S", origin="life-plan")
    assert context["resources"]["player"]["money"] == 500
    assert context["resources"]["companion"]["spendableMoney"] == 120
    prompt = LifeChatService.build_system_prompt(
        {"personality": "calm"}, None, None, mode="plan", live_context=context,
        discussion=bridge._life_chat.discussion_context("S", "plan"),
    )
    assert '"money":500' in prompt and '"spendableMoney":120' in prompt
    assert "我先把缺水的菜浇一小片" in prompt
    assert json.loads(prompt.split("实时上下文：", 1)[1])["recentDialogue"][-1]["text"] == "我先把缺水的菜浇一小片。"
    assert bridge._life_chat.discussion_context("S", "chat") == []
    bridge._life_chat.rotate_if_needed("S", 2, 0)
    assert bridge._life_chat.discussion_context("S", "plan") == []


def test_confirmed_current_preparation_uses_existing_work_path_once(tmp_path):
    async def run():
        bridge = _bridge(tmp_path)
        bridge._latest_snapshot_payload = {"world": {"year": 1, "season": "spring", "dayOfMonth": 11}}
        proposal = bridge._milestone_store.propose("S", title="先照料菜地", target_date="1:spring:11",
                                                    preparation=["water"])
        bridge.handle_chat_submit = AsyncMock()
        # A proposal has no execution authority.
        await bridge._start_accepted_preparation(None, "S", {})
        bridge.handle_chat_submit.assert_not_awaited()
        bridge._milestone_store.adopt("S", proposal["id"], work_store=bridge._work_store)
        before = {n["id"]: n["todoIds"] for n in bridge._milestone_store.list_nodes("S")}
        await bridge._start_accepted_preparation(None, "S", {})
        bridge.handle_chat_submit.assert_awaited_once()
        prompt = bridge.handle_chat_submit.await_args.args[2]
        assert "浇水" in prompt and bridge._milestone_store.list_nodes("S")[0]["goalId"] in prompt
        # An unchanged next conversation does not repeat the work.
        await bridge._start_accepted_preparation(None, "S", before)
        bridge.handle_chat_submit.assert_awaited_once()
        bridge._milestone_store.defer("S", proposal["id"], work_store=bridge._work_store)
        bridge._milestone_store.reopen("S", proposal["id"], work_store=bridge._work_store)
        await bridge._start_accepted_preparation(None, "S", {})
        bridge.handle_chat_submit.assert_awaited_once()
    asyncio.run(run())


def test_same_todo_ids_scope_revision_starts_due_work_once_without_global_autonomy(tmp_path):
    async def run():
        bridge = _bridge(tmp_path)
        bridge._latest_snapshot_payload = {"world": {"year": 1, "season": "spring", "dayOfMonth": 11}}
        proposal = bridge._milestone_store.propose("S", title="照料菜地", summary="浇这片菜地",
                                                   target_date="1:spring:11", preparation=["water"])
        node = bridge._milestone_store.adopt("S", proposal["id"], planned_count=20, work_store=bridge._work_store)
        before = bridge._accepted_preparation_state("S")
        goal = bridge._work_store.list_goals("S")[0]
        assert before[node["id"]]["scope"]["plannedCount"] == 20
        assert not bridge._autonomy.state("S").enabled
        constraints = json.loads(json.dumps(goal["constraints"]))
        constraints["plannedCount"] = 100
        constraints["objectiveScope"]["plannedCount"] = 100
        # Compatibility producers can update a saved scope without replacing
        # todo identities; the service must read the linked goal's actual range.
        bridge._work_store.revise_goal("S", node["goalId"], constraints=constraints)
        bridge._milestone_store.revise("S", node["id"], planned_count=100)
        after = bridge._accepted_preparation_state("S")
        assert after[node["id"]]["todoIds"] == before[node["id"]]["todoIds"]
        assert after[node["id"]]["scope"]["plannedCount"] == 100
        delivered_contexts = []
        async def existing_work_path(*args, _goal_scope=None, _slot_owned=False):
            assert _slot_owned and bridge._busy_lock.locked()
            assert _goal_scope == node["goalId"]
            delivered_contexts.append(bridge._decision_context("S", origin="preparation"))
        bridge.handle_chat_submit = AsyncMock(side_effect=existing_work_path)
        await bridge._start_accepted_preparation(None, "S", before)
        bridge.handle_chat_submit.assert_awaited_once()
        assert delivered_contexts[0]["goals"][0]["id"] == node["goalId"]
        assert delivered_contexts[0]["goals"][0]["scope"]["plannedCount"] == 100
        assert not bridge._autonomy.state("S").enabled
        # Same persisted scope and pure project notes cannot reissue a decision.
        bridge._work_store.revise_goal("S", node["goalId"], project={"phase": "observe", "summary": "路线备注变了"})
        assert bridge._accepted_preparation_state("S") == after
        await bridge._start_accepted_preparation(None, "S", after)
        bridge.handle_chat_submit.assert_awaited_once()
    asyncio.run(run())


def test_life_preparation_revision_delivers_updated_business_scope_without_free_mode(tmp_path):
    async def run():
        bridge = _bridge(tmp_path)
        bridge._latest_snapshot_payload = {"world": {"year": 1, "season": "spring", "dayOfMonth": 11}}
        node = bridge._milestone_store.propose("S", title="农场浇水安排", summary="浇完80格",
                                               target_date="1:spring:11", preparation=["water"])
        node = bridge._milestone_store.adopt("S", node["id"], planned_count=80,
                                             terms_note="只浇水和必要补水", work_store=bridge._work_store)
        before = bridge._accepted_preparation_state("S")
        revised = bridge._milestone_store.revise("S", node["id"], title="播种并浇水",
                                                 summary="播种19个候选格并浇水", planned_count=19,
                                                 terms_note="播种与浇水，已有作物的跳过",
                                                 preparation=["plant", "water"], work_store=bridge._work_store)
        contexts = []
        async def choose_updated_scope(*args, _goal_scope=None, _slot_owned=False):
            assert _slot_owned and bridge._busy_lock.locked()
            assert _goal_scope == revised["goalId"]
            contexts.append(bridge._decision_context("S", origin="preparation"))
        bridge.handle_chat_submit = AsyncMock(side_effect=choose_updated_scope)
        await bridge._start_accepted_preparation(None, "S", before)
        bridge.handle_chat_submit.assert_awaited_once()
        scope = contexts[0]["goals"][0]["scope"]
        assert contexts[0]["goals"][0]["id"] == revised["goalId"] == node["goalId"]
        assert scope["preparation"] == ["plant", "water"]
        assert scope["plannedCount"] == 19 and scope["termsNote"] == revised["termsNote"]
        prompt = bridge.handle_chat_submit.await_args.args[2]
        materials = json.loads(prompt[prompt.index("["):])
        assert {row["intent"].split("：", 1)[0] for row in materials} == {"plant", "water"}
        assert all(row["objectiveScope"]["preparation"] == ["plant", "water"] for row in materials)
        assert not any("只浇水" in row["intent"] for row in materials)
        assert not bridge._autonomy.state("S").enabled
    asyncio.run(run())


def test_life_exact_candidate_revision_wakes_once_and_delivers_saved_coordinates(tmp_path):
    async def run():
        bridge = _bridge(tmp_path)
        bridge._latest_snapshot_payload = {"world": {"year": 1, "season": "spring", "dayOfMonth": 11}}
        node = bridge._milestone_store.propose("S", title="同一批候选", summary="候选已种跳过",
            target_date="1:spring:11", preparation=["plant", "water"],
            execution_scope={"locationId": "Farm", "tiles": [[62, 27], [66, 23]]})
        node = bridge._milestone_store.adopt("S", node["id"], planned_count=19, work_store=bridge._work_store)
        before = bridge._accepted_preparation_state("S")
        new_scope = {"locationId": "Farm", "tiles": [{"x": 62, "y": 27}, {"x": 65, "y": 18}]}
        revised = bridge._milestone_store.revise("S", node["id"], execution_scope=new_scope, work_store=bridge._work_store)
        bridge.handle_chat_submit = AsyncMock()
        await bridge._start_accepted_preparation(None, "S", before)
        bridge.handle_chat_submit.assert_awaited_once()
        prompt = bridge.handle_chat_submit.await_args.args[2]
        materials = json.loads(prompt[prompt.index("["):])
        assert all(row["objectiveScope"]["executionScope"] == new_scope for row in materials)
        assert {row["goalId"] for row in materials} == {node["goalId"]}
        scope = bridge._decision_context("S", origin="preparation")["goals"][0]["scope"]["executionScope"]
        assert scope["tiles"] == new_scope["tiles"] and scope["tileCount"] == 2
        after = bridge._accepted_preparation_state("S")
        await bridge._start_accepted_preparation(None, "S", after)
        bridge.handle_chat_submit.assert_awaited_once()
        bridge._work_store.revise_goal("S", revised["goalId"], project={"phase": "observe", "summary": "只改路线备注"})
        assert bridge._accepted_preparation_state("S") == after
        assert not bridge._autonomy.state("S").enabled
    asyncio.run(run())


def test_same_todo_ids_scope_revision_respects_future_and_paused_preparation(tmp_path):
    async def run():
        for target, paused in ((20, False), (11, True)):
            bridge = _bridge(tmp_path / f"case-{target}-{paused}")
            bridge._latest_snapshot_payload = {"world": {"year": 1, "season": "spring", "dayOfMonth": 11}}
            proposal = bridge._milestone_store.propose("S", title="照料菜地", target_date=f"1:spring:{target}", preparation=["water"])
            node = bridge._milestone_store.adopt("S", proposal["id"], planned_count=20, work_store=bridge._work_store)
            before = bridge._accepted_preparation_state("S")
            goal = bridge._work_store.list_goals("S")[0]
            constraints = json.loads(json.dumps(goal["constraints"]))
            constraints["objectiveScope"]["plannedCount"] = 100
            bridge._work_store.revise_goal("S", node["goalId"], constraints=constraints)
            bridge._work_store.set_paused("S", paused)
            assert bridge._accepted_preparation_state("S")[node["id"]]["todoIds"] == before[node["id"]]["todoIds"]
            bridge.handle_chat_submit = AsyncMock()
            await bridge._start_accepted_preparation(None, "S", before)
            bridge.handle_chat_submit.assert_not_awaited()
    asyncio.run(run())


def test_preparation_keeps_pause_and_unrelated_active_work(tmp_path):
    async def run():
        bridge = _bridge(tmp_path)
        bridge._latest_snapshot_payload = {"world": {"year": 1, "season": "spring", "dayOfMonth": 11}}
        node = bridge._milestone_store.propose("S", title="浇水", target_date="1:spring:11", preparation=["water"])
        bridge._milestone_store.adopt("S", node["id"], work_store=bridge._work_store)
        bridge.handle_chat_submit = AsyncMock()
        bridge._work_store.set_paused("S", True)
        assert "工作已暂停" in await bridge._start_accepted_preparation(None, "S", {})
        bridge.handle_chat_submit.assert_not_awaited()
        bridge._work_store.set_paused("S", False)
        bridge._active_task = ActiveChatTask(request_id="unrelated", save_id="S")
        await bridge._start_accepted_preparation(None, "S", {})
        bridge.handle_chat_submit.assert_not_awaited()
        assert not bridge._active_task.cancelled
    asyncio.run(run())


def test_idle_dialogue_releases_shared_execution_socket_even_on_failure(tmp_path):
    async def run():
        for mode, fails in [("chat", False), ("plan", False), ("plan", True)]:
            bridge = _bridge(tmp_path / f"{mode}-{fails}")
            worker = MagicMock()
            worker.last_result = None
            worker.pending_reasons = []
            worker.client.close = AsyncMock()
            bridge._plan_worker = worker
            bridge._work_store.recover = MagicMock()
            def provider(*args, worker=worker, bridge=bridge, fails=fails):
                worker.client.close.assert_awaited_once()
                assert bridge._execution_lock.locked()
                worker.set_provider_active.assert_called_with(True)
                if fails:
                    raise RuntimeError("provider failed after taking socket")
                return {"success": True, "response": "我看到了现在的农场。"}
            with (patch.object(bridge, "_execute_life_turn", side_effect=provider),
                  patch.object(bridge, "_life_work_summary", return_value=None),
                  patch.object(bridge, "_decision_context", return_value={})):
                ws = AsyncMock()
                await bridge._run_life_chat_turn(ws, {
                    "request_id": "socket-life", "save_id": "S", "mode": mode, "text": "看看农场",
                })
            assert not bridge._execution_lock.locked()
            worker.set_provider_active.assert_called_with(False)
            worker.notify.assert_called_once()
            bridge._work_store.recover.assert_called_once()
            terminal = _sent_payloads(ws)[-1]["payload"]
            assert terminal["status"] == ("failed" if fails else "completed")
    asyncio.run(run())


def test_continuation_updates_current_facts_and_deduplicates_core(tmp_path):
    from stardew_ai_runtime.agent_instructions import runtime_instructions
    from stardew_ai_runtime.prompt_delivery import PromptDelivery
    svc = _bridge(tmp_path)._life_chat
    delivery = PromptDelivery(tmp_path / "delivery.json")
    core = runtime_instructions()
    profile = {"companionName": "小满", "personality": "gentle"}
    live = {"resources": {"player": {"money": 500}}, "paused": False}
    options = dict(mode="chat", milestones=[{"id": "strawberry"}], live_context=live)
    first = svc.build_turn_prompt("S", None, profile, {"agreements": [{"text": "不卖木材"}]}, {}, **options)
    sent, pending = delivery.prepare("fake:S", None, first, core)
    assert core in sent
    delivery.acknowledge("fake:S", pending, "cid")
    svc.mark_prompt_delivered("S", "cid", "chat")
    live["resources"]["player"]["money"] = "unknown"
    live["paused"] = True
    options.update(mode="plan", milestones=[])
    second = svc.build_turn_prompt("S", "cid", profile, {"agreements": []}, {"paused": True}, **options)
    sent, _ = delivery.prepare("fake:S", "cid", second, core)
    assert core not in sent
    from support.prompt_reference import apply
    facts = apply(sent, json.loads(first.split("实时上下文：", 1)[1]))
    assert facts["live"]["resources"]["player"]["money"] == "unknown"
    assert facts["work"]["paused"] is True and facts["milestones"] == []
    assert facts["memory"]["agreements"] == [] and "不卖木材" not in sent
    assert delivery.prepare("fake:S", "different-session", second, core)[0].count(core) == 1


def test_only_acknowledged_provider_prompt_suppresses_repeated_guidance(tmp_path):
    from stardew_ai_runtime.agent_instructions import runtime_instructions
    bridge = _bridge(tmp_path)
    task = ActiveChatTask(request_id="turn", save_id="S")
    core = runtime_instructions()
    prompt = core + "\n\n玩家说：你好"
    key, first, pending = bridge._prepare_prompt_delivery(task, None, prompt, None)
    assert core in first
    _, retry, pending = bridge._prepare_prompt_delivery(task, "same-cid", prompt, None)
    assert core in retry
    bridge._acknowledge_prompt_delivery(key, pending, "S", "same-cid")
    assert core not in bridge._prepare_prompt_delivery(task, "same-cid", prompt, None)[1]


def test_memory_correction_and_deletion_reinitialize_without_old_text(tmp_path):
    async def run():
        bridge = _bridge(tmp_path)
        bridge._memory_store.add("S", kind="agreement", text="旧约定标记", source="player",
                                 game_date="1:spring:1", expected_revision=0)
        entry_id = bridge._memory_store.list("S")["entries"][0]["id"]
        seen = []
        def provider(task, cid, prompt, mode="chat"):
            seen.append((cid, prompt))
            return {"success": True, "response": "好", "conversation_id": f"cid-{len(seen)}"}
        async def turn(i):
            await bridge._handle_life_chat_submit(AsyncMock(), {
                "payload": {"requestId": f"r{i}", "saveId": "S", "mode": "chat", "text": "我们聊聊"},
            }, "S")
        with patch.object(bridge, "_execute_life_turn", side_effect=provider):
            await turn(1)
            bridge._memory_store.correct("S", entry_id, "新约定标记", expected_revision=1)
            await turn(2)
            bridge._memory_store.delete("S", entry_id, expected_revision=2)
            await turn(3)
        assert [cid for cid, _ in seen] == [None, "cid-1", "cid-2"]
        assert "旧约定标记" in seen[0][1]
        assert "旧约定标记" not in seen[1][1] and "新约定标记" in seen[1][1]
        assert "旧约定标记" not in seen[2][1] and "新约定标记" not in seen[2][1]
    asyncio.run(run())

def test_long_reply_reaches_game_without_silent_truncation(tmp_path):
    async def run():
        bridge = _bridge(tmp_path)
        text = '完整消息。' * 500 + '最后一句也要送达。'
        ws = AsyncMock()
        with patch.object(bridge, '_execute_life_turn', return_value={'success': True, 'response': text}):
            await bridge._run_life_chat_turn(ws, {'request_id': 'long', 'save_id': 'S', 'text': '详细说说'})
        replies = [r['payload'] for r in _sent_payloads(ws) if r['messageType'] == 'life.chat.reply']
        assert replies[-1]['status'] == 'completed'
        assert replies[-1]['replyText'] == text
    asyncio.run(run())


def test_reference_farm_brief_passes_real_submit_validation_without_truncation(tmp_path):
    async def run():
        bridge = _bridge(tmp_path)
        root = Path(__file__).resolve().parents[2]
        spec = json.loads((root / "tools/companion_acceptance/cases.json").read_text(encoding="utf-8"))["creative-farm"]
        text = (root / "docs/reference-farmstead-design.md").read_text(encoding="utf-8").strip() + "\n\n" + spec["nativeServicesInstruction"]
        assert len(text) > 500  # The original wire limit rejected this actual brief.
        ws = AsyncMock()
        with patch.object(bridge, "_execute_life_turn", return_value={"success": True, "response": "收到完整工程"}) as execute:
            await bridge._handle_life_chat_submit(ws, {"payload": {
                "requestId": "farm-brief", "saveId": "S", "mode": "chat", "text": text}}, "S")
        assert execute.call_count == 1
        assert execute.call_args.args[0].prompt == text
        replies = [r["payload"] for r in _sent_payloads(ws) if r["messageType"] == "life.chat.reply"]
        assert replies[-1]["status"] == "completed"
    asyncio.run(run())
