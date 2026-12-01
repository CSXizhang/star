"""Offline cross-season recall benchmark with independently labelled evidence.

Run from the repository root: python tools/benchmark_memory_recall.py
"""
import argparse
import json
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "runtime" / "src"))
from stardew_ai_runtime.companion_memory import CompanionMemoryStore
from stardew_ai_runtime.memory_archive import MemoryArchive

# A small labelled narrative spanning one year, with repeated activities and actors.
# Evidence IDs refer to source events; entry text is a separately written summary.
EVENTS = [
    ("pier", "1:spring:4", 730, "在木桥边发现了一枚贝壳。", "木桥旁拾到贝壳"),
    ("roof", "1:spring:18", 1320, "我把修屋顶用的木料放进东箱。", "东箱存放修理屋顶的木料"),
    ("pier2", "1:summer:4", 830, "我们第二次在木桥边捡到了贝壳。", "在木桥旁再次收下贝壳"),
    ("lamp", "1:summer:18", 2040, "今晚把油灯送给艾米丽。", "晚上交给艾米丽一盏油灯"),
    ("roof2", "1:fall:18", 1420, "给屋顶补漏的木料终于用完了。", "屋顶补漏耗尽了剩下的木料"),
    ("lamp2", "1:fall:18", 920, "早上艾米丽拿来了油灯。", "上午从艾米丽手里接过油灯"),
    ("path", "1:winter:6", 1210, "以后北坡采石前留出一条通道。", "北坡采石要留出通道"),
    ("path2", "1:winter:11", 1730, "我们在北坡采石后走通了那条路。", "北坡采石以后通过了那条路"),
    ("bell", "1:winter:28", 1810, "除夕把一串铜铃送给了镇长。", "给镇长送去铜铃"),
    ("storage", "1:summer:2", 710, "把晒干的香料放回储藏柜。", "收纳香料"),
    ("gift", "1:fall:3", 1710, "把织好的围巾送给了来访者。", "馈赠围巾"),
    ("buy", "1:winter:7", 1140, "在集市买下一套旧唱片。", "买入唱片"),
    ("water", "1:spring:12", 810, "温室里的幼苗今天都浇过了。", "浇水育苗"),
    ("firstday", "2:spring:1", 800, "新的一年把铜铃挂到了鸡舍门口。", "在鸡舍入口挂上铜铃"),
]

QUERIES = [
    ("第一次在木桥捡贝壳", "pier"),
    ("最近一次木桥上的贝壳", "pier2"),
    ("第一年春季十八日下午修屋顶的木料", "roof"),
    ("去年秋季上午的油灯", "lamp2"),
    ("去年夏季晚上艾米丽的油灯", "lamp"),
    ("昨天下午", None),
    ("昨天傍晚镇长收到什么", "bell"),
    ("今天铜铃", "firstday"),
    ("上个季节北坡采石的约定", "path"),
    ("前年冬季铜铃", None),
    ("秋季屋顶补漏", "roof2"),
    ("上季末的铜铃", "bell"),
    ("去年夏季入库", "storage"),
    ("秋季送礼", "gift"),
    ("上季采购", "buy"),
    ("去年春天灌溉", "water"),
    ("第二年夏季送礼", None),
    ("搅拌", None),
]


def benchmark(directory, k):
    store = CompanionMemoryStore(directory / "memory.json")
    archive = MemoryArchive(directory)
    archive.set_branch("farm", "session-A")
    expected = {}
    for eid, day, time, original, summary in EVENTS:
        provenance = {"sourceEventId": eid, "sourceRequestId": "req-" + eid,
                      "sourceSessionId": "session-A", "gameTime": time, "gameDate": day}
        archive.append("farm", event_id=eid, game_date=day, kind="player_message", text=original,
                       branch_id="session-A", request_id="req-" + eid, details={"gameTime": time})
        kind = "agreement" if eid == "path" else "event"
        _, result = store.add("farm", kind, summary, "player" if kind == "agreement" else "system",
                              day, store.list("farm")["memoryRevision"], provenance=provenance)
        expected[eid] = (result["entry"]["id"], provenance, original)
    # Measure the change against the same retrieval path with concept expansion disabled.
    import re
    from unittest.mock import patch

    from stardew_ai_runtime import memory_recall

    alternate = QUERIES[12:16]
    with patch.object(memory_recall, "_CONCEPT_MATCH", re.compile(r"(?!)")):
        literal_hits = sum(any(row["id"] == expected[eid][0] for row in store.recall(
            "farm", query, companion_id="A", game_date="2:spring:1", limit=k)["results"])
            for query, eid in alternate)
    misses = []
    hits = verified = empty = 0
    positives = sum(eid is not None for _, eid in QUERIES)
    for query, eid in QUERIES:
        rows = store.recall("farm", query, companion_id="A", game_date="2:spring:1", limit=k)["results"]
        if eid is None:
            empty += not rows
            if rows:
                misses.append(query)
            continue
        target_id, source, original = expected[eid]
        matched = next((row for row in rows if row["id"] == target_id), None)
        if matched:
            hits += 1
            evidence = archive.evidence("farm", matched["provenance"].get("sourceEventId", ""))
            verified += bool(evidence and evidence["text"] == original and evidence["requestId"] == source["sourceRequestId"]
                             and evidence["gameDate"] == source["gameDate"] and evidence["gameTime"] == source["gameTime"]
                             and all(matched["provenance"].get(key) == value for key, value in source.items()))
        else:
            misses.append(query)
    return {"queries": len(QUERIES), "positiveQueries": positives, "k": k, "hits": hits,
            "hitRate": hits / positives, "alternateExpressionQueries": len(alternate),
            "literalOnlyAlternateHits": literal_hits,
            "alternateHits": sum(query not in misses for query, _ in alternate), "correctSources": verified, "sourceAccuracy": verified / positives,
            "correctEmpty": empty, "negativeQueries": len(QUERIES) - positives, "misses": misses}


def foreground_benchmark(directory, count):
    """Measure the public render and complete delivery preparation, including archive opens."""
    from time import perf_counter
    from tracemalloc import get_traced_memory, start, stop
    from unittest.mock import patch

    from stardew_ai_runtime.chat_bridge import ActiveChatTask, ChatBridge
    from stardew_ai_runtime.companion_memory import resolve_companion_id
    from stardew_ai_runtime.memory_events import evidence_filter

    sid, session = "bench", "original"
    (directory / "chat_sessions.json").write_text(json.dumps({"mcode:bench": session}))
    companion = resolve_companion_id(directory, sid, provider="mcode")
    archive = MemoryArchive(directory)
    archive.set_branch(sid, "loaded")
    rows = []
    for i in range(count):
        event = f"ev-{i}"
        archive.append(sid, event_id=event, game_date="1:summer:9", kind="player_chat",
                       text=f"玩家原话 {i}", companion_id=companion)
        rows.append({"id": f"mem-{i}", "kind": "memory", "text": f"山谷采集笔记 {i}", "source": "companion",
                     "companionId": companion, "scope": "山谷", "gameDate": "1:summer:9",
                     "intent": "standing" if i % 12 == 0 else "observation",
                     "provenance": {"sourceEventId": event, "status": "located"}})
    path = directory / "data" / "companion-memory.json"
    path.write_text(json.dumps({sid: {"entries": [], "notes": rows, "memoryRevision": count}}, ensure_ascii=False),
                    encoding="utf-8")
    store = CompanionMemoryStore(path)
    bridge = ChatBridge(run_dir=directory, backend="mcode", enable_plan_worker=False)
    bridge._current_game_day_key = "1:summer:9"
    bridge._latest_snapshot_payload = {"saveId": sid, "world": {"year": 1, "season": "summer", "dayOfMonth": 9}}
    task = ActiveChatTask("bench", sid, prompt="继续采集")
    db_opens = 0
    orig_db = MemoryArchive._db

    def counted_db(self, **kwargs):
        nonlocal db_opens
        db_opens += 1
        return orig_db(self, **kwargs)

    def render():
        visible = evidence_filter(archive, sid, {"companion_id": companion})
        kwargs = {"companion_id": companion, "game_date": "1:summer:9", "evidence_visible": visible}
        return store.render_for_context(sid, query="继续采集", **kwargs), store.effective_constraints(sid, **kwargs)

    def prepare():
        return bridge._prepare_prompt_delivery(task, session, "实时上下文：{}", None)[1]

    with patch.object(MemoryArchive, "_db", counted_db):
        begin = perf_counter()
        render()
        render_ms, render_opens = (perf_counter() - begin) * 1000, db_opens
        begin = perf_counter()
        prompt = prepare()
        prepare_ms, prepare_opens = (perf_counter() - begin) * 1000, db_opens - render_opens
        start()
        prepare()
        _, peak = get_traced_memory()
        stop()
    return {"sourcedNotes": count, "renderAndConstraintsMs": round(render_ms, 2), "renderDbOpens": render_opens,
            "promptPreparationMs": round(prepare_ms, 2), "promptDbOpens": prepare_opens,
            "promptBytes": len(prompt.encode()), "promptPeakPythonMiB": round(peak / 2**20, 2)}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--k", type=int, default=3)
    parser.add_argument("--foreground-notes", type=int, default=0)
    options = parser.parse_args()
    if options.k < 1:
        parser.error("--k must be positive")
    scratch = Path(__file__).resolve().parents[1] / '.test-runs'
    scratch.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=scratch) as directory:
        report = foreground_benchmark(Path(directory), options.foreground_notes) if options.foreground_notes else benchmark(Path(directory), options.k)
        print(json.dumps(report, ensure_ascii=not sys.stdout.isatty(), indent=2))
