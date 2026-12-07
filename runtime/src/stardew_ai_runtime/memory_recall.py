"""Offline lexical ranking and Stardew's 28-day seasonal calendar."""
import math
import re
from collections import Counter

SEASONS = ("spring", "summer", "fall", "winter")
NUM = r"(?:[0-9]+|[零一二两三四五六七八九十]+)"
SEASON = rf"[春夏秋冬](?:天|季|末|初|中旬|(?=第?{NUM}[日天号]|$))"
DATE = re.compile(rf"(?:(?:第?({NUM})年|((?:今|去|前|明)年))\s*)?({SEASON})?\s*(?:第?({NUM})[日天号])?")
REL = re.compile(r"前天|昨天|昨日|今天|今日|明天|后天|(?:上上|上|本|这|下)(?:一?个|一)?季(?:节)?(?:末|初|中旬)?")
FILLER = re.compile(r"第一次|最早|最初|上一次|上次|最近一次|最近|最后一次|最新|还记得|记不记得|能不能|是什么|有什么|怎么说|那时候|的时候|关于|我们|之前|当时|后来|现在|请问|说过|记得|什么|一点|一下|在|从|把|是不是|有没有|发生|哪些|的|了|吗|呢|啊")


def number(token):
    if token.isdecimal():
        return int(token)
    token = token.replace("两", "二")
    if token.count("十") > 1:
        return -1
    if "十" in token:
        tens, units = token.split("十", 1)
        return (number(tens) if tens else 1) * 10 + (number(units) if units else 0)
    return "零一二三四五六七八九".index(token) if len(token) == 1 else -1


def day_number(value):
    match = re.fullmatch(r"(\d+):(spring|summer|fall|autumn|winter):(\d+)", str(value).lower())
    if not match:
        return None
    year, season, day = match.groups()
    if int(year) < 1 or not 1 <= int(day) <= 28:
        return None
    return ((int(year) - 1) * 4 + SEASONS.index(season.replace("autumn", "fall"))) * 28 + int(day) - 1


def _season_days(word):
    for suffix, days in (("初", range(0, 10)), ("中旬", range(10, 19)), ("末", range(19, 28))):
        if word.endswith(suffix):
            return days
    return None


def _calendar(query, today):
    """Return requested year, season, day (zero-based), and the remaining topic."""
    base = day_number(today)
    year = season = day = None
    encoded = re.search(r"[0-9]+:(?:spring|summer|fall|winter):[0-9]+", query, re.I)
    if encoded and (value := day_number(encoded[0])) is not None:
        return (value // 112, value // 28 % 4, value % 28), query[:encoded.start()] + " " + query[encoded.end():]

    relative = REL.search(query)
    if relative:
        word = relative[0]
        query = query[:relative.start()] + " " + query[relative.end():]
        if base is None:
            year = -1
        else:
            offsets = {"前天": -2, "昨天": -1, "昨日": -1, "今天": 0, "今日": 0, "明天": 1, "后天": 2}
            if word in offsets:
                year, within = divmod(base + offsets[word], 112)
                season, day = divmod(within, 28)
            else:
                shift = -2 if word.startswith("上上") else {"上": -1, "本": 0, "这": 0, "下": 1}[word[0]]
                year, season = divmod(base // 28 + shift, 4)
                day = _season_days(word)
    for match in DATE.finditer(query):
        y, relative_year, s, d = match.groups()
        if not any(match.groups()):
            continue
        if y:
            year = number(y) - 1
        if relative_year:
            year = -1 if base is None else base // 112 + {"今": 0, "去": -1, "前": -2, "明": 1}[relative_year[0]]
        if s:
            season = "春夏秋冬".index(s[0])
            day = _season_days(s)
        if d:
            day = number(d) - 1
        query = query.replace(match[0], " ", 1)
        break
    if year is None and season is None and day is None and re.search(r"那(?:一)?(?:天|季|年)", query):
        year = -1  # A mentioned day requires a demonstrable anchor.
    return (year, season, day), query


def _matches(parts, candidate):
    if all(item is None for item in parts):
        return True
    index = day_number(candidate)
    if index is None:
        return False
    return all(wanted is None or (actual in wanted if isinstance(wanted, range) else wanted == actual) for wanted, actual in
               zip(parts, (index // 112, index // 28 % 4, index % 28), strict=True))


def date_matches(query, candidate_date, game_date=""):
    return _matches(_calendar(query, game_date)[0], candidate_date)


PERIODS = {"凌晨": (0, 559), "清晨": (600, 859), "早上": (600, 1159), "上午": (600, 1159),
           "中午": (1100, 1359), "下午": (1200, 1759), "傍晚": (1700, 1959), "晚上": (1800, 2600)}
CLOCK = re.compile(rf"({'|'.join(PERIODS)})?\s*({NUM})(?:点|时|[:：])({NUM})?(半|分)?")
DAY_PERIOD = re.compile("|".join(PERIODS))


def _clock(topic):
    for match in CLOCK.finditer(topic):
        # 一点 also marks degree or quantity. Only an explicit time cue makes
        # the bare form a clock filter; a later unambiguous clock may still follow.
        end = match.end()
        if match[0].strip() == "一点":
            prefix, suffix = topic[:match.start()].rstrip(), topic[end:].lstrip()
            cue = (not prefix and not suffix or prefix.endswith(("在", "于", "从", "到"))
                   or suffix.startswith(("钟", "整", "半", "前", "后", "左右", "的时候")))
            if not cue:
                continue
        if topic[end:].startswith("钟"):
            end += 1
        period, hh, mm, unit = match.groups()
        hour = number(hh)
        if period in {"下午", "傍晚", "晚上", "中午"} and hour < 12:
            hour += 12
        minute = 30 if unit == "半" else number(mm) if mm else 0
        start = hour * 100 + minute
        return (start, start if mm or unit == "半" else start + 59), topic[:match.start()] + " " + topic[end:]
    match = DAY_PERIOD.search(topic)
    if match:
        return PERIODS[match[0]], topic[:match.start()] + " " + topic[match.end():]
    return None, topic


def calendar_matcher(query, game_date=""):
    """Compile one query's game-date and clock predicates for an indexed archive search."""
    parts, topic = _calendar(query, game_date)
    hours, _ = _clock(topic)

    def matches(candidate_date, candidate_time):
        if not _matches(parts, candidate_date):
            return False
        return hours is None or (str(candidate_time).isdigit() and
                                 hours[0] <= int(candidate_time) <= hours[1])

    return matches


# Shared vocabulary for common activities. Each internal term supplements literal words;
# dates, negation and unrelated activities remain distinct. No dossier-specific names are used.
_CONCEPTS = {
    "repair": ("修缮", "修理", "维修", "修补", "检修"),
    "gift": ("馈赠", "赠送", "送礼", "赠礼"),
    "storage": ("入库", "收纳", "存放", "储藏", "储存"),
    "purchase": ("采购", "买入", "购买", "购置"),
    "collect": ("拾取", "捡起", "捡拾", "拾起"),
    "travel": ("出行", "旅行", "出游"),
    "irrigate": ("灌溉", "浇水", "灌水"),
    "construct": ("建造", "营建", "修建", "建设"),
    "entrance": ("入口", "进口处", "进门处"),
    "evening_meal": ("晚饭", "晚餐", "夜饭"),
}
_CONCEPT_TERMS = {phrase: "@concept:" + name for name, phrases in _CONCEPTS.items() for phrase in phrases}
_CONCEPT_MATCH = re.compile("|".join(map(re.escape, sorted(_CONCEPT_TERMS, key=len, reverse=True))))


def index_terms(text):
    words = set(re.findall(r"[a-z0-9_]+", text.casefold()))
    words.update(_CONCEPT_TERMS[m[0]] for m in _CONCEPT_MATCH.finditer(text))
    for segment in re.findall(r"[\u3400-\u9fff]+", text):
        words.update(segment[i:i + 2] for i in range(max(1, len(segment) - 1)))
    return words


# Resolve a reference to an existing instruction through its stored type. A
# topical continuation must still match its subject; the word “约定” alone is
# not evidence that an unrelated rule applies.
_RULE_WORDS = ("约定", "约好", "说好", "讲好", "商量好", "商定", "谈妥", "老规矩")
_RULE_TERMS = frozenset().union(*(index_terms(phrase) for phrase in _RULE_WORDS))
_PRIOR_RULE = re.compile(
    r"^(?:那就|就|请|还是|仍然)?(?:按照?|依照?|照着?|遵照)"
    r"(?:我们|咱们|咱俩|双方)?(?:上次|之前|先前|以前|当初|原先|原来)?的?"
    rf"(?:{'|'.join(_RULE_WORDS)})(?:了|过)?的?")
_RULE_ONLY = re.compile(r"(?:来|办|做|执行|继续|安排)?(?:吧|就行|就好)?[。！？!?]*")


def _rule_topic(topic):
    topic = topic.strip()
    reference = _PRIOR_RULE.match(topic)
    if not reference:
        return topic, False
    subject = topic[reference.end():].strip(" ，,；;。")
    return subject, bool(_RULE_ONLY.fullmatch(subject))


def query_terms(query, game_date=""):
    _, topic = _calendar(query, game_date)
    _, topic = _clock(topic)
    topic, rule_only = _rule_topic(topic)
    # Diary events are prose. A bare reference can search the original wording,
    # while stored instructions below are selected by structured kind/intent.
    return _RULE_TERMS if rule_only else index_terms(FILLER.sub(" ", topic))


def rank_intent(query):
    earliest = any(word in query for word in ("第一次", "最早", "最初"))
    asks_instruction = any(word in query for word in ("约定", "要求", "偏好", "规矩", "说好", "以后"))
    return earliest, asks_instruction or bool(_PRIOR_RULE.match(query.strip()))


def _agreement(row):
    return (row.get("kind") == "agreement" or row.get("category") == "constraint"
            or row.get("intent") in {"standing", "agreement"})


def rank_records(rows, query, *, game_date=""):
    """Return matching rows across stores, with deterministic recency tie breaking."""
    parts, topic = _calendar(query, game_date)
    hours, topic = _clock(topic)
    topic, rule_only = _rule_topic(topic)
    terms = set() if rule_only else index_terms(FILLER.sub(" ", topic))
    earliest, asks_instruction = rank_intent(query)
    prepared = []
    frequencies = Counter()
    for row in rows:
        if rule_only and not _agreement(row):
            continue
        if not _matches(parts, row.get("gameDate")):
            continue
        if hours:
            time = row.get("gameTime") or (row.get("provenance") or {}).get("gameTime")
            if not str(time).isdigit() or not hours[0] <= int(time) <= hours[1]:
                continue
        if not terms:
            prepared.append((row, set()))
            continue
        fields = ("title", "text", "scope", "location", "speaker", "kind", "requestId", "goalId",
                  "actionId", "eventId", "id")
        content = " ".join(str(row.get(k) or "") for k in fields)
        tokens = index_terms(content)
        # Single-character topical queries match characters inside compound words.
        tokens.update(t for t in terms if len(t) == 1 and t in content)
        frequencies.update(tokens & terms)
        prepared.append((row, tokens))
    scored = []
    for index, (row, tokens) in enumerate(prepared):
        overlap = terms & tokens
        if terms and not overlap:
            continue
        score = sum(math.log1p(len(prepared) / frequencies[t]) for t in sorted(overlap))
        agreement = _agreement(row) or "preference" in (row.get("kind"), row.get("intent"))
        exact = any(str(row.get(key)) in query for key in ("requestId", "goalId", "actionId", "eventId", "id")
                    if row.get(key))
        day = day_number(row.get("gameDate"))
        time = row.get("gameTime") or (row.get("provenance") or {}).get("gameTime")
        chronology = (day if day is not None else -1, int(time) if str(time).isdigit() else -1, index)
        if earliest:
            chronology = tuple(-n for n in chronology)
        scored.append(((exact, asks_instruction and agreement, score, agreement, chronology), row))
    return [row for _, row in sorted(scored, key=lambda item: item[0], reverse=True)]
