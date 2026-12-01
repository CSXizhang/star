"""Cross-branch applicability, exact-version receipts and paged retrieval."""
from stardew_ai_runtime.companion_memory import CompanionMemoryStore


def test_load_filters_world_sources_but_retains_explicit_standing_agreement(tmp_path):
    store = CompanionMemoryStore(tmp_path / "memory.json")
    _, observed = store.save_note("farm", "今日见到的布局", companion_id="A",
                                  provenance={"sourceEventId": "before"})
    old = observed["note"]["id"]
    _, correction = store.save_note("farm", "后来移动了箱子", companion_id="A", note_id=old,
                                    provenance={"sourceEventId": "after"})
    store.save_note("farm", "箱子由我整理", companion_id="A", intent="agreement",
                    source="player", provenance={"sourceEventId": "after"})
    visible = {"before"}.__contains__
    kwargs = dict(companion_id="A", evidence_visible=visible)
    result = store.recall("farm", **kwargs)
    assert {r["text"] for r in result["results"]} == {"今日见到的布局", "箱子由我整理"}
    assert store.recall("farm", note_id=correction["note"]["id"], **kwargs)["results"][0]["status"] == "historical"
    assert [r["text"] for r in store.effective_constraints("farm", **kwargs)["entries"]] == ["箱子由我整理"]
    assert store.effective_constraints("farm", companion_id="B")["entries"] == []
    context = store.render_for_context("farm", **kwargs)
    assert {r["text"] for r in context["relevantNotes"]} == {"今日见到的布局", "箱子由我整理"}


def test_shared_corrections_and_revocations_retain_distinct_source_events(tmp_path):
    store = CompanionMemoryStore(tmp_path / "memory.json")
    _, first = store.add("farm", "agreement", "先留着石头", "player", "1:spring:1", 0)
    old = first["entry"]["id"]
    receipt = {"sourceEventId": "quoted", "gameDate": "1:summer:4", "gameTime": 920,
               "sourceRequestId": "new-request", "sourceSessionId": "A"}
    _, second = store.correct("farm", old, "允许卖出石头", 1, provenance=receipt)
    current = second["entry"]["id"]
    store.delete("farm", current, 2, provenance={"sourceEventId": "withdrawn"})
    assert not store.recall("farm", "石头", companion_id="")["results"]
    previous = store.recall("farm", companion_id="", note_id=old)["results"][0]
    assert previous["superseded_by"] == current and previous["provenance"]["status"] == "unlocated"
    last = store.recall("farm", companion_id="", note_id=current)["results"][0]
    assert last["derivedFrom"] == [old] and last["provenance"] == {**receipt, "status": "located"}
    assert last["status"] == "revoked" and last["revocationProvenance"]["sourceEventId"] == "withdrawn"


def test_page_keeps_largest_note_addressable_and_next_row_reachable(tmp_path):
    store = CompanionMemoryStore(tmp_path / "memory.json")
    store.save_note("farm", "较早记录", companion_id="A")
    _, saved = store.save_note("farm", "较长记录" * 7000, companion_id="A")
    page = store.recall("farm", companion_id="A", limit=2, context_budget=600)
    assert page["results"][0]["recallRequired"]
    assert page["nextOffset"] == 1 and page["results"][0]["id"] == saved["note"]["id"]
    assert store.recall("farm", companion_id="A", note_id=saved["note"]["id"])["results"][0]["text"] == "较长记录" * 7000
    assert store.recall("farm", companion_id="A", offset=page["nextOffset"], limit=2)["results"][0]["text"] == "较早记录"


def test_unanchored_relative_dates_do_not_match_arbitrary_recorded_days():
    from stardew_ai_runtime.memory_recall import rank_records

    rows = [{"text": "修理木桥", "gameDate": "2:winter:7"}]
    for query in ("昨天修理木桥", "上一季修理木桥", "去年冬季修理木桥", "那天修理木桥"):
        assert not rank_records(rows, query)
    assert rank_records(rows, "昨天修理木桥", game_date="2:winter:8") == rows


def test_bulk_source_flags_match_individual_visibility_across_branch_and_withdrawal(tmp_path):
    from stardew_ai_runtime.memory_archive import MemoryArchive

    archive = MemoryArchive(tmp_path)
    archive.set_branch("farm", "current")
    def add(event, **kwargs):
        archive.append("farm", event_id=event, game_date="1:fall:1", kind="observation", text=event, **kwargs)
    add("first")
    add("second")
    add("single", details={"sourceEventIds": ["first"]})
    add("multiple", details={"sourceEventIds": ["first", "second"]})
    add("discarded", branch_id="abandoned")
    add("other", companion_id="B")
    archive.withdraw("farm", "first")
    ids = ("first", "second", "single", "multiple", "discarded", "other", "absent")
    bulk = archive.evidence_states("farm", ids, companion_id="A")
    for event in ids:
        source = archive.evidence("farm", event, companion_id="A")
        assert bulk.get(event, (False, False)) == (
            bool(source and not source["historical"]), archive.withdrawn("farm", event, companion_id="A"))
