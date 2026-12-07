import hashlib
import json
import sqlite3
from concurrent.futures import ThreadPoolExecutor

import pytest

from stardew_ai_runtime.memory_archive import MemoryArchive

DAY = "1:spring:4"


def event(archive, identity, words="", day=DAY, **fields):
    return archive.append("farm", event_id=identity, game_date=day,
                          kind=fields.pop("kind", "player_chat"), text=words or identity, **fields)


def ids(page):
    return [r["eventId"] for r in page["events"]]


def test_scope_search_native_ids_and_atomic_retries(tmp_path):
    archive = MemoryArchive(tmp_path)
    def send(_):
        return event(archive, "r:player", "河边木道留树", companion_id="Jane", goal_id="path",
                     location="河边", details={"gameTime": 1600})
    with ThreadPoolExecutor(4) as pool:
        assert sum(r["inserted"] for r in pool.map(send, range(16))) == 1
    event(archive, "shared", "河边其他活动")
    archive.append("other", event_id="r:player", game_date=DAY, kind="player_chat", text="另一存档")
    assert ids(archive.search("farm", "下午的木道", companion_id="Jane")) == ["r:player"]
    assert ids(archive.search("farm", "木道", companion_id="Bob")) == []
    assert not archive.withdraw("farm", "r:player", companion_id="Bob")
    assert archive.evidence("other", "r:player")["text"] == "另一存档"
    p = archive.diary("farm", game_date="1:SPRING", companion_id="Jane", limit=1)
    assert ids(p) == ["shared"] and p["nextOffset"] == 1
    assert ids(archive.diary("farm", goal_id="path", companion_id="Jane")) == ["r:player"]


def test_rewind_with_same_day_watermark_ancestors_and_reconnect(tmp_path):
    a = MemoryArchive(tmp_path)
    a.load_checkpoint("farm", "spring", DAY)
    event(a, "spring-path", "木道")
    a.load_checkpoint("farm", "summer", "1:summer:1")
    event(a, "morning", day="1:summer:1")
    key = hashlib.sha256(b"farm").hexdigest().upper()
    saved = json.loads((tmp_path / "data" / "memory-watermarks" / (key + ".json")).read_text())
    event(a, "afternoon", day="1:summer:1")
    a.load_checkpoint("farm", "replay", "1:summer:1", checkpoint=saved)
    assert set(ids(a.diary("farm"))) == {"spring-path", "morning"}
    assert a.evidence("farm", "afternoon")["historical"]
    event(a, "replayed", day="1:summer:1")
    assert not a.load_checkpoint("farm", "replay", "1:summer:1")
    assert "replayed" in ids(a.diary("farm"))
    a.load_checkpoint("farm", "rewind", DAY)
    assert ids(a.diary("farm")) == []
    assert set(ids(a.diary("farm", include_history=True))) == {"spring-path", "morning", "afternoon", "replayed"}


def test_fixed_cutoff_daily_limit_pause_reopen_and_rollback(tmp_path):
    a = MemoryArchive(tmp_path)
    for i in range(6):
        event(a, f"event-{i}")
    assert a.maintain("farm", DAY, paused=True)["cursor"] == 0
    first = a.maintain("farm", DAY, batch_size=2, daily_limit=3)
    event(a, "after-cutoff")
    second = MemoryArchive(tmp_path).maintain("farm", DAY, daily_limit=3)
    assert first["cutoff"] == second["cutoff"] == 6
    assert second["processed"] == 1 and second["consumedToday"] == 3
    assert a.maintain("farm", DAY, daily_limit=3)["processed"] == 0
    assert a.maintain("farm", DAY, companion_id="another", daily_limit=3)["processed"] == 0
    # Kill the transaction between building membership and saving the cursor.
    with sqlite3.connect(a.path) as db:
        db.execute("CREATE TRIGGER fail BEFORE INSERT ON daily BEGIN SELECT RAISE(ABORT,'crash'); END")
    with pytest.raises(sqlite3.IntegrityError):
        a.maintain("farm", "1:spring:5")
    with sqlite3.connect(a.path) as db:
        db.execute("DROP TRIGGER fail")
    with ThreadPoolExecutor(3) as pool:
        reports = list(pool.map(lambda _: a.maintain("farm", "1:spring:5"), range(3)))
    assert sum(r["processed"] for r in reports) == 4
    assert a.maintain("farm", "1:spring:5")["cursor"] == 7
    assert len(ids(a.season_review("farm", "1:spring"))) == 7


def test_retraction_blocks_reindex_and_transitive_reinterpretation(tmp_path):
    a = MemoryArchive(tmp_path)
    event(a, "fact", "一起修好了木道", companion_id="private")
    with pytest.raises(ValueError):
        event(a, "leak", details={"sourceEventIds": ["fact"]})
    event(a, "interpretation", companion_id="private", details={"sourceEventIds": ["fact"]})
    event(a, "retelling", companion_id="private", source_ref="interpretation")
    a.maintain("farm", DAY, companion_id="private")
    assert a.withdraw("farm", "fact", companion_id="private")
    a.rebuild("farm")
    event(a, "new-retelling", companion_id="private", source_ref="retelling")
    assert a.evidence("farm", "new-retelling", companion_id="private") is None
    assert not a.season_review("farm", "1:spring", companion_id="private")["groups"]
    assert ids(a.search("farm", "木道", companion_id="private")) == []


def test_late_receipt_zero_and_unknown_are_distinct(tmp_path):
    a = MemoryArchive(tmp_path)
    for identity, command, count in [("timeout", "a", None), ("receipt", "a", 2),
                                     ("again", "a", 2), ("zero", "b", 0), ("pending", "c", None)]:
        event(a, identity, kind="action_receipt", action_id=command, goal_id="wood",
              details={"receipt": {"terminalState": "succeeded", "completedCount": count}})
    a.maintain("farm", DAY)
    summary = a.season_review("farm", "1:spring")["groups"][0]
    assert (summary["completedCount"], summary["actionCount"], summary["unknownActions"]) == (2, 3, ["c"])


def test_scoped_growth_requires_original_days_and_respects_later_cancellation(tmp_path):
    a = MemoryArchive(tmp_path)
    a.load_checkpoint("farm", "a", DAY)
    def annotate(identity, kind, *refs):
        event(a, identity, kind=kind, companion_id="Jane",
              details={"topicId": "一起钓鱼", "sourceEventIds": list(refs)})
    def state():
        return a.growth("farm", companion_id="Jane")["topics"][0]
    event(a, "fish-1", "我们一起钓鱼", companion_id="Jane")
    annotate("first", "habit_support", "fish-1")
    annotate("retelling", "habit_support", "first")
    assert state()["independentSupports"] == 1 and not state()["habitCandidate"]
    event(a, "fish-2", "我们又一起钓鱼", companion_id="Jane", day="1:summer:4")
    annotate("second", "habit_support", "fish-2")
    annotate("invite", "invitation_allowed", "fish-2")
    annotate("promise", "commitment_made", "fish-2")
    assert state()["habitCandidate"] and state()["commitmentState"] == "made"
    event(a, "no", "以后别约了", companion_id="Jane", day="1:summer:5")
    annotate("cancel", "invitation_cancelled", "no")
    annotate("cancel-promise", "commitment_cancelled", "no")
    annotate("retry-old", "invitation_allowed", "fish-2")
    a.load_checkpoint("farm", "b", "1:fall:1")
    a.rebuild("farm")
    assert not state()["invitationAllowed"] and state()["commitmentState"] == "cancelled"
    assert not a.growth("farm", companion_id="other")["topics"]
    a.withdraw("farm", "fish-2", companion_id="Jane")
    assert state()["independentSupports"] == 1 and not state()["habitCandidate"]


def test_backfill_resumes_and_never_attributes_legacy_speaker_to_active_partner(tmp_path):
    a = MemoryArchive(tmp_path)
    data = tmp_path / "data" / "conversations"
    data.mkdir()
    path = data / (hashlib.sha256(b"farm").hexdigest().upper() + ".json.history.json")
    entries = [{"Id": f"r{i}:player", "Text": f"木道{i}", "Speaker": "玩家", "IsPlayer": True,
                "GameDate": DAY} for i in range(3)]
    def write():
        path.write_text(json.dumps({"SaveId": "farm", "Entries": entries}), encoding="utf-8")
    write()
    a.load_checkpoint("farm", "new", DAY)
    assert a.backfill_reload("farm", limit=1)["examined"] == 1
    assert MemoryArchive(tmp_path).backfill_reload("farm")["inserted"] == 2
    assert a.backfill_reload("farm")["examined"] == 0
    assert a.evidence("farm", "r0:player")["historical"]
    entries.append(dict(entries[0], Id="later:companion", IsPlayer=False, Speaker="伙伴"))
    write()
    assert a.backfill_reload("farm")["inserted"] == 1
    assert not a.evidence("farm", "later:companion")["historical"]
    assert a.evidence("farm", "later:companion")["companionId"] == ""


def test_usage_dedup_and_partial_metering(tmp_path):
    a = MemoryArchive(tmp_path)
    kwargs = dict(provider="local", call_id="one", category="deep_review", input_tokens=10,
                  output_tokens=2, cache_read=12)
    assert a.record_usage("farm", DAY, **kwargs)
    assert not a.record_usage("farm", DAY, **kwargs)
    a.record_usage("farm", DAY, category="deep_review", provider="local", call_id="two")
    row = a.usage("farm", game_date=DAY)[0]
    assert (row["calls"], row["inputTokens"], row["cacheRead"], row["unmeteredCalls"]) == (2, 10, 12, 1)
    assert row["cacheWrite"] is None
    late = dict(category="deep_review", provider="local", call_id="two")
    assert not a.record_usage("farm", DAY, **late, output_tokens=1)
    assert not a.record_usage("farm", DAY, **late, input_tokens=5, output_tokens=4, cache_write=9)
    assert not a.record_usage("farm", DAY, **late, output_tokens=1)
    row = a.usage("farm", game_date=DAY)[0]
    assert (row["calls"], row["inputTokens"], row["outputTokens"], row["cacheRead"],
            row["cacheWrite"], row["unmeteredCalls"]) == (2, 15, 6, 12, 9, 0)


def test_daily_flow_and_processed_summary_follow_the_same_evidence(tmp_path):
    archive = MemoryArchive(tmp_path)
    for i in range(3):
        event(archive, f"work-{i}", kind="action_receipt", action_id=f"tool-{i}", goal_id="water",
              details={"operation": "浇水", "receipt": {"terminalState": "succeeded", "completedCount": 2}})
    before = archive.diary("farm", game_date=DAY)
    assert len(before["events"]) == 3 and before["dailyGroups"] == []
    archive.maintain("farm", DAY, batch_size=2)
    assert archive.daily_review("farm", DAY)["groups"][0]["completedCount"] == 4
    archive.maintain("farm", DAY)
    archive.withdraw("farm", "work-0")
    archive.rebuild("farm")
    group = archive.diary("farm", game_date=DAY)["dailyGroups"][0]
    assert set(group["sourceEventIds"]) == {"work-1", "work-2"}
    assert group["completedCount"] == 4 and "浇水" in group["summary"]



def test_growth_recomputes_mixed_evidence_after_one_branch_is_withdrawn(tmp_path):
    archive = MemoryArchive(tmp_path)
    for i in range(3):
        event(archive, f"fish-{i}", day=f"1:spring:{i + 1}")
    event(archive, "retold", details={"sourceEventIds": ["fish-0"]})
    event(archive, "observed", kind="habit_support", details={
        "topicId": "fish", "sourceEventIds": ["retold", "fish-1", "fish-2"]})
    event(archive, "one-ref", source_ref="retold")
    assert archive.withdraw("farm", "retold")
    assert archive.withdrawn("farm", "one-ref")
    assert not archive.withdrawn("farm", "observed")
    # Missing derived tables are recoverable without losing the independent withdrawal ledger.
    with sqlite3.connect(archive.path) as db:
        db.execute("DROP TABLE terms")
        db.execute("DROP TABLE parents")
        db.execute("DROP TABLE roots")
    archive.rebuild("farm")
    row = archive.growth("farm", topic_id="fish")["topics"][0]
    assert row["habitCandidate"] and set(row["supportEventIds"]) == {"fish-1", "fish-2"}
    assert archive.evidence("farm", "observed") is None



def test_late_receipt_keeps_dispatch_branch_after_rewind(tmp_path):
    archive = MemoryArchive(tmp_path)
    archive.load_checkpoint("farm", "old", DAY)
    event(archive, "action:c:unknown", kind="action_receipt", speaker="game", action_id="c",
          request_id="r", goal_id="goal", location="河边", companion_id="Jane",
          details={"operation": "铺路", "receipt": {"status": "unknown"}})
    archive.load_checkpoint("farm", "new", DAY)
    actual = {"terminalState": "partially-succeeded", "commandId": "c", "completedCount": 3}
    assert archive.reconcile_receipt("farm", "c", actual)
    assert not archive.reconcile_receipt("farm", "c", actual)
    assert not archive.reconcile_receipt("farm", "unknown", dict(actual, commandId="unknown"))
    key = "action:c:partially-succeeded"
    assert not archive.evidence("farm", key)
    row = archive.evidence("farm", key, companion_id="Jane")
    assert row["historical"] and row["branchId"] == "old" and row["gameDate"] == DAY
    assert (row["requestId"], row["goalId"], row["location"]) == ("r", "goal", "河边")
    assert row["details"]["receipt"]["completedCount"] == 3


def test_common_query_pages_rank_globally_and_materialize_only_requested_rows(tmp_path, monkeypatch):
    archive = MemoryArchive(tmp_path)
    for i in range(135):
        day = f"1:spring:{min(28, i + 1)}"
        event(archive, f"post-{i}", "木道，稀有蓝灯" if i == 0 else "木道", day=day)
    calls = []
    native = archive._wire
    def wire(row, branch):
        calls.append(row["sequence"])
        return native(row, branch)
    monkeypatch.setattr(archive, "_wire", wire)
    assert ids(archive.search("farm", "木道蓝灯", limit=2))[0] == "post-0"
    assert len(calls) == 3
    assert ids(archive.search("farm", "第一次木道", limit=1))[0] == "post-0"
    first = archive.search("farm", "木道", limit=2)
    second = archive.search("farm", "木道", offset=first["nextOffset"], limit=2)
    assert set(ids(first)).isdisjoint(ids(second))
