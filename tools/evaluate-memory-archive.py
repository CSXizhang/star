"""Replay bounded diary and cost workloads using only synthetic, local game evidence."""
import argparse
import json
import statistics
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "runtime" / "src"))
from stardew_ai_runtime.companion_memory import CompanionMemoryStore
from stardew_ai_runtime.memory_archive import MemoryArchive


def timed(fn, repeats):
    samples = []
    result = None
    for _ in range(repeats):
        start = time.perf_counter()
        result = fn()
        samples.append(1000 * (time.perf_counter() - start))
    return result, round(statistics.median(samples), 3)


def replay(directory, history_days, repeats=5):
    archive = MemoryArchive(directory)
    memory = CompanionMemoryStore(directory / "data" / "companion-memory.json")
    save, partner, day = "synthetic-farm", "fixture", "3:spring:7"
    def write(key, date, kind, text, **fields):
        archive.append(save, event_id=key, game_date=date, kind=kind, text=text, **fields)
    # Routine history precedes identical new material in all three replays.
    seasons = ("spring", "summer", "fall", "winter")
    for ordinal in range(history_days):
        date = f"{ordinal // 112 + 1}:{seasons[ordinal // 28 % 4]}:{ordinal % 28 + 1}"
        for index in range(2):
            key = f"water-{ordinal}-{index}"
            write(key, date, "action_receipt", "浇水成功", action_id=key,
                  details={"operation": "water", "receipt": {"terminalState": "succeeded", "completedCount": 1}})
        assert archive.maintain(save, date)["modelCalls"] == 0
    memory.add(save, "agreement", "只保留池塘边的树", "player", day, 0, entry_id="tree-rule")
    write("source-tree", day, "player_chat", "只保留池塘边的树")
    write("rare", day, "player_chat", "把蓝灯放在木道东端", request_id="walkway", speaker="玩家")
    for key, command, count in (("wait", "lay-A", None), ("done", "lay-A", 3),
                                ("repeated", "lay-A", 3), ("zero", "lay-B", 0)):
        receipt = {"terminalState": "succeeded", "completedCount": count} if count is not None else {}
        write(key, day, "action_receipt", "木道施工回执", goal_id="boardwalk", action_id=command,
              details={"operation": "铺路", "receipt": receipt})
    for idx in (1, 2):
        write(f"source-fish-{idx}", f"3:spring:{idx}", "player_chat", "一起钓鱼")
        write(f"habit-{idx}", f"3:spring:{idx}", "habit_support", "共同钓鱼经历",
              details={"topicId": "fishing", "sourceEventIds": [f"source-fish-{idx}"]})
    write("stop", day, "player_chat", "以后别约我钓鱼")
    write("cancel", day, "invitation_cancelled", "暂停邀请",
          details={"topicId": "fishing", "sourceEventIds": ["stop"]})
    additions = 12
    raw, latency = timed(lambda: archive.search(save, "蓝灯", companion_id=partner), repeats)
    baseline = memory.recall(save, "池塘", companion_id=partner)["results"]
    rules = archive.growth(save, topic_id="fishing")["topics"]
    batch = archive.maintain(save, day)
    assert batch["processed"] == additions
    daily, daily_ms = timed(lambda: archive.daily_review(save, day), repeats)
    season, season_ms = timed(lambda: archive.season_review(save, "3:spring", limit=16), repeats)
    def score(label, payload):
        rows = [row for section in payload for row in section]
        answers = (
            any(row.get("text") == "只保留池塘边的树" and row.get("kind") == "agreement" for row in rows),
            any(row.get("eventId") == "rare" and "木道东端" in row["text"] for row in rows),
            any(row.get("invitationAllowed") is False and "stop" in row["sourceEventIds"] for row in rows),
            any(row.get("goalId") == "boardwalk" and row.get("completedCount") == 3
                and row.get("actionCount") == 2 for row in rows),
        )
        return {"mode": label, "checksPassed": sum(answers), "checks": len(answers),
                "observed": dict(zip(("currentAgreement", "unnotedQuote", "cancelledInvite", "receiptTotal"), answers)),
                "selectedJsonChars": len(json.dumps(payload, ensure_ascii=False, separators=(",", ":")))}
    base_payload = [baseline, raw["events"], rules]
    return {"historyDays": history_days, "routineEvents": history_days * 2, "newEvents": additions,
            "processedNew": batch["processed"], "realProviderCalls": 0, "meteredTokens": 0,
            "medianLocalMs": {"lookup": latency, "daily": daily_ms, "season": season_ms},
            "modes": [
                score("existing_notes", [baseline]), score("local_evidence_and_rules", base_payload),
                score("plus_daily", [*base_payload, daily["groups"]]),
                score("plus_season", [*base_payload, daily["groups"], season["groups"]])],
            "seasonSelected": len(season["events"]), "seasonLimit": 16}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--history-days", nargs="+", type=int, default=[1, 28, 224])
    parser.add_argument("--repeats", type=int, default=5)
    args = parser.parse_args()
    results = []
    with tempfile.TemporaryDirectory(prefix="star-memory-replay-") as tmp:
        for length in args.history_days:
            results.append(replay(Path(tmp) / str(length), length, args.repeats))
    print(json.dumps(results, ensure_ascii=False, indent=2))
