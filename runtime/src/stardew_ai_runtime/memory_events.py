"""Record game-owned evidence. A recollection never asserts current world state."""
from __future__ import annotations

import hashlib
import json

from .memory_archive import MemoryArchive


def game_date(snapshot):
    world = snapshot.get("world") if isinstance(snapshot, dict) else None
    if not isinstance(world, dict):
        return ""
    parts = [world.get(key) for key in ("year", "season", "dayOfMonth")]
    return ":".join(map(str, parts)).lower() if all(p is not None for p in parts) else ""


def record_event(run_dir, save_id, snapshot, *, event_id, kind, text, companion_id="",
                 request_id="", goal_id="", action_id="", speaker="", source_ref="", details=None,
                 branch_id=""):
    if not run_dir or not save_id or not event_id:
        return
    world = snapshot.get("world") if isinstance(snapshot, dict) else None
    world = world if isinstance(world, dict) else {}
    fields = dict(details or {})
    if world.get("timeOfDay") is not None:
        fields["gameTime"] = world["timeOfDay"]
    MemoryArchive(run_dir).append(
        save_id, event_id=event_id, game_date=game_date(snapshot), kind=kind, text=text,
        companion_id=companion_id, branch_id=branch_id, request_id=request_id or "", goal_id=goal_id or "",
        action_id=action_id or "", speaker=speaker, source_ref=source_ref,
        location=fields.get("locationId") or world.get("currentLocation") or "", details=fields)


def content_id(*parts):
    return hashlib.sha256(json.dumps(parts, ensure_ascii=False, sort_keys=True).encode()).hexdigest()


def record_receipt(run_dir, save_id, snapshot, operation, result, *, request_id="", goal_id="",
                   companion_id="", location=""):
    command = result.get("commandId")
    if not command or (result.get("saveId") and result["saveId"] != save_id):
        return
    status = result.get("terminalState") or result.get("status") or "unknown"
    terminal = status in {"succeeded", "partially-succeeded", "failed", "cancelled", "rejected"}
    count = result.get("completedCount") if terminal else None
    label = str(count) if type(count) is int and count >= 0 else "未知"
    record_event(run_dir, save_id, snapshot, event_id=f"action:{command}:{status}",
                 kind="action_receipt", text=f"{operation} · {status} · 已完成数量 {label}",
                 companion_id=companion_id, action_id=command, goal_id=goal_id, request_id=request_id,
                 speaker="game", details={"operation": operation, "receipt": result, "locationId": location},
                 branch_id=result.get("gameSessionId") or "")


def evidence_filter(archive, save_id, scope):
    states = {}

    def prepare(event_ids):
        missing = {event for event in event_ids if event and event not in states}
        if missing:
            found = archive.evidence_states(save_id, missing, **scope)
            states.update((event, found.get(event, (False, False))) for event in missing)

    def visible(event_id):
        prepare([event_id])
        return states[event_id][0]

    def withdrawn(event_id):
        prepare([event_id])
        return states[event_id][1]

    visible.prepare = prepare
    visible.withdrawn = withdrawn
    return visible


def source_provenance(archive, save_id, companion_id, source_id):
    row = archive.evidence(save_id, source_id, companion_id=companion_id) if source_id else None
    if not row:
        return {}
    return {"sourceEventId": row["eventId"], "sourceKind": row["kind"], "sourceSequence": row["sequence"], "sourceRequestId": row["requestId"],
            "sourceSessionId": row["details"].get("sourceSessionId") or row["companionId"], "gameDate": row["gameDate"],
            "gameTime": row.get("gameTime"), "branchId": row["branchId"],
            "sourceCommandId": row["actionId"]}


def compact_diary_page(page):
    """List results are pointers. A single large native receipt is read by event ID."""
    result = dict(page)
    overview = []
    for event in page.get("events", []):
        fields = {key: value for key, value in event.items() if key != "details" and value not in (None, "")}
        fields["text"] = event["text"][:360]
        fields["isCurrentWorldState"] = False
        overview.append(fields)
    result["events"] = overview
    for group in result.get("groups", []) + result.get("dailyGroups", []):
        ids = group.get("sourceEventIds", [])
        if len(ids) > 12:
            group.setdefault("sourceCount", len(ids))
            group["sourceEventIds"] = ids[:12]
    return result


def evidence_page(event, offset):
    if event is None:
        return {"event": None}
    # Preserve complete small evidence in its native structure. Large evidence is
    # returned as contiguous character slices of the exact serialized record.
    raw = json.dumps(event, ensure_ascii=False, separators=(",", ":"))
    size = 7200
    if len(raw) <= size:
        return {"event": event, "nextEvidenceOffset": None}
    start = max(0, offset)
    end = min(len(raw), start + size)
    return {"eventId": event["eventId"], "gameDate": event["gameDate"], "offset": start,
            "historical": event["historical"], "jsonFragment": raw[start:end],
            "nextEvidenceOffset": end if end < len(raw) else None}
