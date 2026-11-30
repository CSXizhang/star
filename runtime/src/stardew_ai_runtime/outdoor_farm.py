"""Read-only farm layout projection and deterministic, single-action construction batches."""

from collections import Counter
from typing import Literal

from pydantic import BaseModel, ConfigDict, Field, model_validator


class SpatialRegion(BaseModel):
    """Absolute tile rectangle."""

    model_config = ConfigDict(extra="forbid")
    x: int = Field(ge=0, strict=True)
    y: int = Field(ge=0, strict=True)
    width: int = Field(ge=1, strict=True)
    height: int = Field(ge=1, strict=True)


LEGEND = {
    ".": "open passable ground",
    "#": "blocked or other terrain",
    "~": "water",
    "P": "paving",
    "C": "crop",
    "d": "dead crop",
    "h": "tilled soil",
    "T": "mature tree",
    "t": "young tree or stump",
    "g": "grass",
    "D": "loose weed, twig or stone",
    "K": "large clump; inspect footprint and required tool",
    "B": "building",
    "A": "animal housing",
    "F": "fence or gate",
    "L": "light",
    "O": "placed equipment or furnishing",
    "o": "other object",
    "E": "entrance or approach",
}


def _open_rectangle(rows, left, top, right, bottom, origin):
    """Largest entirely open rectangle inside a sector, excluding holes and narrow links."""
    heights = [0] * (right - left)
    best_area, best = 0, None
    for y in range(top, bottom):
        stack = []
        for i in range(len(heights) + 1):
            height = 0
            if i < len(heights):
                height = heights[i] = heights[i] + 1 if rows[y][left + i] == "." else 0
            start = i
            while stack and stack[-1][1] > height:
                start, previous = stack.pop()
                area = (i - start) * previous
                if area > best_area:
                    best_area = area
                    best = dict(
                        x=origin["x"] + left + start,
                        y=origin["y"] + y + 1 - previous,
                        width=i - start,
                        height=previous,
                    )
            if height and (not stack or stack[-1][1] < height):
                stack.append((start, height))
    return best


def _paved_networks(ground, origin):
    paved = {
        (x, y) for y, row in enumerate(ground) for x, symbol in enumerate(row) if symbol == "P"
    }
    networks = []
    while paved:
        first = paved.pop()
        pending = [first]
        left = right = first[0]
        top = bottom = first[1]
        count = 0
        while pending:
            x, y = pending.pop()
            count += 1
            left, right, top, bottom = min(left, x), max(right, x), min(top, y), max(bottom, y)
            for neighbor in ((x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1)):
                if neighbor in paved:
                    paved.remove(neighbor)
                    pending.append(neighbor)
        networks.append(
            dict(
                tiles=count,
                x=origin["x"] + left,
                y=origin["y"] + top,
                width=right - left + 1,
                height=bottom - top + 1,
            )
        )
    networks.sort(key=lambda n: (-n["tiles"], n["y"], n["x"]))
    return {"count": len(networks), "largest": networks[:8]}


def summarize_layout(space, layers):
    ground, upper = layers["groundRows"], layers["objectRows"]
    width, height, origin = space["width"], space["height"], space["offset"]
    if (
        len(ground) != height
        or len(upper) != height
        or any(len(row) != width for row in (*ground, *upper))
    ):
        raise ValueError("Incomplete outdoor layers; reobserve the region")
    rows = [
        "".join(g if u == " " else u for g, u in zip(base, objects, strict=True))
        for base, objects in zip(ground, upper, strict=True)
    ]
    # Fixed spatial bins across identical captures, independent of occupant list order.
    step_x, step_y = (width + 3) // 4, (height + 3) // 4
    sectors = []
    total_built = 0
    for top in range(0, height, step_y):
        for left in range(0, width, step_x):
            right, bottom = min(width, left + step_x), min(height, top + step_y)
            counts = Counter(c for row in rows[top:bottom] for c in row[left:right])
            built = sum(
                ground[y][x] in "PCdh" or upper[y][x] in "FLO"
                for y in range(top, bottom)
                for x in range(left, right)
            )
            total_built += built
            sectors.append(
                {
                    "x": origin["x"] + left,
                    "y": origin["y"] + top,
                    "width": right - left,
                    "height": bottom - top,
                    "visibleTiles": counts,
                    "improvedTiles": built,
                    "largestOpenRectangle": _open_rectangle(rows, left, top, right, bottom, origin),
                }
            )
    return {
        "scope": "whole-farm"
        if width == space["mapWidth"] and height == space["mapHeight"]
        else "region",
        "offset": origin,
        "width": width,
        "height": height,
        "mapWidth": space["mapWidth"],
        "mapHeight": space["mapHeight"],
        "capturedRevision": space["capturedRevision"],
        "improvedTiles": total_built,
        "coverageBasis": "Distinct tiles with paving, tilled soil, crops, fence, lighting or placed equipment. Includes older work; aesthetic quality and project credit require separate evidence.",
        "largestOpenRectangle": _open_rectangle(rows, 0, 0, width, height, origin),
        "pavedNetworks": _paved_networks(ground, origin),
        "buildings": layers["buildings"],
        "warps": space["warps"],
        "placementGuaranteed": False,
        "sectors": sectors,
        "legend": LEGEND,
        "rows": rows,
    }


# A candidate still needs the native item, tool, soil and navigation checks.
GEOMETRY_GROUND = {
    "place_items": ".Pgh",
    "clear_debris": "D",
    "hoe_tiles": ".",
    "plant_seeds": "h",
    "cut_grass": "gd",
    "water_tiles": "Ch",
}


def review_region(before, after):
    if any(before[k] != after[k] for k in ("offset", "width", "height")):
        raise ValueError("After-work observation covers different bounds")
    changes = Counter(
        (a, b)
        for old, new in zip(before["rows"], after["rows"], strict=True)
        for a, b in zip(old, new, strict=True)
        if a != b
    )
    return {
        "bounds": {**after["offset"], "width": after["width"], "height": after["height"]},
        "capturedRevision": after["capturedRevision"],
        "improvedTilesBefore": before["improvedTiles"],
        "improvedTilesAfter": after["improvedTiles"],
        "changedVisibleTiles": sum(changes.values()),
        "visibleChanges": [{"from": a, "to": b, "tiles": n} for (a, b), n in changes.most_common()],
    }


class OutdoorGeometry(SpatialRegion):
    """Absolute Farm bounds. Border runs clockwise."""

    model_config = ConfigDict(extra="forbid")
    shape: Literal["fill", "border"] = "fill"
    spacing: int = Field(
        default=1,
        ge=1,
        le=65536,
        strict=True,
        description="Fill uses a square grid; border samples every Nth perimeter tile.",
    )
    exclude: list[SpatialRegion] = Field(
        default_factory=list,
        max_length=64,
        description="Reserved gates, corridors or preservation areas",
    )
    allow_on_paths: bool = Field(
        default=False,
        strict=True,
        description="Include existing paving for intentional native overlays",
    )
    offset: int = Field(default=0, ge=0, le=65535, strict=True)
    limit: int = Field(default=64, ge=1, le=64, strict=True)

    @property
    def bounds(self):
        return self.model_dump(include={"x", "y", "width", "height"})

    @model_validator(mode="after")
    def bounded(self):
        if (
            self.width * self.height > 65536
            or max(self.x + self.width, self.y + self.height) > 2**31 - 1
        ):
            raise ValueError("Geometry exceeds native map bounds")
        return self

    def points(self):
        w, h, spacing = self.width, self.height, self.spacing
        if self.shape == "fill" or min(w, h) == 1:
            for dy in range(0, h, spacing):
                for dx in range(0, w, spacing):
                    yield self.x + dx, self.y + dy
        else:
            edges = (
                [(x, 0) for x in range(w)]
                + [(w - 1, y) for y in range(1, h)]
                + [(x, h - 1) for x in reversed(range(w - 1))]
                + [(0, y) for y in reversed(range(1, h - 1))]
            )
            for dx, dy in edges[::spacing]:
                yield self.x + dx, self.y + dy

    def batch(self, overview, operation):
        if overview["offset"] != {"x": self.x, "y": self.y} or (
            overview["width"],
            overview["height"],
        ) != (self.width, self.height):
            raise ValueError("Geometry was not fully observed")
        points = [
            (x, y)
            for x, y in self.points()
            if not any(r.x <= x < r.x + r.width and r.y <= y < r.y + r.height for r in self.exclude)
        ]
        if self.offset >= len(points):
            raise ValueError("Geometry offset has no targets after exclusions")
        page = points[self.offset : self.offset + self.limit]
        targets, withheld = [], []
        eligible = 0
        for index, (x, y) in enumerate(points):
            symbol = overview["rows"][y - self.y][x - self.x]
            reason = None
            if symbol in "EAB~" or (symbol == "P" and not self.allow_on_paths):
                reason = LEGEND[symbol]
            elif symbol not in GEOMETRY_GROUND[operation]:
                reason = LEGEND[symbol]
            if reason is None:
                eligible += 1
            if not self.offset <= index < self.offset + len(page):
                continue
            if reason:
                withheld.append({"x": x, "y": y, "reason": reason})
            else:
                targets.append({"x": x, "y": y})
        end = self.offset + len(page)
        return targets, {
            "footprintTargets": len(points),
            "candidateTargets": eligible,
            "offset": self.offset,
            "pageSize": len(page),
            "submittedTiles": targets,
            "withheld": withheld,
            "unsubmittedCount": len(points) - end,
            "nextOffset": end if end < len(points) else None,
            "capturedRevision": overview["capturedRevision"],
        }
