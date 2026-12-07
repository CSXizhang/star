"""Local F8 diary projection and player revisions. No provider calls."""
import json
import os

from stardew_ai_runtime.memory_archive import MemoryArchive
from stardew_ai_runtime.memory_events import evidence_filter
from stardew_ai_runtime.protocol import Envelope


def daily_limit():
    try:
        return max(0, int(os.environ.get("STARDEW_AI_MEMORY_DAILY_LIMIT", "128")))
    except ValueError:
        return 128


def _row(identity, kind, text, date="", *, source="", detail=None, ref=None, edit=False, withdraw=False):
    row = {"id": identity, "kind": kind, "text": str(text), "gameDate": date, "createdAt": "",
            "source": source, "detail": detail, "sourceEventId": ref, "canCorrect": edit,
            "canWithdraw": withdraw}
    return {k: v for k, v in row.items() if v is not None}


def _event(row, *, full=False):
    labels = (("eventId", "事件"), ("gameDate", "日期"), ("gameTime", "时间"), ("branchId", "分支"),
              ("requestId", "要求"), ("goalId", "工程"), ("actionId", "动作"), ("location", "地点"))
    fields = [f"{label} {row[key]}" for key, label in labels if row.get(key)]
    if full and row.get("details"):
        fields.append(json.dumps(row["details"], ensure_ascii=False, indent=2))
    if row.get("historical"):
        fields.append("历史分支记录")
    if not row.get("sourceRef") and row.get("details", {}).get("sourceEventIds"):
        row = {**row, "sourceRef": row["details"]["sourceEventIds"][0]}
    return _row(row["eventId"], row["kind"], row["text"], row["gameDate"], source=row.get("speaker") or "记录",
                detail="\n".join([row["text"], *fields]), ref=row.get("sourceRef") or (None if full else row["eventId"]), edit=True,
                withdraw=True)


def note_row(row):
    provenance = row.get("provenance") or {}
    ref = provenance.get("sourceEventId")
    status = row.get("status") or "current"
    lines = [row["text"], f"版本 {row['id']} · {status}", f"适用范围 {row.get('scope') or '未注明'}",
             f"依据 {ref or '未定位'}"]
    if row.get("derivedFrom"):
        lines.append("前一版本 " + str(row["derivedFrom"]))
    return _row(row["id"], row["kind"], row["text"], row.get("gameDate", ""), source=row.get("source", ""),
                detail="\n".join(lines), ref=ref, edit=status == "current" and row["kind"] != "event",
                withdraw=status == "current")


def record_edit_source(bridge, save, request, op, text, entry_id="", source_ref=""):
    archive = MemoryArchive(bridge.run_dir)
    scope = bridge._memory_archive_scope(save)
    event_id = "memory-edit:" + request
    day = bridge._current_game_day_key or "unknown"
    clock = ((bridge._latest_snapshot_payload or {}).get("world") or {}).get("timeOfDay")
    session = bridge.get_conversation_id(save)
    details = {"operation": op, "targetId": entry_id, "gameTime": clock}
    archive.append(save, event_id=event_id, game_date=day, kind="correction" if source_ref else "player_edit",
                   text=text or "撤下记忆", request_id=request, source_ref=source_ref or "",
                   speaker="player", details=details, **scope)
    event = archive.evidence(save, event_id, **scope) or {}
    return {"sourceEventId": event_id, "sourceRequestId": request, "sourceSessionId": session,
            "gameDate": day, "gameTime": clock, "branchId": event.get("branchId")}


def _note(store, save, cid, key, visible):
    rows = store.recall(save, companion_id=cid, note_id=key, limit=1, evidence_visible=visible)["results"]
    return rows[0] if rows else None


def _revise(bridge, archive, scope, save, request, view, payload):
    key, op, text = payload.get("id"), payload.get("op"), payload.get("text")
    if not isinstance(key, str) or not key or op not in {"delete", "correct"}:
        raise ValueError("请选择要修订的条目")
    if op == "correct" and (not isinstance(text, str) or not 0 < len(text.strip()) <= 200):
        raise ValueError("纠正文字须为 1 至 200 字")
    if view in {"notes", "versions"}:
        store = bridge._memory_store
        cid = scope["companion_id"]
        note = _note(store, save, cid, key, evidence_filter(archive, save, scope))
        if not note or note.get("status") != "current":
            raise ValueError("记忆版本已变化，请重新查询")
        provenance = record_edit_source(bridge, save, request, op, text, key)
        if op == "delete" and not note.get("companionId"):
            status, result = store.delete(save, key, store.list(save)["memoryRevision"], provenance=provenance)
        elif op == "delete":
            status, result = store.forget_note(save, key, companion_id=cid, provenance=provenance)
        elif note.get("companionId"):
            status, result = store.save_note(save, text, note_id=key, companion_id=cid, source="player",
                                             title=note.get("title", ""), kind=note["kind"],
                                             game_date=provenance["gameDate"], provenance=provenance)
        else:
            revision = store.list(save)["memoryRevision"]
            status, result = store.correct(save, key, text, revision, provenance=provenance)
        if status != "confirmed":
            raise ValueError(result.get("reason", "修订失败"))
        return
    event = archive.evidence(save, key, **scope)
    if not event:
        raise ValueError("找不到这条记录")
    if op == "correct":
        record_edit_source(bridge, save, request, op, text, key, key)
    else:
        archive.withdraw(save, key, companion_id=scope["companion_id"])


def _page(bridge, archive, save, scope, journal):
    view = journal.get("view", "events")
    query = str(journal.get("query") or "")[:200]
    date = str(journal.get("gameDate") or "")[:32]
    ref = str(journal.get("sourceRef") or "")
    offset = journal.get("offset", 0)
    if type(offset) is not int or offset < 0:
        raise ValueError("无效的页码")
    paging = dict(offset=offset, limit=12)
    if view == "usage":
        data = archive.usage(save, game_date=query)
        return [_row(row["category"], "用量", row["category"], query,
                     detail="\n".join([f"用途 {row['category']}", f"调用 {row['calls']}",
                     f"输入 {row['inputTokens']} · 输出 {row['outputTokens']}",
                     f"缓存读 {row['cacheRead']} · 缓存写 {row['cacheWrite']}",
                     f"耗时 {row['durationMs']} ms · 未计量 {row['unmeteredCalls']}"])) for row in data], None
    if view == "evidence":
        row = archive.evidence(save, ref, **scope)
        return ([_event(row, full=True)] if row else []), None
    if view in {"notes", "versions"}:
        store = bridge._memory_store
        cid = scope["companion_id"]
        visible = evidence_filter(archive, save, scope)

        if view == "versions":
            rows, visited, pending = [], set(), [ref]
            while pending and len(rows) < offset + 13:
                key = pending.pop(0)
                if key in visited:
                    continue
                visited.add(key)
                row = _note(store, save, cid, key, visible)
                if row:
                    rows.append(note_row(row))
                    for field in ("derivedFrom", "superseded_by"):
                        ids = row.get(field) or []
                        pending.extend([ids] if isinstance(ids, str) else ids)
            return rows[offset:offset + 12], offset + 12 if len(rows) > offset + 12 else None
        page = store.recall(save, query, companion_id=cid, game_date=bridge._current_game_day_key or "", evidence_visible=visible, **paging)
        return [note_row(row) for row in page["results"]], page["nextOffset"]
    if view in {"day", "day-raw"}:
        date = ref
    if view in {"date", "day"} and date.count(":") in (1, 2):
        season = date.count(":") == 1
        review = archive.season_review if season else archive.daily_review
        page = review(save, date, **scope, **paging)
        rows = []
        for group in page["groups"]:
            day = group["gameDate"]
            ids = group["sourceEventIds"]
            label = group["summary"]
            rows.append(_row(ids[0], "季度回顾" if season else "当日概述", label, day,
                             ref=day,
                             detail=label + "\n依据 " + "、".join(ids)))
        if rows:
            return rows, page["nextOffset"]
    page = archive.diary(save, query, game_date=ref if view == "day" else date, **scope, **paging,
                         source_ref=ref if view == "revisions" else "")
    return [_event(row) for row in page["events"]], page["nextOffset"]


def diary_reply(bridge, msg_type, payload, active_save):
    save = str(payload.get("saveId") or "")
    request = str(payload.get("requestId") or "")
    rows, next_offset, reason = [], None, None
    try:
        if not request or not save or save != active_save:
            raise ValueError("当前存档已变化，请重新打开日记")
        journal = payload["journal"]
        if not isinstance(journal, dict):
            raise ValueError("无效的日记查询")
        archive = MemoryArchive(bridge.run_dir)
        scope = bridge._memory_archive_scope(save)
        if msg_type == "life.memory.edit":
            _revise(bridge, archive, scope, save, request, journal.get("view"), payload)
        rows, next_offset = _page(bridge, archive, save, scope, journal)
    except ValueError as exc:
        reason = str(exc)
    return Envelope.create_life_memory_state(bridge.instance_id, request, save, rows, 0,
        status="failed" if reason else "confirmed", reason=reason, journal=True, next_offset=next_offset)
