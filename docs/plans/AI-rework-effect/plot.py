#!/usr/bin/env python3
"""一图一趟补给：把 `--check supplytrace` 收下来的路径画回它发生的那张地图上。

输入：`data/s<种子>/{map.json,traces.json}`（`Harness/SupplyTrace.cs` 写的）
输出：`img/*.png` 与 `index.html`

每张图里有：地形（草地 / 道路 / 建筑 / 树 / 岩石 / 基地）、三条兵线（点线）、城镇
（按归属着色）、双方指挥部，以及这一趟补给的行进轨迹 —— 蓝线是返程，橙点是开始服务的
位置，绿钩是补满完成，红叉是半路被击毁。标题与角标写明这趟的来由（血量与弹药读数）、
任务（front 车道 / raid 包抄）、双臂武器与结局。
"""

from __future__ import annotations

import gzip
import html
import json
import math
import os
from collections import defaultdict

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
from matplotlib.colors import ListedColormap
from matplotlib.lines import Line2D
import matplotlib.patheffects as patheffects

HERE = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.join(HERE, "data")
IMG = os.path.join(HERE, "img")

# 地形类别：与 `Core/Terrain.cs` 的 TILE_* 对齐，只留地图上读得出来的六类
CLASSES = {'.': 0, 'r': 1, 'b': 2, 't': 3, 'f': 4, '#': 5, 'B': 6, 'W': 7}
from matplotlib.colors import LinearSegmentedColormap

# 地形：底色是高度（低处偏绿，高处偏土黄），上面再盖建筑、岩石、基地与树冠
RELIEF = LinearSegmentedColormap.from_list(
    "mech_relief", ["#e9eedd", "#dfe3c8", "#d6d1b0", "#c9bb98", "#b3a487", "#9d907c"])
# 类别 -> (颜色, 透明度)
OVERLAY = {
    2: ("#4a4a4a", 0.90),   # 建筑
    5: ("#7d7268", 0.85),   # 岩石
    6: ("#3d4d63", 0.90),   # 基地
    7: ("#1f1f1f", 0.90),   # 实体墙
    3: ("#4f7a4a", 0.22),   # 树
    4: ("#3f6b3c", 0.32),   # 密林
    1: ("#c9a86e", 0.90),   # 道路
}
OWNER_COLORS = {0: "#c0392b", 1: "#2e6db4", -1: "#9a9a9a"}

# 阶段号与 `Systems/AI/Tasks/Tags.cs::TaskPhase` 对齐
PHASE_SELECT, PHASE_PLAN_RETURN, PHASE_RETURNING, PHASE_SERVICING = 6, 7, 8, 9


def read_json(path: str):
    if os.path.exists(path + ".gz"):
        with gzip.open(path + ".gz", "rt") as f:
            return json.load(f)
    with open(path) as f:
        return json.load(f)


def load_maps() -> dict[int, dict]:
    maps = {}
    for name in sorted(os.listdir(DATA)):
        seed = int(name.lstrip("s"))
        if os.path.exists(os.path.join(DATA, name, "map.json.gz")) or \
                os.path.exists(os.path.join(DATA, name, "map.json")):
            maps[seed] = read_json(os.path.join(DATA, name, "map.json"))
    return maps


def load_trips(maps: dict[int, dict]) -> list[dict]:
    trips = []
    for seed in maps:
        path = os.path.join(DATA, f"s{seed}", "traces.json")
        if not (os.path.exists(path) or os.path.exists(path + ".gz")):
            continue
        for t in read_json(path):
            t["seed"] = seed
            trips.append(t)
    return trips


def ground(m: dict) -> np.ndarray:
    rows = m["rows"]
    grid = np.zeros((m["d"], m["w"]), dtype=np.int16)
    for j, row in enumerate(rows):
        for i, ch in enumerate(row):
            grid[j, i] = CLASSES[ch]
    return grid


def relief(m: dict) -> np.ndarray:
    """高度，压平一点再画：单格的高度噪声比地形本身更像噪点。"""
    h = np.array(m["relief"], dtype=float).reshape(m["relief_d"], m["relief_w"])
    k = 5
    pad = np.pad(h, k // 2, mode="edge")
    acc = np.zeros_like(h)
    for dj in range(k):
        for di in range(k):
            acc += pad[dj:dj + h.shape[0], di:di + h.shape[1]]
    return acc / (k * k)


def draw_map(ax, m: dict, grid: np.ndarray) -> None:
    extent = (0, m["w"] * m["cell_m"], m["d"] * m["cell_m"], 0)
    h = relief(m)
    ax.imshow(h, cmap=RELIEF, extent=(0, m["relief_w"] * m["relief_m"],
                                      m["relief_d"] * m["relief_m"], 0),
              interpolation="bilinear", zorder=0, alpha=1.0)
    rgba = np.zeros((grid.shape[0], grid.shape[1], 4))
    for cls, (color, alpha) in OVERLAY.items():
        mask = grid == cls
        if not mask.any():
            continue
        rgba[mask, 0] = matplotlib.colors.to_rgb(color)[0]
        rgba[mask, 1] = matplotlib.colors.to_rgb(color)[1]
        rgba[mask, 2] = matplotlib.colors.to_rgb(color)[2]
        rgba[mask, 3] = alpha
    ax.imshow(rgba, extent=extent, interpolation="nearest", zorder=1)
    for lane in m["lanes"]:
        xs = lane[0::2]
        zs = lane[1::2]
        ax.plot(xs, zs, ls=(0, (1, 3)), lw=0.7, color="#7d6a50", alpha=0.75, zorder=2)
    for base in m["bases"]:
        ax.plot(base["x"], base["z"], marker="*", ms=13,
                color=OWNER_COLORS[base["faction"]], mec="white", mew=0.8, zorder=4)
    for town in m["towns"]:
        ax.plot(town["x"], town["z"], marker="s", ms=6,
                color=OWNER_COLORS.get(town["owner"], "#9a9a9a"), mec="white", mew=0.6, zorder=3)
        ax.annotate(town["name"], (town["x"], town["z"]), xytext=(6, -9),
                    textcoords="offset points", fontsize=6.0, color="#2b2b2b", zorder=5,
                    path_effects=[patheffects.withStroke(linewidth=2.2, foreground="white")])


def nearest_town(m: dict, at: list[float], reach: float = 500.0) -> dict | None:
    """补给点落在哪座城的服务环上：`AiSupply` 服务的是**镇心** 220 m 的圈，所以
    离该点最近的城就是那一趟真正的补给城镇（中途可能重选过，与锁定时的不同）。"""
    best, best_d = None, reach
    for town in m["towns"]:
        d = math.dist(at, (town["x"], town["z"]))
        if d < best_d:
            best, best_d = town, d
    return best


def fmt_reason(trip: dict) -> str:
    """这一趟为什么回去：血量与双臂弹药的读数，以及哪一条越过了阈值。"""
    parts = [p.strip() for p in trip["reason"].split(",") if p.strip()]
    arms_hp = [p for p in parts if "arm" in p and "ammo" not in p]
    low_ammo = [p for p in parts if "ammo" in p]
    hp = f"hull {trip['hp_frac'] * 100:.0f}%" + (f" · {' · '.join(arms_hp)}" if arms_hp else "")
    ammo = " · ".join(
        f"{'L' if i == 0 else 'R'} {name} {trip['mag'][i]}+{trip['ammo'][i]} "
        f"({trip['arm_frac'][i] * 100:.0f}%)"
        for i, name in enumerate(trip["arms"]) if name != "none")
    trigger = "ammunition below 20 %" if low_ammo else "damage below 60 %"
    return f"HP  {hp}\nAMMO  {ammo}\ntriggered by {trigger}"


def arms_line(trip: dict) -> str:
    out = []
    for i, name in enumerate(trip["arms"]):
        if name == "none":
            out.append("—")
            continue
        frac = trip["arm_frac"][i]
        out.append(f"{name} {trip['mag'][i]}+{trip['ammo'][i]} ({frac * 100:.0f}%)")
    return "L " + out[0] + "   R " + out[1]


def path_split(trip: dict) -> dict[int, list[tuple[float, float]]]:
    """把同一条轨迹按当时的阶段切开，好让颜色说出它在做什么。"""
    pts = trip["points"]
    phases = trip["phases"]
    out: dict[int, list[tuple[float, float]]] = defaultdict(list)
    for k, (p, ph) in enumerate(zip(pts, phases)):
        out[int(ph[0])].append((p[0], p[1]))
    return out


def render(trip: dict, m: dict, grid: np.ndarray, path: str) -> None:
    fig, ax = plt.subplots(figsize=(8.0, 8.0), dpi=100)
    fig.subplots_adjust(left=0.015, right=0.985, top=0.9, bottom=0.115)
    draw_map(ax, m, grid)

    pieces = path_split(trip)
    colors = {
        PHASE_SELECT: ("#8a8a8a", "looking for a depot"),
        PHASE_PLAN_RETURN: ("#8a8a8a", "planning"),
        PHASE_RETURNING: ("#1f6fd0", "driving back"),
        PHASE_SERVICING: ("#e07b00", "servicing (10 s)"),
    }
    for phase, color in colors.items():
        seg = pieces.get(phase)
        if not seg:
            continue
        xs = [p[0] for p in seg]
        zs = [p[1] for p in seg]
        ax.plot(xs, zs, lw=2.0, color=color[0], solid_capstyle="round", zorder=6,
                label=color[1])
    # a servicing hull does not move, so its "path" is one point: mark it
    served = pieces.get(PHASE_SERVICING)
    if served:
        ax.plot(served[0][0], served[0][1], marker="o", ms=9, color="#e07b00",
                mec="white", mew=1.2, zorder=9)

    start = trip["start"]
    ax.plot(start[0], start[1], marker="o", ms=9, color="#2e8b3d", mec="white", mew=1.2,
            zorder=9, label="latched here")
    depot = trip["depot"]
    ax.plot(depot[0], depot[1], marker="P", ms=10, color="#111111", mec="#ffd400", mew=1.3,
            zorder=9, label="depot (respawn_town A/B/C)")
    town = nearest_town(m, depot)
    if town is not None:
        ax.plot(town["x"], town["z"], marker="o", ms=24, mfc="none", mec="#111111",
                mew=1.0, zorder=8)
    depot_name = town["name"] if town is not None else "BASE"

    end = trip["points"][-1]
    died = trip["outcome"] == "died"
    if died:
        ax.plot(end[0], end[1], marker="X", ms=15, color="#c0392b", mec="white", mew=1.4,
                zorder=10, label="killed here")
    elif served:
        ax.annotate("✓", xy=served[0][:2], xytext=(15, 15), textcoords="offset points",
                    ha="center", va="center", fontsize=13, color="#2e8b3d", zorder=11,
                    bbox=dict(boxstyle="circle,pad=0.14", fc="white", ec="#2e8b3d", lw=1.1))
    else:
        ax.plot(end[0], end[1], marker="x", ms=11, color="#e07b00", mew=2.4, zorder=10,
                label="still driving when the battle ended")

    # the straight line it *would* have driven, for scale against the detours
    ax.plot([start[0], depot[0]], [start[1], depot[1]], lw=0.9, ls=":", color="#555555",
            alpha=0.65, zorder=5)

    at_wrench = died and trip["t_service"] >= 0
    outcome = ("KILLED AT THE WRENCH (+%.0f s)" % (trip["t_end"] - trip["t_service"])
               if at_wrench else
               {"completed": "COMPLETED", "died": "KILLED EN ROUTE",
                "running": "STILL DRIVING (battle ended)"}[trip["outcome"]])
    duration = trip["t_end"] - trip["t_start"]
    straight = math.dist(start, depot)
    hp_line, ammo_line, why = fmt_reason(trip).split("\n")
    ax.set_title(
        f"#{trip['id']}  seed {trip['seed']}  ·  {trip['mission']} mission  ·  {outcome}\n"
        f"{hp_line}     {ammo_line}",
        fontsize=9.3, loc="left", pad=9, linespacing=1.55)
    ax.text(0.015, 0.02,
            f"{why}\n"
            f"arms  {arms_line(trip)}\n"
            f"depot {depot_name}"
            + (f" (re-chosen from {trip['town_name']})" if trip["town_name"] != depot_name else "")
            + f"   latched t={trip['t_start']:.0f}s   "
            f"end t={trip['t_end']:.0f}s   {duration:.0f}s on the road\n"
            f"driven {path_len(trip):.0f} m   straight line {straight:.0f} m"
            + (f"   served from t={trip['t_service']:.0f}s" if trip["t_service"] >= 0 else ""),
            transform=ax.transAxes, fontsize=7.6, family="monospace", va="bottom",
            bbox=dict(boxstyle="round,pad=0.45", fc="white", ec="#bbbbbb", alpha=0.88))
    # 1 km scale bar
    x0 = m["w"] * m["cell_m"] * 0.035
    y0 = m["d"] * m["cell_m"] * 0.045
    ax.plot([x0, x0 + 1000], [y0, y0], lw=3, color="#1d1d1f", zorder=12,
            solid_capstyle="butt")
    ax.text(x0 + 500, y0 + 120, "1 km", ha="center", va="top", fontsize=7,
            color="#1d1d1f", zorder=12,
            path_effects=[patheffects.withStroke(linewidth=2.4, foreground="white")])
    ax.set_xlim(0, m["w"] * m["cell_m"])
    ax.set_ylim(m["d"] * m["cell_m"], 0)
    ax.set_aspect("equal")
    ax.set_xticks([])
    ax.set_yticks([])
    ax.legend(loc="upper right", fontsize=6.6, framealpha=0.9)
    # 8-bit palette keeps the file small: the picture is flat colours and lines
    fig.savefig(path, facecolor="white",
                pil_kwargs={"optimize": True, "compress_level": 9})
    plt.close(fig)


def path_len(trip: dict) -> float:
    pts = trip["points"]
    return sum(math.dist(pts[i][:2], pts[i + 1][:2]) for i in range(len(pts) - 1))


def pick(trips: list[dict]) -> list[dict]:
    """挑哪几趟画：每个 (任务, 结局) 组里先照顾没出现过的武器组合，再按"路程要有读头"
    补满名额。这样五种右臂武器 × 车道 / 包抄两个任务 × 成功 / 阵亡 / 未走完三种结局都被
    覆盖到，而不是让某一类占满整个图册。"""
    def score(t: dict) -> float:
        return path_len(t) + 40 * (t["t_service"] >= 0)

    groups = {
        ("front", "completed"): 6,
        ("front", "died"): 5,
        ("raid", "completed"): 5,
        ("raid", "died"): 4,
        ("front", "running"): 1,
        ("raid", "running"): 1,
    }
    chosen: list[dict] = []
    seen_arms: set[tuple[str, ...]] = set()
    for key, want in groups.items():
        pool = [t for t in trips if (t["mission"], t["outcome"]) == key
                and len(t["points"]) > 30 and t["t_end"] - t["t_start"] > 20]
        pool.sort(key=score, reverse=True)
        picked: list[dict] = []
        # first pass: weapons this group has not shown yet
        for t in pool:
            if len(picked) >= want:
                break
            arms = tuple(t["arms"])
            if arms in seen_arms:
                continue
            seen_arms.add(arms)
            picked.append(t)
        # second pass: fill the rest, however it reads
        for t in pool:
            if len(picked) >= want:
                break
            if t in picked:
                continue
            picked.append(t)
        chosen.extend(picked)
    return chosen


def summary_rows(trips: list[dict]) -> list[list[str]]:
    groups = defaultdict(list)
    for t in trips:
        groups[(t["mission"], t["outcome"])].append(t)

    def stat(key):
        rows = groups.get(key, [])
        if not rows:
            return "0", "—"
        durs = sorted(t["t_end"] - t["t_start"] for t in rows)
        med = durs[len(durs) // 2]
        dist = sorted(path_len(t) for t in rows)
        return str(len(rows)), f"{med:.0f} s / {dist[len(dist) // 2]:.0f} m"

    out = []
    for mission in ("front", "raid"):
        for outcome in ("completed", "died", "running"):
            n, med = stat((mission, outcome))
            out.append([mission, outcome, n, med])
    return out


def write_html(trips: list[dict], shown: list[dict]) -> None:
    rows = "\n".join(
        f"<tr><td>{m}</td><td class='{o}'>{o}</td><td>{n}</td><td>{med}</td></tr>"
        for m, o, n, med in summary_rows(trips))
    cards = []
    for t in shown:
        name = f"img/trip-s{t['seed']}-{t['id']:03d}.png"
        outcome = ("killed at the wrench"
                   if t["outcome"] == "died" and t["t_service"] >= 0 else
                   {"completed": "completed", "died": "killed en route",
                    "running": "still driving when the battle ended"}[t["outcome"]])
        cards.append(f"""
  <figure>
    <a href="{name}"><img src="{name}" alt="trip {t['id']}"></a>
    <figcaption>
      <b>#{t['id']} · seed {t['seed']} · {t['mission']} · {outcome}</b><br>
      <span class="arms">{html.escape(fmt_reason(t).split(chr(10))[0])}<br>
      {html.escape(fmt_reason(t).split(chr(10))[1])}</span><br>
      {html.escape(fmt_reason(t).split(chr(10))[2])} ·
      depot {t['town_name']} · {t['t_end'] - t['t_start']:.0f} s ·
      {path_len(t):.0f} m driven (straight {math.dist(t['start'], t['depot']):.0f} m)
    </figcaption>
  </figure>""")
    doc = f"""<!doctype html>
<html lang="zh-CN">
<meta charset="utf-8">
<title>AI 补给路径实测（1.49.0）</title>
<style>
  :root {{ color-scheme: light; }}
  body {{ font: 14px/1.55 -apple-system, "Segoe UI", "Noto Sans CJK SC", sans-serif;
         margin: 0 auto; max-width: 1180px; padding: 28px 20px 80px; color: #1d1d1f;
         background: #fafaf8; }}
  h1 {{ font-size: 24px; margin: 0 0 6px; }}
  h2 {{ font-size: 17px; margin: 34px 0 10px; padding-bottom: 5px;
        border-bottom: 1px solid #e2e0dc; }}
  p.lead {{ color: #55524d; margin: 0 0 18px; }}
  table {{ border-collapse: collapse; font-size: 13px; margin: 8px 0 18px; }}
  th, td {{ border: 1px solid #e2e0dc; padding: 4px 12px; text-align: left; }}
  th {{ background: #f1efe9; font-weight: 600; }}
  td.completed {{ color: #2e8b3d; }}
  td.died {{ color: #c0392b; }}
  td.running {{ color: #b8770a; }}
  .legend {{ display: flex; gap: 22px; flex-wrap: wrap; font-size: 13px; margin: 6px 0 4px; }}
  .legend span::before {{ content: ""; display: inline-block; width: 22px; height: 3px;
                          vertical-align: middle; margin-right: 7px; }}
  .k-return::before {{ background: #1f6fd0; }}
  .k-serve::before {{ background: #e07b00; }}
  .k-start::before {{ background: #2e8b3d; }}
  .k-died::before {{ background: #c0392b; }}
  .k-plan::before {{ background: #8a8a8a; }}
  .grid {{ display: grid; grid-template-columns: repeat(auto-fit, minmax(430px, 1fr));
           gap: 22px; margin-top: 12px; }}
  figure {{ margin: 0; background: white; border: 1px solid #e2e0dc; border-radius: 8px;
            padding: 10px; }}
  figure img {{ width: 100%; height: auto; display: block; border-radius: 4px; }}
  figcaption {{ font-size: 12px; color: #3d3a36; margin-top: 8px; }}
  .arms {{ font-family: ui-monospace, monospace; color: #55524d; }}
  ul {{ margin: 8px 0 18px 20px; }}
  code {{ font-family: ui-monospace, monospace; font-size: 12.5px; background: #f1efe9;
          padding: 1px 5px; border-radius: 3px; }}
</style>

<h1>AI 补给路径实测</h1>
<p class="lead">1.49.0 的机甲任务层：低弹或受损的机甲开回后方，站 10 s，补满再出来。
数据来自 <code>--check supplytrace</code> 在 6 个种子的真实战斗里记下的每一趟（15–18 分钟/局，
共 {len(trips)} 趟），下面挑出 {len(shown)} 趟，覆盖车道（front）与包抄（raid）、成功与阵亡、
五种右臂武器。</p>

<h2>怎么读一张图</h2>
<div class="legend">
  <span class="k-start">绿点：在这一刻锁定请求</span>
  <span class="k-plan">灰线：选点 / 规划</span>
  <span class="k-return">蓝线：返程（边走边打）</span>
  <span class="k-serve">橙点：开始服务（10 s，原地）</span>
  <span class="k-died">红叉：半路被击毁</span>
</div>
<ul>
  <li>点线是它<b>本来可以走</b>的直线（起点→补给点）；蓝线是它实际走的线，两者的差距就是
      绕路与地形。</li>
  <li>黑边黄心的大头针是补给点（<code>Waves.respawn_town</code> 的 A/B/C 结果，<code>BASE</code>
      表示选不出城镇、回指挥部）；城中心画一圈虚线的是目标那座城。</li>
  <li>绿钩表示补满离开；橙叉表示战斗结束时还在路上（不是失败，只是这一局没等它走完）。</li>
  <li>每图角标：这一趟的来由（HP 与双臂弹药读数）、两个臂的武器与当时的弹量、出发与结束时间、
      实际里程与直线距离。</li>
</ul>

<h2>六种子合计</h2>
<table>
  <tr><th>任务</th><th>结局</th><th>趟数</th><th>中位耗时 / 中位里程</th></tr>
  {rows}
</table>
<p class="lead">“被击毁”在高战损战斗里是补给的正常结局之一：回程是敌人最愿意打的一段路，
一台正在返程的机甲既不推进也不占领。<code>running</code> 是战斗结束那一刻还没走完的趟数，
中位里程短是因为它本来就走了一半。</p>

<h2>逐趟</h2>
<div class="grid">{''.join(cards)}
</div>

<h2>怎么复现</h2>
<ul>
  <li><code>MECH_SEED=11 MECH_TRACE_DIR=docs/plans/AI-rework-effect/data/s11 \\
      ./dotnet.sh run -- --check supplytrace --minutes 15</code></li>
  <li><code>python3 docs/plans/AI-rework-effect/plot.py</code>（本页与 <code>img/</code> 由它生成）</li>
</ul>
</html>
"""
    with open(os.path.join(HERE, "index.html"), "w") as f:
        f.write(doc)


def main() -> None:
    os.makedirs(IMG, exist_ok=True)
    maps = load_maps()
    trips = load_trips(maps)
    if not trips:
        raise SystemExit("no traces: run --check supplytrace first")
    grids = {seed: ground(m) for seed, m in maps.items()}
    shown = pick(trips)
    for t in shown:
        name = os.path.join(IMG, f"trip-s{t['seed']}-{t['id']:03d}.png")
        render(t, maps[t["seed"]], grids[t["seed"]], name)
        print("wrote", os.path.relpath(name, HERE))
    write_html(trips, shown)
    print(f"{len(trips)} trips collected, {len(shown)} rendered, index.html written")


if __name__ == "__main__":
    main()
