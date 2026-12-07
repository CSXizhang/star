"""Local, identity-scoped evidence archive. Game state is never restored from it."""
from __future__ import annotations

import hashlib
import json
import math
import sqlite3
from contextlib import contextmanager
from functools import lru_cache
from pathlib import Path

from .memory_recall import calendar_matcher, day_number, index_terms, query_terms, rank_intent

_SCHEMA = """
CREATE TABLE IF NOT EXISTS events(
    sequence INTEGER PRIMARY KEY AUTOINCREMENT, saveId TEXT NOT NULL, eventId TEXT NOT NULL,
    gameDate TEXT NOT NULL, kind TEXT NOT NULL, text TEXT NOT NULL, companionId TEXT NOT NULL,
    branchId TEXT NOT NULL, requestId TEXT NOT NULL, goalId TEXT NOT NULL, actionId TEXT NOT NULL,
    location TEXT NOT NULL, speaker TEXT NOT NULL, sourceRef TEXT NOT NULL, details TEXT NOT NULL,
    UNIQUE(saveId,eventId));
CREATE INDEX IF NOT EXISTS events_scope ON events(saveId,sequence);
CREATE INDEX IF NOT EXISTS events_date ON events(saveId,gameDate,sequence);
CREATE INDEX IF NOT EXISTS events_goal ON events(saveId,goalId,sequence);
CREATE INDEX IF NOT EXISTS events_request ON events(saveId,requestId,sequence);
CREATE INDEX IF NOT EXISTS events_action ON events(saveId,actionId,sequence);
CREATE INDEX IF NOT EXISTS events_source ON events(saveId,sourceRef,sequence);
CREATE TABLE IF NOT EXISTS branches(saveId TEXT PRIMARY KEY, branchId TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS loads(saveId TEXT, branchId TEXT, PRIMARY KEY(saveId,branchId));
CREATE TABLE IF NOT EXISTS backfill(saveId TEXT, archive TEXT, cursor INTEGER, total INTEGER,
    signature TEXT, anchor TEXT, baseline INTEGER,
    PRIMARY KEY(saveId,archive));
CREATE TABLE IF NOT EXISTS rollback_events(saveId TEXT,eventId TEXT, PRIMARY KEY(saveId,eventId));
CREATE TABLE IF NOT EXISTS ancestry(saveId TEXT, branchId TEXT, ancestor TEXT,
    cutoff INTEGER, lastDay INTEGER, PRIMARY KEY(saveId,branchId,ancestor));
CREATE TABLE IF NOT EXISTS withdrawn(saveId TEXT, eventId TEXT, PRIMARY KEY(saveId,eventId));
CREATE TABLE IF NOT EXISTS progress(saveId TEXT, companionId TEXT, branchId TEXT,
    cursor INTEGER, cutoff INTEGER, PRIMARY KEY(saveId,companionId,branchId));
CREATE TABLE IF NOT EXISTS daily(saveId TEXT, companionId TEXT, gameDate TEXT, consumed INTEGER,
    PRIMARY KEY(saveId,companionId,gameDate));
CREATE TABLE IF NOT EXISTS batches(id INTEGER PRIMARY KEY, saveId TEXT, companionId TEXT,
    branchId TEXT, gameDate TEXT, startSeq INTEGER, endSeq INTEGER, cutoff INTEGER,
    eventCount INTEGER, version INTEGER);
CREATE TABLE IF NOT EXISTS batch_sources(batchId INTEGER, sequence INTEGER,
    PRIMARY KEY(batchId,sequence)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS usage(saveId TEXT, provider TEXT, callId TEXT, gameDate TEXT,
    category TEXT, inputTokens INTEGER, outputTokens INTEGER, cacheRead INTEGER,cacheWrite INTEGER,
    durationMs INTEGER, metered INTEGER, PRIMARY KEY(saveId,provider,callId));
PRAGMA user_version=1;
"""
_INDEX_SCHEMA = """
CREATE TABLE IF NOT EXISTS terms(saveId TEXT, term TEXT, sequence INTEGER,
    PRIMARY KEY(saveId,term,sequence)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS sources(sequence INTEGER, sourceId TEXT,
    PRIMARY KEY(sequence,sourceId)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS parents(sequence INTEGER, parentId TEXT,
    PRIMARY KEY(sequence,parentId)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS diary_items(sequence INTEGER PRIMARY KEY, batchId INTEGER);
CREATE TABLE IF NOT EXISTS topics(saveId TEXT,topicId TEXT,sequence INTEGER,
    PRIMARY KEY(saveId,topicId,sequence)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS roots(sequence INTEGER,eventId TEXT,
    PRIMARY KEY(sequence,eventId)) WITHOUT ROWID;
"""
_IN_SCOPE = """e.saveId=? AND e.companionId IN ('',?)
    AND NOT EXISTS(SELECT 1 FROM withdrawn w WHERE w.saveId=e.saveId AND w.eventId=e.eventId)"""
_VISIBLE = _IN_SCOPE + """ AND NOT EXISTS(SELECT 1 FROM sources s JOIN withdrawn w ON w.saveId=e.saveId
                   AND w.eventId=s.sourceId WHERE s.sequence=e.sequence)"""
_COLUMNS = ("saveId", "eventId", "gameDate", "kind", "text", "companionId", "branchId",
            "requestId", "goalId", "actionId", "location", "speaker", "sourceRef", "details")
_CURRENT = """(NOT EXISTS(SELECT 1 FROM rollback_events rb WHERE rb.saveId=e.saveId AND rb.eventId=e.eventId)
    AND e.branchId!='legacy-unknown' AND (?='' OR e.branchId=? OR EXISTS(
    SELECT 1 FROM ancestry a WHERE a.saveId=e.saveId AND a.branchId=? AND a.ancestor=e.branchId
    AND e.sequence<=a.cutoff AND archive_day(e.gameDate)<=a.lastDay)))"""
_GROWTH = {"habit_support", "habit_counterexample", "invitation_cancelled", "invitation_allowed",
           "commitment_made", "commitment_fulfilled", "commitment_cancelled"}
_PLAYER_AUTHORITY = {"player_chat", "player_choice", "player_edit", "correction"}
_TERMINAL = {"succeeded", "partially-succeeded", "failed", "cancelled", "rejected"}


@lru_cache(maxsize=2)
def _native_history(path, signature):
    # The native writer atomically replaces a single JSON array. Reuse that parsed version
    # across bounded pages, and consult only stat metadata when there is no new work.
    return json.loads(path.read_text(encoding="utf-8-sig"))


class MemoryArchive:
    def __init__(self, run_dir: Path | str):
        self.path = Path(run_dir) / "data" / "memory-archive.sqlite3"
        self.path.parent.mkdir(parents=True, exist_ok=True)
        with self._db() as conn:
            version = conn.execute("PRAGMA user_version").fetchone()[0]
            if version == 0:
                conn.executescript("BEGIN IMMEDIATE;\n" + _SCHEMA + _INDEX_SCHEMA + "COMMIT;")
            elif version != 1:
                raise ValueError(f"Unsupported memory archive version {version}")

    @contextmanager
    def _db(self, *, write=False):
        conn = sqlite3.connect(self.path, timeout=5)
        conn.row_factory = sqlite3.Row
        conn.create_function("archive_day", 1, day_number, deterministic=True)
        try:
            conn.execute("BEGIN IMMEDIATE" if write else "BEGIN")
            yield conn
            conn.commit()
        finally:
            conn.close()

    @staticmethod
    def _active(conn, save_id):
        row = conn.execute("SELECT branchId FROM branches WHERE saveId=?", (save_id,)).fetchone()
        return row[0] if row else ""

    def set_branch(self, save_id, branch_id):
        if not save_id or not branch_id:
            raise ValueError("A save and loaded branch are required")
        with self._db(write=True) as conn:
            conn.execute("INSERT OR REPLACE INTO branches VALUES(?,?)", (save_id, branch_id))

    def save_checkpoint(self, save_id, game_date, *, branch_id=""):
        with self._db() as conn:
            row = conn.execute("SELECT COALESCE(MAX(sequence),0) FROM events WHERE saveId=?",
                               (save_id,)).fetchone()
            return {"saveId": save_id, "branchId": branch_id or self._active(conn, save_id),
                    "sequence": row[0], "gameDate": game_date}

    def _watermark(self, save_id, branch, sequence, game_date):
        directory = self.path.parent / "memory-watermarks"
        directory.mkdir(exist_ok=True)
        target = directory / (hashlib.sha256(save_id.encode()).hexdigest().upper() + ".json")
        # All watermark writers hold this archive's SQLite write lock.
        tmp = directory / "watermark.tmp"
        try:
            tmp.write_text(json.dumps(dict(saveId=save_id, branchId=branch, sequence=sequence,
                                           gameDate=game_date), ensure_ascii=False), encoding="utf-8")
            tmp.replace(target)
        finally:
            tmp.unlink(missing_ok=True)

    def load_checkpoint(self, save_id, session_id, game_date, *, checkpoint=None):
        if not save_id or not session_id:
            raise ValueError("A save and load session are required")
        day = day_number(game_date)
        with self._db(write=True) as conn:
            inserted = conn.execute("INSERT OR IGNORE INTO loads VALUES(?,?)", (save_id, session_id))
            if not inserted.rowcount:
                return False
            parent = self._active(conn, save_id)
            cutoff = conn.execute("SELECT COALESCE(MAX(sequence),0) FROM events WHERE saveId=?",
                                  (save_id,)).fetchone()[0]
            last_day = day - 1 if day is not None else -1
            if checkpoint is not None:
                if (checkpoint.get("saveId", save_id) != save_id
                        or type(checkpoint.get("sequence")) is not int
                        or checkpoint["sequence"] < 0):
                    raise ValueError("Archive checkpoint does not match the loaded save")
                parent, cutoff = checkpoint["branchId"], min(cutoff, checkpoint["sequence"])
                saved_day = day_number(checkpoint.get("gameDate"))
                if saved_day is not None and day is not None:
                    last_day = min(saved_day, day)
            if parent and parent != session_id:
                conn.execute("INSERT INTO ancestry SELECT saveId,?,ancestor,MIN(cutoff,?),"
                             "MIN(lastDay,?) FROM ancestry WHERE saveId=? AND branchId=?",
                             (session_id, cutoff, last_day, save_id, parent))
                conn.execute("INSERT INTO ancestry VALUES(?,?,?,?,?)",
                             (save_id, session_id, parent, cutoff, last_day))
            conn.execute("INSERT OR REPLACE INTO branches VALUES(?,?)", (save_id, session_id))
            conn.execute("DELETE FROM backfill WHERE saveId=? AND archive='live'", (save_id,))
            name = hashlib.sha256(save_id.encode()).hexdigest().upper() + ".json"
            conv = self.path.parent / "conversations"
            if not (conv / name).is_file() and not (conv / (name + ".history.json")).is_file():
                conn.execute("INSERT INTO backfill VALUES(?,'live',0,0,'','',0)", (save_id,))
            current_seq = conn.execute("SELECT COALESCE(MAX(sequence),0) FROM events WHERE saveId=?",
                                       (save_id,)).fetchone()[0]
            self._watermark(save_id, session_id, current_seq, game_date)
            return True

    @staticmethod
    def _index(conn, row):
        content = " ".join(row[key] for key in (
            "text", "kind", "goalId", "requestId", "actionId", "location", "speaker", "eventId", "gameDate"))
        words = index_terms(content)
        words.update(c for c in content if "\u3400" <= c <= "\u9fff")
        conn.executemany("INSERT OR IGNORE INTO terms VALUES(?,?,?)", (
            (row["saveId"], word, row["sequence"]) for word in words))
        if row["kind"] in _GROWTH:
            topic = json.loads(row["details"]).get("topicId")
            if isinstance(topic, str) and topic.strip():
                conn.execute("INSERT OR IGNORE INTO topics VALUES(?,?,?)",
                             (row["saveId"], topic, row["sequence"]))

    @staticmethod
    def _link_sources(conn, row):
        details = json.loads(row["details"])
        save_id, companion_id = row["saveId"], row["companionId"]
        kind, event_id, source_ref = row["kind"], row["eventId"], row["sourceRef"]
        refs = details.get("sourceEventIds") or []
        if not isinstance(refs, list) or any(not isinstance(ref, str) for ref in refs):
            raise ValueError("sourceEventIds must contain event identities")
        refs = set(refs)
        if source_ref:
            refs.add(source_ref)
        for ref in refs:
            origin = conn.execute("SELECT sequence,companionId FROM events WHERE saveId=? "
                                  "AND eventId=? AND sequence<?", (save_id, ref, row["sequence"])).fetchone()
            if ref == event_id or (not origin and ref != source_ref):
                raise ValueError("Source event does not exist in this save")
            if origin and (origin["sequence"] == row["sequence"] or
                           origin["companionId"] not in ("", companion_id)):
                raise ValueError("Source event is outside this identity's scope")
            if origin:
                conn.execute("INSERT OR IGNORE INTO parents VALUES(?,?)", (row["sequence"], ref))
                conn.execute("INSERT OR IGNORE INTO sources SELECT ?,sourceId FROM sources "
                             "WHERE sequence=?", (row["sequence"], origin["sequence"]))
            conn.execute("INSERT OR IGNORE INTO sources VALUES(?,?)", (row["sequence"], ref))
        explicit_sources = details.get("sourceEventIds") or []
        if kind in _GROWTH and (not explicit_sources or not isinstance(details.get("topicId"), str)
                                or not details["topicId"].strip()):
            raise ValueError("Growth annotations require a topic and original evidence")
        if explicit_sources:
            for ref in explicit_sources:
                conn.execute("INSERT OR IGNORE INTO roots SELECT ?,r.eventId FROM roots r "
                             "JOIN events e ON e.sequence=r.sequence WHERE e.saveId=? AND e.eventId=?",
                             (row["sequence"], save_id, ref))
        else:
            conn.execute("INSERT INTO roots VALUES(?,?)", (row["sequence"], event_id))

    def append(self, save_id, *, event_id, game_date, kind, text, companion_id="",
               branch_id="", request_id="", goal_id="", action_id="", location="",
               speaker="", source_ref="", details=None):
        if not save_id or not event_id or not kind or not isinstance(text, str):
            raise ValueError("A save, stable event identity, source kind and text are required")
        details = {} if details is None else details
        if not isinstance(details, dict):
            raise ValueError("Event details must be an object")
        encoded = json.dumps(details, ensure_ascii=False, allow_nan=False)
        with self._db(write=True) as conn:
            branch = branch_id or self._active(conn, save_id)
            inserted = conn.execute(f"INSERT INTO events({','.join(_COLUMNS)}) VALUES("
                                    + ",".join("?" for _ in _COLUMNS)
                                    + ") ON CONFLICT(saveId,eventId) DO NOTHING",
                                    (save_id, event_id, (game_date or "").casefold(), kind, text, companion_id,
                                     branch, request_id, goal_id, action_id, location, speaker,
                                     source_ref, encoded))
            if inserted.rowcount:
                row = conn.execute("SELECT * FROM events WHERE sequence=?",
                                   (inserted.lastrowid,)).fetchone()
                self._link_sources(conn, row)
                self._index(conn, row)
                if branch == self._active(conn, save_id) and game_date:
                    self._watermark(save_id, branch, row["sequence"], game_date)
            return {"eventId": event_id, "inserted": bool(inserted.rowcount)}

    @staticmethod
    def _wire(row, branch):
        result = {key: row[key] for key in (*_COLUMNS, "sequence")}
        result["details"] = json.loads(result["details"])
        if "gameTime" in result["details"]:
            result["gameTime"] = result["details"]["gameTime"]
        result["historical"] = (not bool(row["isCurrent"]) if "isCurrent" in row.keys()
                                else bool(branch and result["branchId"] != branch))
        return result

    def evidence_states(self, save_id, event_ids, *, companion_id="", branch_id=""):
        """Resolve current-world and withdrawal flags without loading source prose or receipts."""
        ids = list(set(event_ids))
        states = {}
        if not ids:
            return states
        with self._db() as conn:
            active = branch_id or self._active(conn, save_id)
            for start in range(0, len(ids), 400):
                chunk = ids[start:start + 400]
                placeholders = ",".join("?" for _ in chunk)
                query = f"""WITH RECURSIVE candidates AS (
                    SELECT e.eventId,e.sequence,{_CURRENT} AS current,
                    EXISTS(SELECT 1 FROM withdrawn w WHERE w.saveId=e.saveId AND w.eventId=e.eventId) AS directly,
                    EXISTS(SELECT 1 FROM sources s JOIN withdrawn w ON w.saveId=e.saveId AND w.eventId=s.sourceId
                           WHERE s.sequence=e.sequence) AS affected
                    FROM events e WHERE e.saveId=? AND e.companionId IN ('',?) AND e.eventId IN ({placeholders})),
                    live(sequence,eventId) AS (
                      SELECT sequence,eventId FROM candidates WHERE affected AND NOT directly
                      UNION SELECT e.sequence,e.eventId FROM live l JOIN parents p ON p.sequence=l.sequence
                      JOIN events e ON e.eventId=p.parentId WHERE {_IN_SCOPE}),
                    supported(sequence,eventId) AS (
                      SELECT l.sequence,l.eventId FROM live l WHERE NOT EXISTS(
                        SELECT 1 FROM parents p WHERE p.sequence=l.sequence)
                      UNION SELECT l.sequence,l.eventId FROM supported s JOIN parents p ON p.parentId=s.eventId
                      JOIN live l ON l.sequence=p.sequence)
                    SELECT eventId,(current AND NOT directly AND NOT affected),
                           (directly OR (affected AND sequence NOT IN (SELECT sequence FROM supported)))
                    FROM candidates"""
                for event, current, withdrawn in conn.execute(
                        query, (active, active, active, save_id, companion_id, *chunk, save_id, companion_id)):
                    states[event] = (bool(current), bool(withdrawn))
        return states

    def evidence(self, save_id, event_id, *, companion_id="", branch_id=""):
        with self._db() as conn:
            active = branch_id or self._active(conn, save_id)
            row = conn.execute(f"SELECT e.*, {_CURRENT} AS isCurrent FROM events e "
                               f"WHERE {_VISIBLE} AND e.eventId=?",
                               (active, active, active, save_id, companion_id, event_id)).fetchone()
            return self._wire(row, active) if row else None

    def withdraw(self, save_id, event_id, *, companion_id=""):
        with self._db(write=True) as conn:
            found = conn.execute("SELECT 1 FROM events WHERE saveId=? AND eventId=? "
                                 "AND companionId IN ('',?)", (save_id, event_id, companion_id))
            if not found.fetchone():
                return False
            conn.execute("INSERT OR IGNORE INTO withdrawn VALUES(?,?)", (save_id, event_id))
            return True

    def reconcile_receipt(self, save_id, command_id, payload):
        status = payload.get("terminalState")
        if not command_id or status not in _TERMINAL or payload.get("commandId", command_id) != command_id:
            return False
        with self._db() as conn:
            rows = conn.execute("SELECT * FROM events WHERE saveId=? AND actionId=? "
                                "AND kind='action_receipt' ORDER BY sequence", (save_id, command_id))
            for row in rows:
                details = json.loads(row["details"])
                original = details.get("receipt") or {}
                if original.get("terminalState") in _TERMINAL:
                    continue
                break
            else:
                return False
            rows.close()
            branch = row["branchId"] or ("legacy-unknown" if self._active(conn, save_id) else "")
        operation = details.get("operation") or ""
        count = payload.get("completedCount")
        label = str(count) if type(count) is int and count >= 0 else "未知"
        result = self.append(save_id, event_id=f"action:{command_id}:{status}", kind="action_receipt",
                             text=f"{operation} · {status} · 已完成数量 {label}", game_date=row["gameDate"],
                             companion_id=row["companionId"], branch_id=branch, request_id=row["requestId"],
                             goal_id=row["goalId"], action_id=command_id, location=row["location"],
                             speaker="game", source_ref=row["eventId"], details={**details, "receipt": payload})
        return result["inserted"]

    @staticmethod
    def _surviving_roots(conn, save_id, event_id, companion_id):
        # Each path must reach an independent original without crossing a tombstone.
        query = f"""WITH RECURSIVE live(sequence,eventId) AS (
            SELECT e.sequence,e.eventId FROM events e WHERE e.eventId=? AND {_IN_SCOPE}
            UNION
            SELECT e.sequence,e.eventId FROM live prior JOIN parents p ON p.sequence=prior.sequence
            JOIN events e ON e.eventId=p.parentId WHERE {_IN_SCOPE}),
            supported(sequence,eventId) AS (
            SELECT live.sequence,live.eventId FROM live WHERE NOT EXISTS(
            SELECT 1 FROM parents p WHERE p.sequence=live.sequence)
            UNION
            SELECT live.sequence,live.eventId FROM supported child JOIN parents p ON p.parentId=child.eventId
            JOIN live ON live.sequence=p.sequence)
            SELECT eventId FROM supported"""
        return [r[0] for r in conn.execute(query, (event_id, save_id, companion_id,
                                                    save_id, companion_id))]

    def withdrawn(self, save_id, event_id, *, companion_id=""):
        with self._db() as conn:
            found = conn.execute("SELECT 1 FROM events WHERE saveId=? AND eventId=? "
                                 "AND companionId IN ('',?)", (save_id, event_id, companion_id)).fetchone()
            return bool(found and not self._surviving_roots(conn, save_id, event_id, companion_id))

    def search(self, save_id, query="", *, companion_id="", branch_id="", include_history=False,
               game_date="", request_id="", goal_id="", action_id="", location="", source_ref="",
               season="", kind="", limit=12, offset=0, current_date=""):
        limit = max(1, min(int(limit), 100))
        offset = max(0, int(offset))
        criteria = [_VISIBLE]
        params = [save_id, companion_id]
        game_date = game_date.casefold()
        season = season.casefold()
        if game_date.count(":") == 1:
            season, game_date = game_date, ""
        with self._db() as conn:
            active = branch_id or self._active(conn, save_id)
            if not include_history:
                criteria.append("isCurrent")
            for column, value in (("gameDate", game_date), ("requestId", request_id),
                                  ("goalId", goal_id), ("actionId", action_id),
                                  ("location", location), ("sourceRef", source_ref), ("kind", kind)):
                if value:
                    criteria.append("e." + column + "=?")
                    params.append(value)
            if season:
                criteria.append("e.gameDate>=? AND e.gameDate<?")
                params.extend([season + ":", season + ";"])
            params = [active, active, active, *params]
            if query.strip():
                page = self._ranked_page(conn, save_id, active, query, current_date,
                                         criteria, params, limit + 1, offset)
            else:
                statement = f"SELECT e.*, {_CURRENT} AS isCurrent FROM events e WHERE " + " AND ".join(criteria)
                rows = conn.execute(statement + " ORDER BY e.sequence DESC LIMIT ? OFFSET ?",
                                    (*params, limit + 1, offset))
                page = [self._wire(row, active) for row in rows]
        return {"events": page[:limit], "nextOffset": offset + limit if len(page) > limit else None}

    def _ranked_page(self, conn, save_id, active, query, today, criteria, params, size, offset):
        # Store-wide document frequency is computed only over visible, matching postings.
        # Materialize IDs and ranking metadata; fetch potentially large receipts only for this page.
        words = sorted(query_terms(query, today))[:64]
        conn.create_function("matches_calendar", 2, calendar_matcher(query, today), deterministic=True)
        conn.create_function("idf", 2, lambda total, freq: math.log1p(total / freq), deterministic=True)
        ctes = []
        bindings = []
        candidate_join = ""
        score_join = ""
        score = "0.0"
        if words:
            marks = ",".join("?" for _ in words)
            ctes.append(f"hits AS MATERIALIZED (SELECT sequence,term FROM terms WHERE saveId=? AND term IN ({marks}))")
            bindings.extend([save_id, *words])
            candidate_join = "JOIN (SELECT DISTINCT sequence FROM hits) h ON h.sequence=e.sequence"
        candidates = (f"SELECT e.sequence,{_CURRENT} AS isCurrent,e.gameDate,"
                      "json_extract(e.details,'$.gameTime') AS gameTime,e.requestId,e.goalId,e.actionId,"
                      "e.eventId,e.kind IN ('agreement','preference') AS agreement, "
                      "e.kind IN ('player_chat','player_choice','player_edit') AS playerOrigin "
                      f"FROM events e {candidate_join} WHERE " + " AND ".join(criteria)
                      + " AND matches_calendar(e.gameDate,gameTime)")
        ctes.append("c AS MATERIALIZED (" + candidates + ")")
        bindings.extend(params)
        if words:
            ctes.extend([
                "visible AS MATERIALIZED (SELECT h.* FROM hits h JOIN c USING(sequence))",
                "weights AS (SELECT term,idf((SELECT COUNT(*) FROM c),COUNT(*)) AS weight "
                "FROM visible GROUP BY term)",
                "scores AS (SELECT v.sequence,SUM(w.weight) AS score FROM visible v "
                "JOIN weights w USING(term) GROUP BY v.sequence)"])
            score_join = " JOIN scores s ON s.sequence=c.sequence"
            score = "s.score"
        earliest, instruction = rank_intent(query)
        direction = "ASC" if earliest else "DESC"
        exact = " OR ".join(f"(c.{k}!='' AND instr(?,c.{k})>0)"
                            for k in ("requestId", "goalId", "actionId", "eventId"))
        statement = ("WITH " + ",".join(ctes) + " SELECT c.sequence,c.isCurrent FROM c" + score_join
                     + f" ORDER BY ({exact}) DESC,(? AND (c.agreement OR c.playerOrigin)) DESC,{score} DESC,c.agreement DESC,"
                     + f"COALESCE(archive_day(c.gameDate),-1) {direction},"
                     + f"COALESCE(CAST(c.gameTime AS INT),-1) {direction},c.sequence {direction} LIMIT ? OFFSET ?")
        identities = conn.execute(statement, (*bindings, query, query, query, query,
                                               int(instruction), size, offset)).fetchall()
        if not identities:
            return []
        marks = ",".join("?" for _ in identities)
        records = {r["sequence"]: r for r in conn.execute(
            f"SELECT * FROM events WHERE sequence IN ({marks})", [i["sequence"] for i in identities])}
        result = []
        for match in identities:
            row = self._wire(records[match["sequence"]], active)
            row["historical"] = not bool(match["isCurrent"])
            result.append(row)
        return result

    def diary(self, save_id, query="", **filters):
        page = self.search(save_id, query, **filters)
        date = filters.get("game_date", "")
        if date and date.count(":") == 2 and not query:
            scope = {key: filters[key] for key in ("companion_id", "branch_id", "include_history",
                                                    "offset", "limit") if key in filters}
            page["dailyGroups"] = self.daily_review(save_id, date, **scope)["groups"]
        return page


    def maintain(self, save_id, game_date, *, companion_id="", branch_id="", batch_size=32,
                 daily_limit=128, paused=False):
        """Commit the fixed slice, its diary references, cursor and daily charge atomically."""
        if not save_id or not game_date:
            raise ValueError("Maintenance requires an effective save and game date")
        with self._db(write=True) as conn:
            active = branch_id or self._active(conn, save_id)
            scope = (save_id, companion_id, active)
            budget_key = (save_id, companion_id, game_date)
            row = conn.execute("SELECT cursor,cutoff FROM progress WHERE saveId=? "
                               "AND companionId=? AND branchId=?", scope).fetchone()
            cursor, cutoff = tuple(row) if row else (0, 0)
            consumed = conn.execute("SELECT COALESCE(SUM(consumed),0) FROM daily WHERE saveId=? "
                                    "AND gameDate=?", (save_id, game_date)).fetchone()[0]
            available = min(max(0, int(batch_size)), 256, max(0, int(daily_limit) - consumed))
            status = {"processed": 0, "cursor": cursor, "cutoff": cutoff,
                      "consumedToday": consumed, "modelCalls": 0, "batchId": None}
            if paused or not available:
                return status
            where = (_VISIBLE + " AND " + _CURRENT
                     + " AND NOT EXISTS(SELECT 1 FROM diary_items i WHERE i.sequence=e.sequence)")
            if cursor >= cutoff:
                cutoff = conn.execute("SELECT COALESCE(MAX(sequence),0) FROM events "
                                      "WHERE saveId=?", (save_id,)).fetchone()[0]
            rows = conn.execute(f"SELECT e.sequence FROM events e WHERE {where} "
                                "AND e.sequence>? AND e.sequence<=? ORDER BY e.sequence LIMIT ?",
                                (save_id, companion_id, active, active, active,
                                 cursor, cutoff, available + 1)).fetchall()
            selected = rows[:available]
            next_cursor = selected[-1][0] if len(rows) > available else cutoff
            if selected:
                batch = conn.execute("INSERT INTO batches(saveId,companionId,branchId,gameDate,"
                                     "startSeq,endSeq,cutoff,eventCount,version) VALUES(?,?,?,?,?,?,?,?,1)",
                                     (*scope, game_date, selected[0][0], selected[-1][0],
                                      cutoff, len(selected))).lastrowid
                conn.executemany("INSERT OR IGNORE INTO diary_items VALUES(?,?)",
                                 ((r[0], batch) for r in selected))
                conn.executemany("INSERT INTO batch_sources VALUES(?,?)",
                                 ((batch, r[0]) for r in selected))
                consumed += len(selected)
                conn.execute("INSERT INTO daily VALUES(?,?,?,?) ON CONFLICT(saveId,companionId,gameDate) "
                             "DO UPDATE SET consumed=consumed+excluded.consumed",
                             (*budget_key, len(selected)))
                status.update(processed=len(selected), consumedToday=consumed, batchId=batch)
            if next_cursor != cursor:
                conn.execute("INSERT OR REPLACE INTO progress VALUES(?,?,?,?,?)",
                             (*scope, next_cursor, cutoff))
            status.update(cursor=next_cursor, cutoff=cutoff)
            return status

    def season_review(self, save_id, season, *, companion_id="", branch_id="", include_history=False,
                      limit=32, offset=0):
        """One bounded page of processed evidence. Seasonal pages never become new evidence."""
        season = season.casefold()
        if not season:
            raise ValueError("A year:season is required")
        limit = min(64, max(1, int(limit)))
        offset = max(0, int(offset))
        with self._db() as conn:
            active = branch_id or self._active(conn, save_id)
            criteria = [_VISIBLE, "e.gameDate>=?", "e.gameDate<?",
                        "EXISTS(SELECT 1 FROM diary_items i WHERE i.sequence=e.sequence)"]
            params = [save_id, companion_id, season + ":", season + ";"]
            if not include_history:
                criteria.append("isCurrent")
            rows = conn.execute(f"SELECT e.*, {_CURRENT} AS isCurrent FROM events e WHERE " + " AND ".join(criteria)
                                + " ORDER BY e.sequence DESC LIMIT ? OFFSET ?",
                                (active, active, active, *params, limit + 1, offset)).fetchall()
            records = [self._wire(r, active) for r in rows[:limit]]
        return {"season": season, "events": records, "groups": self._summaries(records),
                "nextOffset": offset + limit if len(rows) > limit else None, "modelCalls": 0}

    def daily_review(self, save_id, game_date, *, companion_id="", branch_id="",
                     include_history=False, limit=32, offset=0):
        """Group a single processed day; paging counts groups, not fragments of an activity."""
        limit = min(64, max(1, int(limit)))
        offset = max(0, int(offset))
        with self._db() as conn:
            active = branch_id or self._active(conn, save_id)
            rows = conn.execute(f"SELECT e.*, {_CURRENT} AS isCurrent FROM events e "
                                "JOIN diary_items i ON i.sequence=e.sequence "
                                f"WHERE {_VISIBLE} AND e.gameDate=? AND (? OR isCurrent) "
                                "ORDER BY e.sequence DESC",
                                (active, active, active, save_id, companion_id, game_date.casefold(),
                                 int(include_history)))
            groups = self._summaries(self._wire(row, active) for row in rows)
        return {"gameDate": game_date, "groups": groups[offset:offset + limit],
                "nextOffset": offset + limit if len(groups) > offset + limit else None,
                "modelCalls": 0}

    @staticmethod
    def _summaries(records):
        groups = {}
        for row in records:
            key = (row["branchId"], row["gameDate"], row["requestId"], row["goalId"],
                   row["location"], row["kind"], row["speaker"],
                   str(row["details"].get("operation") or ""))
            if key not in groups:
                groups[key] = dict(zip(("branchId", "gameDate", "requestId", "goalId",
                                        "location", "kind", "speaker", "operation"), key, strict=True),
                                   sourceEventIds=[], completedCount=None, unknownActions=[],
                                   actionCount=0, _actions={}, _excerpt=row["text"][:160])
            group = groups[key]
            group["sourceEventIds"].append(row["eventId"])
            if row["actionId"]:
                receipt = row["details"].get("receipt", row["details"])
                count = receipt.get("completedCount")
                if (receipt.get("terminalState") or receipt.get("status")) not in _TERMINAL:
                    count = None
                actions = group["_actions"]
                # Rows arrive newest-first. An unmeasured receipt cannot erase a measured one.
                measured = type(count) is int and count >= 0
                if row["actionId"] not in actions or actions[row["actionId"]] is None:
                    actions[row["actionId"]] = count if measured else None
        for group in groups.values():
            actions = group.pop("_actions")
            group["actionCount"] = len(actions)
            known = [v for v in actions.values() if v is not None]
            group["completedCount"] = sum(known) if known else None
            group["unknownActions"] = [key for key, count in actions.items() if count is None]
            excerpt = group.pop("_excerpt")
            if actions:
                label = group["operation"] or group["kind"]
                parts = [f"{label}，共 {len(actions)} 次动作"]
                if known:
                    parts.append(f"已确认完成 {sum(known)}")
                if group["unknownActions"]:
                    parts.append(f"{len(group['unknownActions'])} 次结果未知")
                group["summary"] = "，".join(parts)
            else:
                speaker = group["speaker"]
                group["summary"] = f"{speaker}：{excerpt}" if speaker else excerpt
            group["sourceCount"] = len(group["sourceEventIds"])
            group["sourceEventIds"] = group["sourceEventIds"][:32]
        return list(groups.values())

    def rebuild(self, save_id):
        """Restore derived tables, retaining the source ledger, independent batch log and withdrawals."""
        with self._db(write=True) as conn:
            derived = {"terms", "sources", "parents", "roots", "topics", "diary_items"}
            existing = {r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type='table'")}
            targets = [save_id]
            if derived - existing:
                for statement in _INDEX_SCHEMA.split(";"):
                    if statement.strip():
                        conn.execute(statement)
                targets = [r[0] for r in conn.execute("SELECT DISTINCT saveId FROM events")]
            count = 0
            for target in targets:
                for table in derived:
                    conn.execute(f"DELETE FROM {table} WHERE sequence IN "
                                 "(SELECT sequence FROM events WHERE saveId=?)", (target,))
                rows = conn.execute("SELECT * FROM events WHERE saveId=? ORDER BY sequence", (target,))
                for row in rows:
                    self._link_sources(conn, row)
                    self._index(conn, row)
                    count += 1
                conn.execute("INSERT INTO diary_items SELECT s.sequence,s.batchId FROM batch_sources s "
                             "JOIN batches b ON s.batchId=b.id WHERE b.saveId=?", (target,))
            return {"indexedEvents": count, "modelCalls": 0}

    def record_usage(self, save_id, game_date, *, category, provider, call_id, input_tokens=None,
                     output_tokens=None, cache_read=None, cache_write=None, duration_ms=None):
        if category not in {"online", "online_recall", "extraction", "deep_review"}:
            raise ValueError("Unknown usage category")
        if not provider or not call_id:
            raise ValueError("A provider and unique call identity are required")
        counters = (input_tokens, output_tokens, cache_read, cache_write, duration_ms)
        if any(x is not None and (type(x) is not int or x < 0) for x in counters):
            raise ValueError("Usage counters must be non-negative integers or unknown")
        with self._db(write=True) as conn:
            existing = conn.execute("SELECT * FROM usage WHERE saveId=? AND provider=? AND callId=?",
                                    (save_id, provider, call_id)).fetchone()
            if not existing:
                conn.execute("INSERT INTO usage VALUES(?,?,?,?,?,?,?,?,?,?,?)",
                             (save_id, provider, call_id, game_date, category, *counters,
                              int(input_tokens is not None and output_tokens is not None)))
                return True
            fields = ("inputTokens", "outputTokens", "cacheRead", "cacheWrite", "durationMs")
            # Provider responses report cumulative totals. Older partial snapshots can arrive last.
            merged = []
            for key, value in zip(fields, counters, strict=True):
                known = [n for n in (existing[key], value) if n is not None]
                merged.append(max(known) if known else None)
            if tuple(merged) != tuple(existing[key] for key in fields):
                conn.execute("UPDATE usage SET inputTokens=?,outputTokens=?,cacheRead=?,cacheWrite=?,"
                             "durationMs=?,metered=? WHERE saveId=? AND provider=? AND callId=?",
                             (*merged, int(merged[0] is not None and merged[1] is not None),
                              save_id, provider, call_id))
            return False

    def usage(self, save_id, *, game_date=""):
        with self._db() as conn:
            rows = conn.execute("SELECT category,COUNT(*) AS calls,SUM(inputTokens) AS inputTokens,"
                                "SUM(outputTokens) AS outputTokens,SUM(cacheRead) AS cacheRead,"
                                "SUM(cacheWrite) AS cacheWrite,SUM(durationMs) AS durationMs,"
                                "SUM(1-metered) AS unmeteredCalls FROM usage WHERE saveId=? "
                                "AND (?='' OR gameDate=?) GROUP BY category",
                                (save_id, game_date, game_date))
            return [dict(row) for row in rows]


    def backfill_reload(self, save_id, *, limit=32):
        """Import a bounded page of public, game-owned dialogue, resuming after interruption."""
        limit = min(128, max(1, int(limit)))
        data = self.path.parent
        name = hashlib.sha256(save_id.encode()).hexdigest().upper() + ".json"
        current = data / "conversations" / (name + ".history.json")
        if not current.is_file():
            current = data / "conversations" / name
        paths = [("live", current)]
        summary_file = data / "reload-context.json"
        if summary_file.is_file():
            summary = json.loads(summary_file.read_text(encoding="utf-8-sig")).get(save_id, {})
            archive = summary.get("fullConversationArchive")
            if archive:
                frozen = Path(archive).resolve()
                if not frozen.is_relative_to(data.resolve()):
                    raise ValueError("Historical conversation must belong to this installation")
                paths.append((str(frozen.relative_to(data.resolve())), frozen))
        examined = inserted = 0
        pending = False
        for label, path in paths:
            if not path.is_file():
                continue
            stat = path.stat()
            signature = f"{path.name}:{stat.st_size}:{stat.st_mtime_ns}"
            with self._db() as conn:
                state = conn.execute("SELECT * FROM backfill WHERE saveId=? AND archive=?",
                                     (save_id, label)).fetchone()
                active = self._active(conn, save_id)
            if state and state["signature"] == signature and state["cursor"] >= state["total"]:
                continue
            if examined >= limit:
                pending = True
                break
            doc = _native_history(path, signature)
            if doc.get("SaveId") != save_id or not isinstance(doc.get("Entries"), list):
                raise ValueError("Invalid native conversation archive or save identity")
            entries = doc["Entries"]
            cursor = state["cursor"] if state else 0
            if cursor and (cursor > len(entries) or entries[cursor - 1].get("Id") != state["anchor"]):
                cursor = 0
            baseline = min(state["baseline"], len(entries)) if state else len(entries)
            end = min(len(entries), cursor + limit - examined)
            examined += end - cursor
            rolled_back = []
            for index in range(cursor, end):
                item = entries[index]
                identity, words = item.get("Id"), item.get("Text")
                if not (isinstance(identity, str) and identity and isinstance(words, str) and words):
                    continue
                if item.get("RolledBack"):
                    rolled_back.append(identity)
                branch = (active if label == "live" and index >= baseline and not item.get("RolledBack")
                          else "legacy-unknown")
                notice = item.get("ReplyToDecisionId") or item.get("DecisionId")
                request_id = identity.rsplit(":", 1)[0] if identity.endswith((":player", ":companion")) else ""
                kind = ("player_choice" if item.get("ReplyToDecisionId") else "player_chat"
                        if item.get("IsPlayer") else "companion_chat")
                result = self.append(save_id, event_id=identity, game_date=item.get("GameDate") or "",
                                     branch_id=branch, kind=kind, text=words,
                                     speaker=item.get("Speaker") or ("player" if item.get("IsPlayer") else "companion"),
                                     request_id=request_id, source_ref="conversation:" + identity,
                                     details={"decisionId": notice} if notice else {})
                inserted += int(result["inserted"])
            anchor = entries[end - 1].get("Id") if end else ""
            with self._db(write=True) as conn:
                latest = conn.execute("SELECT * FROM backfill WHERE saveId=? AND archive=?",
                                      (save_id, label)).fetchone()
                if self._active(conn, save_id) == active and latest == state:
                    conn.executemany("INSERT OR IGNORE INTO rollback_events VALUES(?,?)",
                                     ((save_id, event) for event in rolled_back))
                    conn.execute("INSERT OR REPLACE INTO backfill VALUES(?,?,?,?,?,?,?)",
                                 (save_id, label, end, len(entries), signature, anchor or "", baseline))
            pending |= end < len(entries)
        return {"examined": examined, "inserted": inserted, "pending": pending}


    def growth(self, save_id, *, companion_id="", branch_id="", topic_id="", limit=12, offset=0):
        """Resolve explicitly associated experiences, dissent and player decisions by original sequence."""
        limit = max(1, min(50, int(limit)))
        offset = max(0, int(offset))
        with self._db() as conn:
            active = branch_id or self._active(conn, save_id)
            # Explicit player decisions survive a world rewind. The source authority is checked below.
            eligibility = (_IN_SCOPE + " AND (" + _CURRENT
                           + " OR e.kind IN ('invitation_allowed','invitation_cancelled',"
                             "'commitment_made','commitment_cancelled'))")
            query = (" FROM topics t JOIN events e ON e.sequence=t.sequence WHERE "
                     "t.saveId=? AND " + eligibility)
            args = [save_id, save_id, companion_id, active, active, active]
            if topic_id:
                query += " AND t.topicId=?"
                args.append(topic_id)
            topics = conn.execute("SELECT t.topicId" + query + " GROUP BY t.topicId "
                                  "ORDER BY MAX(e.sequence) DESC,t.topicId LIMIT ? OFFSET ?",
                                  (*args, limit + 1, offset)).fetchall()
            result = []
            for topic in topics[:limit]:
                annotations = conn.execute("SELECT e.kind,e.sequence,e.eventId" + query
                                          + " AND t.topicId=? ORDER BY e.sequence",
                                          (*args, topic[0]))
                support = {}
                counters = {}
                invitation = (-1, True)
                commitment = (-1, "none")
                sources = {}
                for annotation in annotations:
                    kind = annotation["kind"]
                    surviving = set(self._surviving_roots(conn, save_id, annotation["eventId"], companion_id))
                    originals = conn.execute(
                        f"SELECT e.*, {_CURRENT} AS isCurrent FROM roots r JOIN events e ON "
                        f"e.eventId=r.eventId WHERE r.sequence=? AND {_VISIBLE}",
                        (active, active, active, annotation["sequence"], save_id, companion_id))
                    for source in originals:
                        if source["eventId"] not in surviving:
                            continue
                        player = source["kind"] in _PLAYER_AUTHORITY
                        if not source["isCurrent"] and not player:
                            continue
                        identity = source["eventId"]
                        order = source["sequence"]
                        if kind in {"habit_support", "habit_counterexample"}:
                            if not source["isCurrent"]:
                                continue
                            # Two terminal updates of one native action count as one experience.
                            key = ("action", source["actionId"]) if source["actionId"] else ("event", identity)
                            group = support if kind == "habit_support" else counters
                            group[key] = (identity, source["gameDate"])
                        elif kind.startswith("invitation_") and player:
                            if order > invitation[0] or (order == invitation[0] and kind == "invitation_cancelled"):
                                invitation = (order, kind == "invitation_allowed")
                        elif kind.startswith("commitment_"):
                            receipt = json.loads(source["details"]).get("receipt") or {}
                            success = (source["kind"] == "action_receipt" and source["isCurrent"]
                                       and receipt.get("terminalState") == "succeeded")
                            if not player and not (kind == "commitment_fulfilled" and success):
                                continue
                            if order > commitment[0] or (order == commitment[0] and kind == "commitment_cancelled"):
                                commitment = (order, kind.removeprefix("commitment_"))
                        else:
                            continue
                        sources[identity] = order
                if not sources:
                    continue
                days = {date for _, date in support.values() if day_number(date) is not None}
                def recent(items, order=sources):
                    return sorted(items, key=order.__getitem__, reverse=True)[:24]
                result.append({"topicId": topic[0], "independentSupports": len(support),
                               "supportEventIds": recent([v[0] for v in support.values()]),
                               "counterEventIds": recent([v[0] for v in counters.values()]),
                               "habitCandidate": len(days) >= 2 and invitation[1],
                               "invitationAllowed": invitation[1], "commitmentState": commitment[1],
                               "sourceEventIds": recent(sources)})
        return {"topics": result, "nextOffset": offset + limit if len(topics) > limit else None}
