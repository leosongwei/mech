# 复杂度审计草稿：全图与全单位扫描

> **状态**：调查草稿（`docs/draft/`）。本轮只做审计，模拟逻辑与版本号均未改动。
> **基线**：`main` @ `669b9bb`（1.55.3）。
> **读者**：后续实施清理的迭代。每条给出文件与行号、当前复杂度与调用频率、
> 建议的数据结构或算法、预期收益与风险。

## 1. 方法与规模基准

tick 顺序取自 `Core/World.cs:202-300`（`_build_pipeline`）。审计对象是每个 tick
进入 `world.systems` 的全部系统，以及它们调用的 `Core/`、`Ecs/` 辅助函数。

规模基准（战斗图）：

| 量 | 值 | 出处 |
| --- | --- | --- |
| 地图 | 1000 × 1000 格，每格 16 m，合 16 km 见方 | `Core/Terrain.cs:111-113` |
| 单位网格 `Grid` | 126 × 126 = 15 876 格，每格 128 m | `Core/Grid.cs:30-48` |
| 命中球粗格 `BlockIndex` | 124 × 124 = 15 376 块，每块 128 m | `Systems/Sweep.cs:114-129` |
| 数据链查询盒 | 半径 32 格 → 65 × 65 = 4 225 格，每观测者每 tick | `Systems/Datalink.cs:65-67` |
| 实体 id | 不复用，`e.alive.Length` 是整局高水位 | `Ecs/Ecs.cs:783-802` |

现有的空间结构（审计时的参照物）：

- `Core/Grid.cs`：单位 128 m 均匀网格。`build` 每 tick 在 `Core/World.cs:813`
  重建；查询接口 `cell_of`（`Grid.cs:150`）、`box_into`（`Grid.cs:174-201`）。
  使用者只有 `Suppress`（`Suppress.cs:232,257`）、`Datalink`（`:66`）、
  `Sight/Link.cs:44`、`Sight/Scan.cs:113` 与 `Raid` 的战略格 `GridNav`。
- `Core/SphereTable.cs`：本 tick 的全部命中球 + 128 m `BlockIndex`（CSR）；
  `World.sphere_table` 每 tick 构建一次并缓存（`Core/World.cs:697-705`）。
- `world.scan_fac` / `scan_etype` / `scan_lock`：本 tick 的“外面有谁”表，
  由 `Systems/Sight/Scan.cs:150-182` 重建，按 eid 索引。
- `world.threats`：本 tick 的制导弹药平铺数组，`ThreatTable.build`
  （`Systems/AI/Support/ThreatTable.cs:110-169`）。
- 复用缓冲的既有范式：`Systems.SweepScratch`（`world.sweep`）、
  `Systems.AI.SuppressScratch`（`world.suppress`）、`Scan._cand`、
  `Recon._cand`、`Acquire._cand`。

## 2. 结论摘要

按严重度排序。“频率”列中的“每 tick”指每个 30 Hz tick 一次。

| 编号 | 位置 | 形状 | 复杂度 | 频率 |
| --- | --- | --- | --- | --- |
| A1 | `Systems/Datalink.cs:46-115` | 每观测者 65×65 格盒 + 观测者 × 全部弹体 | O(O·r²) + O(O·R) | 每 tick |
| A2 | `Systems/AI/Intercept.cs:28-97` | 乘员 × 导弹，无空间裁剪 | O(C·M) | 每 tick |
| A3 | `Systems/FirstHit.cs:174-262` | 近炸弹 × 全部引信目标球 | O(R·(P+M)) | 每 tick |
| A4 | `Systems/Blasts.cs:100-155` | 每次爆炸 × 全部命中球 | O(B·S) | 每 tick（每次爆炸） |
| A5 | `Systems/Beams.cs:313-344` | 驾束 × 通道 × 全部可锁机体 | O(D·C·H) | 每 tick |
| A6 | `Systems/AI/Suppress.cs:155-209` | 乘员 × 照射器 × 全部可锁机体 | O(C·D·H) | 每 tick |
| A7 | `Systems/Sight/Link.cs:28-74` | 每乘员 4 km 盒 + 逐候选 LOS | O(C·r²) + O(C·k) | 每采集窗（0.45 s） |
| A8 | `Systems/Locking.cs:66-145,177-202` | 玩家 × 全部可锁机体，含 `Acos` | O(P·U) | 每 tick |
| A9 | `Systems/Smoke.cs:179-206` | 每次 LOS 都 `e.query("smoke")` 并扫全部烟团 | O(问询数 · 烟团数) | 每 LOS 调用 |
| A10 | `Systems/Sight/Scan.cs:150-182` | 清表按 `e.alive.Length` 高水位 | O(历史实体数) | 每 tick |
| A11 | `Systems/Spacing.cs:128-137` | 同侧巡飞弹两两配对 | O(K²) | 每 tick |
| A12 | `Systems/Targeting.cs:62-130` | 接触 × 空闲巡飞弹，内层 `View` 查找 | O(H·D) | 每 tick |
| A13 | `Net/Netcode.cs:651-697,603-605` | 每玩家全实体扫描 + 逐候选 LOS | O(P·(U+R+S)) | 每快照（15 Hz） |
| B1 | `Systems/AI/Sense.cs:52-150,179-249` | 每乘员每 tick 一次地形 LOS 行进 | O(C·LOS) | 每 tick |
| B2 | `Systems/AI/Support/Engage.cs:73-142` | 每乘员每臂球道积分求解 | O(乘员·臂·积分步) | 每 tick |
| B3 | `Systems/AI/Behaviors/AiDisperse.cs:30-55` | 每行 `new AiTaskColumns` + `g.has` | O(机甲 · 30 字段) | 每 tick |
| B4 | `Systems/AI/Support/ThreatTable.cs:38-42,110-169` | 每 tick 重建 + 线性 `index_of` | O(M) 建表, O(C·M) 查 | 每 tick |
| B5 | `Systems/AI/Nav/Paths.cs:94-97,133-211` | 按 eid 的 4 个字典 + 每 tick 键列表 | O(C) 次哈希 | 每 tick |
| B6 | `Systems/AI/Support/Policy.cs:46-83` | 每行重读 ECS，未用 `scan_fac` | O(C) 次 View 查找 | 每 tick |
| C1 | `Systems/Sweep.cs:114-292` | 每 tick 重建整张表与块索引 | O(N + 15 376) | 每 tick |
| C2 | `Core/Grid.cs:66-142` | 每 tick `HashSet`/`List`/`Group` 重建 | O(A·标签 + N) | 每 tick |
| C3 | `Ecs/Ecs.cs:810-913` | `query`/`count`/`groups` 每次调都分配 | O(A) + 堆对象 | 每 tick 数十次 |
| C4 | `Ecs/Ecs.cs:702-733` | 有死亡时扫全部 archetype 全部行 | O(实体总数) | 多数 tick |
| C5 | `Core/Terrain.cs:748-860` | `ground_hits_many` 12 个新数组 | O(弹道段数) | 每 tick |
| C6 | `Core/Terrain.cs:1066-1085,1106-1178` | 每段一次 `_spans` 迭代器分配 | O(弹道段数) | 每 tick |
| C7 | `Core/Terrain.cs:878-935` | 每次 LOS 一个 `sample` 闭包 | O(LOS 次数) | 每 LOS 调用 |
| C8 | `Systems/AI/Nav/NavMesh.cs:214-240` | 每次航路查询按区域大小开 3 个数组 | O(区域面片数) | 每次绕行/规划 |
| C9 | `Modes/Battle/Waves.cs:146-166` | `chain_of` 每次 3 个列表 + 排序 | O(城镇 log 城镇) | 每回程机体每 tick |
| C10 | `Core/World.cs:722-732` | 每个事件一个 `Dictionary` + `params` 数组 | O(事件数) | 每次 `emit` |
| C12 | 全系统 | 每系统每 tick `groups` + `new XColumns` | O(A·K) + 堆对象 | 每 tick 数十次 |
| D1 | `Systems/AI/Nav/AiPlan.cs:75-113` | 单 tick 内同步跑完 128 m A* | O(15 625·8) | 事件 |
| D2 | `Systems/AI/Nav/Paths.cs:379-398` | `while (!q.step(budget))` 同步到底 | O(budget) ≤ 40 000 | 事件 |
| D3 | `Systems/AI/Strategies/Raid.cs:255-263,340-415` | `FieldNav` 缓存只按 tick，跨 tick 即失效 | O(15 625·64) | 每次规划 |
| D4 | `Systems/AI/Strategies/Raid.cs:652-723,734-778` | 单 tick 同步 A* 与逐 16 m 直线化简 | O(15 625·8) | 事件 |
| D5 | `Systems/AI/Nav/Paths.cs:351-375` | 直线化简双层循环，每对一次 `NavWalk.clear` | O(L²·行进采样) | 每次交付绕行 |

## 3. A 组：每 tick 的全图/全单位扫描

### A1 `Datalink.run`：大盒网格查询与观测者 × 全部弹体

**位置**：`Systems/Datalink.cs:46-115`。

**循环形状**：

- `:51-52` 把 `ids` / `points` 重置为 `Array.Empty`，`:53-54` 对同一标签
  `e.query("datalink")` 调两次，`:55` 每 tick `new HashSet<int>(targets)`。
- `:58-79`：每个观测者（带 `datalink` 的机体，二十到四十台）做
  `grid.box_into(ci, cj, (int)(4000 * inv) + 1, ...)`，半径 32 格，
  **65 × 65 = 4 225 格**，`Grid.box_into` 先计数一遍再复制一遍
  （`Core/Grid.cs:181-192` 与 `:193-199`），然后对盒内每个候选调用
  `link.get`（字典）与 `visible() → Sight.clear`（含 A9 的烟团查询）。
- `:81-114`：每个观测者 × `world.projectiles()` 的全部弹体，内层三次
  `View` 查找（`:96-97`、`:105`），再按 `proj_kind` 过滤掉子弹。

**复杂度与频率**：每 tick `O(O·r² + O·R)`，其中 `r = 32`、`O` 为观测者数、
`R` 为弹体数。空图时 `r² = 4 225` 远大于 `grid.n`（约 200），格子循环的
绝大部分是空块。

**现有结构**：`grid` 已在用，但它是方格查询，没有圆形/距离预筛；
`world.scan_fac`（`Scan.cs:150-182`）已经能回答“这个 id 是不是可打的机体、
属于谁”，而 `:55` 的 `targetSet` 与 `:74-75` 的 `faction[target] == mine` 重复
做了这件事。

**建议**：

1. 用一个 `query_into` 加 `World` 侧复用缓冲取观测者列表，删掉第二次 `query`
   与 `HashSet`；目标合法性改读 `Scan.faction_of(world, target)`。
2. 给 `Grid` 增加圆形查询或在 `box_into` 内加阈值分支：当
   `(2r+1)² > grid.n` 时直接遍历 `grid.items` / `grid.pos` 的 `n` 条记录并以
   距离平方 + 锥角预筛。
3. 弹体扫描改为遍历制导弹药的 archetype（或每 tick 一份类似
   `Targeting._free` 的复用列表），不再过一遍全部子弹。
4. 把 `e.fv("vel")`、`e.uv("proj_kind")`、`e.fv("pos")` 提前绑定到循环外的局部变量。

**预期收益**：格子循环从 4 225 降到约 200；每 tick 的 2 个数组与 1 个
`HashSet` 分配归零；第二段从 `观测者 × 全部弹体` 降到 `观测者 × 制导弹药`。

**风险**：低。`visible()` 的锥角与 LOS 顺序、`link.write` 的写入语义保持不变。

### A2 `Intercept._threat`：乘员 × 导弹的完整嵌套

**位置**：`Systems/AI/Intercept.cs:28-97`；外层 `:31-34`，内层 `:62-97`。

**循环形状**：每个带 `alarm` 的乘员，遍历 `ThreatTable` 的全部 `mis.n` 条记录。
内层每对算两次 `MathF.Sqrt`（`:71` 接近速度、`:72` 雷达灵敏度），再判距离
（`:76`）与阵营（`:77`），后面还有第三次 `MathF.Sqrt`（`:82` CPA）与第四次（`:90`）。

**复杂度与频率**：每 tick `O(C·M)`，`C` 为乘员数、`M` 为本 tick 制导弹药数。
巡飞弹密集时是数千次迭代，每次 2–4 次开方。过滤成本低的判据排在开方之后。

**现有结构**：`world._sph.blocks`（`Core/SphereTable.cs:37-41`）与 `world.grid`
都在，但 `ThreatTable` 没有任何空间索引；`ThreatTable.build` 建的 `seat` 字典
（`:136-137`）建完即弃，`index_of`（`:38-42`）仍是线性扫描。

**建议**：

1. 把 `d2 > RANGE²` 与阵营判据提到 `:71` 之前，先做纯算术的早退。
2. 在 `build` 时预计算 `sqrt(rcs[k])` 与每乘员一次的 `sqrt(strength) / RADAR_V_REF`。
3. 给 `ThreatTable` 加一份与 `SphereTable.blocks` 同形的 128 m CSR 块索引
   （建表时用 `grid.cell_of` 填），查询时只走半径范围内的块。
4. `seat` 保留为 `int[]`（按 eid 索引，沿用 `Suppress.idx` 的做法），
   `index_of` 变成一次数组读。

**预期收益**：巡飞弹密集时配对数量降一到两个数量级；安静 tick 的开方次数减半。

**风险**：低。块半径按 `ceil(RANGE/128)+1` 取，几何过滤不改变判定。

### A3 `FirstHit.Fuse`：近炸弹 × 全部引信目标

**位置**：`Systems/FirstHit.cs:174-262`；`e.query("person")` 与
`world.interceptable()` 在 `:181-182`，`new HashSet<int>(people)` 在 `:187`，
`rows = new int[sph.n]` 在 `:191`，内层 `for (int j = 0; j < nrow; j++)` 在 `:221`。

**循环形状**：先分配集合并筛出全部引信目标（步兵 + 可拦弹），再对每个带近炸
引信的弹体（30 mm 炮的 `prox = 2.5`，即每一发子弹）遍历 `rows` 的全部行，
每行调 `Sweep.Closest`（`:226`）。

**复杂度与频率**：每 tick `O(R·(P+M))`，`R` 为本 tick 空中带 `prox` 的弹道段数。
没有粗筛，候选按阵营过滤。

**现有结构**：`SphereTable.blocks` 与 `Sweep.LegSpheres`（`Systems/Sweep.cs:301-347`）
就是 `FirstHit.Units`（`:118`）用的粗筛，这里没有用。

**建议**：每 tick 用戳记数组（`byte[] is_fuse_target` 或按 eid 的戳记表，仿
`world.scan_lock`）标出引信目标；对每段弹道调 `Sweep.LegSpheres`，只测落在
本段所经块内的球。`stamp`/`cand` 两个数组移入 `SweepScratch` 复用，去掉
`HashSet` 与 `rows`。

**预期收益**：`O(R × (P+M))` 降到 `O(R × k)`，`k` 为本段经过块内的球数；
每 tick 少两次分配。

**风险**：低。`Closest` 与“最近 gap”规则原样保留；相等时的平分规则需按
`Sweep.cs:340` 的说明保持行号升序。

### A4 `Blasts._burst`：每次爆炸全表扫命中球

**位置**：`Systems/Blasts.cs:100-155`；由 `run`（`:79-97`）每次爆炸调用。
`:120-122` 分配 4 个 `sph.n` 长数组，`:123-136` 遍历全部球，`:142-150` 用
捕获闭包 `Array.Sort(order, (x, y) => ...)` 排序。

**循环形状**：每次爆炸 × `sph.n` 行（全部机体模块球 + 全部导弹球），随后排序。

**复杂度与频率**：每次爆炸 `O(S log S)` 次比较（`S = sph.n`），每 tick 数次
爆炸。爆炸半径通常 5–15 m，却扫描全部命中球。

**现有结构**：`sph.blocks`（`SphereTable.cs:37-41`）从未被半径查询使用；
`SphereTable` 也**没有**“按圆/盒取球行”的接口——这是结构性缺口（见第 5 节）。

**建议**：新增 `SphereTable.query_disc(centre, radius, scratch)`，按爆炸
AABB 覆盖的块走 `blocks.start/items`，用戳记去重；`h_id`/`h_row`/`h_d`/`order`
改为复用 scratch；排序只在 `m > 1` 时做，用静态比较器结构体。

**预期收益**：`O(B·S)` 降到 `O(B·k)`，`k` 为半径内球数；每次爆炸 5 次分配
（含闭包）归零。

**风险**：低-中。排序的平局规则（单位 id、距离、表内行号，`:144-150`）必须
保持一致。

### A5 `Beams`：每通道 `body_hit` 扫全部可锁机体

**位置**：`Systems/Beams.cs:313-344`（`body_hit` 的 `for k < count` 在 `:328-334`），
调用点 `run` `:126-210`（`:130` 取 `hulls = e.query("lockable")`、`:198-199`
调用），以及每玩家 meta 帧调用的 `painting`（`:346-371`，`:350` 与 `:354`
各一次 `e.query`）。

**循环形状**：`run` 中每个照射器 × 4 个通道：`_in_window`（`:242-249`，内部
`:248` 的 `MathF.Acos`）被调两次（`:159`、`:161`），`Visibility.source`（`:160`）
与 `Sight.clear`（`:162`）各做一次 LOS，`body_hit`（`:198-199`）再遍历全部可锁
机体（每台 `hull_sphere` 两次 `View` 查找 + `_ray`）。`painting` 在
`Netcode.meta_payload` 中每玩家每 meta 帧调用。

**复杂度与频率**：每 tick `O(D·C·H)`，`H` 为可锁机体数；`painting` 每次调用
分配两个 `int[]`。

**现有结构**：`world.grid` / `sph.blocks` 可用于按射线 AABB 取候选；
`e.query` 有 `query_into`。

**建议**：

1. `_in_window` 与 LOS 各算一次并复用（`_in_window` 的 `Acos` 换成与预存
   `cos(cone)` 的 `dot` 比较）。
2. `body_hit` 的遮挡候选从网格块取：按射线 AABB 覆盖的格子，打包成（可复用的）
   机体子集再传入；或每 tick 建一份按 eid 的机体球表（与 `scan_fac` 同处构建）。
3. `painting` 的 `lockable` / `beam_tgt` 列表改为 `query_into` 复用缓冲。

**预期收益**：LOS 次数减半；遮挡测试从 `O(D·C·H)` 降到 `O(D·C·k)`。

**风险**：中。块边距需包含 `LASER_SPHERE` 加最大机体半径，否则会漏遮挡。

### A6 `Suppress.run` 第二段：乘员 × 照射器 × 全部可锁机体

**位置**：`Systems/AI/Suppress.cs:155-209`；外层 `:155-158`，照射器循环 `:172`，
`Beams.body_hit` 调用在 `:195-197`。

**循环形状**：每个带告警设备的乘员 × 每个照射器：`ray_sphere` 先粗判，
命中则进 `body_hit`（内部仍是全部 `lockable` 机体，`Beams.cs:328-334`），
随后 `Sight.clear`（`Suppress.cs:197`）。

**复杂度与频率**：每 tick `O(C·D·H)`。同一文件里的第 3、4 段（`:232`、`:257`）
已经用了 `grid.box_into`，这一段没有用。

**现有结构**：`world.grid`、`world._sph.blocks`；同一 tick `s.hulls`
已经是 `query` 的结果，但未按射线裁剪。

**建议**：在调 `body_hit` 之前先用网格把射线附近的机体取出来（按
`grid.cell_of(eye)` 沿射线走格，或按 `sph.blocks`），作为子集传给
`body_hit`；同一照射器的遮挡列表每 tick 只算一次，不按乘员重算。

**预期收益**：激光密集 tick 上消掉 `乘员 × 照射器 × 机体` 这一项。

**风险**：低-中。遮挡语义以 `Beams.body_hit` 为唯一权威，块边距与 A5 相同。

### A7 `Sight/Link.run`：每乘员 4 km 盒查询

**位置**：`Systems/Sight/Link.cs:28-74`；盒查询在 `:43-45`，
`range = MathF.Min(own.sight, Datalink.RANGE)`；内层 `:46-71` 逐候选
`Scan.faction_of`、`Datalink.remember`（字典）、`Datalink.known` 与
`Visibility.source → Sight.clear`（`:67`）。

**循环形状**：每乘员每个采集窗（由 `Sense` 的 `timer` 驱动，`r.timer > 0f`
时跳过，`:39`）。

**复杂度与频率**：每采集窗 `O(C·r² + C·k + LOS)`；`r` 最大 32（4 225 格），
与 A1 同量级。机甲视距为数公里，即几乎总是取到最大半径。

**现有结构**：本 tick 的 `world.links[faction]` 已是“本侧已知接触”的集合
（`Datalink.run` 在本 tick 更早执行）；`Scan.candidates` 的 `resolve_max`
（`Scan.cs:80-95`）已能把盒半径压到分辨率允许的范围。

**建议**：直接遍历本侧 `LinkTable` 的现有接触行（或 `Datalink.run` 每 tick
顺带产出的复用 id 列表），再做距离/白名单过滤；盒半径以 `resolve_max` 封顶。
对 `stale > CURRENT` 的行（按定义只来自数据链）跳过 LOS。

**预期收益**：每乘员每采集窗省下数千次空格子迭代与大部分 LOS。

**风险**：低-中。需保留“当前接触 / 记忆接触”的区分与 `Visibility.source`
的判定。

### A8 `Locking._candidate`：玩家锁定的线性扫描

**位置**：`Systems/Locking.cs`；`run` 的玩家循环起于 `:74`，
`world.lockable_units()` 在 `:72`，`_candidate` 在 `:177-202`（`:187` 遍历
全部可锁机体，`:197` 调 `Visibility.source`），`_angle_to` 的 `Acos` 在 `:261`。

**循环形状**：每玩家每 tick × 全部可锁机体，逐个算距离与 `Acos`，命中则 LOS。

**复杂度与频率**：每 tick `O(P·U)`，且每个更优候选触发一次
`Sight.clear`（其中含 A9 的烟团分配）。

**现有结构**：`Scan.candidates`（`Systems/Sight/Scan.cs:102-138`）是网格支撑的
同孔径查询，AI 与导引头都在用，玩家锁定路径没有用。

**建议**：改用 `Scan.candidates`（`fov = cone`、`reach = Defs.lock_range(wd)`、
`lockable = true`）配一个复用 `Cand[]`；角度比较用 `dot` 与
`cos(best_ang)`，不做 `Acos`。

**预期收益**：`O(P·U)` 降到 `O(P·k)`。

**风险**：低。`hold` / `pick` / `_hold` 的语义保持不变。

### A9 `Smoke.blocks`：每次 LOS 都查一次 ECS 并分配

**位置**：`Systems/Smoke.cs:179-206`（`:182` `e.query("smoke")`，`:186` 遍历）；
调用者是 `Sight.why`（`Systems/Sight.cs:34-43`），即所有 LOS 问询：`Seeker`
（`Seeker.cs:117`）、`Beams`（`Beams.cs:162,365`）、`Datalink`（`:75,109`）、
`Saclos`（`Flights/Saclos.cs:69`）、`Acquire`（`Acquire.cs:95`）、`Recon`
（`Recon.cs:122`）、`Locking`、`Sense`、`Suppress`、以及快照的线过滤（A13）。

**复杂度与频率**：每次 LOS 问询一个 `int[]` 分配 + 一次 archetype 扫描 +
对全部烟团的线性距离测试。每 tick 数百到数千次。

**现有结构**：`world.scan_*` 与 `world.suppress` 展示了按 tick 缓存 / 复用缓冲
的既有做法；烟团表没有缓存。

**建议**：在 `World` 上缓存本 tick 的烟团 id 列表与对应列缓冲（`Smoke.run`
在本 tick 的较早阶段更新，或按 `world.tick` 惰性构建），`Smoke.blocks` 只读这份
缓存；列表为空时直接返回，并先做一次整体 AABB 早退。

**预期收益**：消掉每 tick 最大的一项小对象分配来源，并让无烟 tick 的 LOS 不付
扫描成本。

**风险**：低。这是一份只读查询的缓存。

### A10 `Scan.read_tables`：按高水位清表

**位置**：`Systems/Sight/Scan.cs:150-182`；`:157` `int n = e.alive.Length`，
`:166-167` `Array.Fill(world.scan_fac, -1)` 与 `Array.Clear(world.scan_lock)`。

**复杂度与频率**：每 tick 一次 `O(历史实体总数)`，而非 `O(活机体数)`。
实体 id 整局不复用（`Ecs/Ecs.cs:783-802`），子弹、爆炸、烟罐都推高水位，
长时间对局后这张表远大于当前战场规模。

**建议**：改为戳记表（与 `Sweep._leg_spheres` 的 `stamp`/`tag` 同一范式），
或只清除本 tick 写入过的 id（`:168-181` 的分组遍历本来就知道这些行）。

**预期收益**：每 tick 的写字节数从“历史实体数”降到“活机体数”。

**风险**：低。

### A11 `Spacing._spread`：同侧巡飞弹两两配对

**位置**：`Systems/Spacing.cs:128-137`（双层 `for i` / `for j > i`，
`_separate` 在 `:133`）；`_gather` 在 `:105-123`（`:108` 调
`world.projectiles()`，每侧一次）。

**复杂度与频率**：每 tick 每侧 `O(K²)`，`K` 为该侧巡飞弹数量（约 16–64，
即 120–2 000 对）。`world.projectiles()` 每侧各调一次并分配数组。

**建议**：短期把 `world.projectiles()` 提到两侧之外只取一次，并用制导弹药
列而不是 `View` 读行；`K` 继续增长时用 2×`SPACE` 的临时分桶只比较邻格对。

**预期收益**：当前中等；`K` 增大后收益线性放大。

**风险**：低。分桶后只影响超出格距的配对。

### A12 `Targeting.run`：接触 × 空闲巡飞弹，内层做 `View` 查找

**位置**：`Systems/Targeting.cs:62-130`；`:65` `world.projectiles()`，
`:101-103` `foreach (int pid in _free)` 内 `e.fv("pos").get3(pid)`，
`:112-114` 排序，`_clean` 在 `:274-283`（每行 `RemoveAll(pid => ...)` 闭包）。

**复杂度与频率**：每 tick 每阵营 `O(H·D)`，内层每次 `View` 查找；
`_clean` 每行一个闭包分配。

**建议**：接触循环前把空闲巡飞弹的 `(pid, x, z)` 读进复用缓冲；`_clean` 改成
普通循环；`world.projectiles()` 按阵营各调一次改为一次制导弹药遍历。

**预期收益**：消掉内层 `View` 往返与每行闭包。

**风险**：低。纯重构。

### A13 快照：每玩家全实体扫描 + 每候选 LOS

**位置**：`Net/Netcode.cs:651-697`（`snapshot_bytes`）；`:654-656` 三份全量列表
（`world.all_units()`、`world.projectiles()`、`e.query("smoke_r")`）；
`:668` 每行调 `wire_carries`（`:603-605`）；后者对主机体的每个候选调
`Datalink.sees`（`Systems/Datalink.cs:173-182`）→ `visible` → `Sight.clear`
（含 A9 的分配与烟团扫描）+ `Terrain.los`。`:756` 再把用过的前缀整段复制一份。

**复杂度与频率**：每快照（15 Hz）每玩家 `O(U + R + S)`，外加未在数据链中、
位于 4 km / 100° 锥内的每个敌对机体的完整 LOS 行进（约 250 格 + 每 8 m 一次
高度采样）。

**现有结构**：`world.scan_fac`/`scan_lock` 可按 eid 直接查侧别；`Datalink` 侧
已有本 tick 的接触表。

**建议**：

1. 每 tick 每（玩家机体，目标）算一次 `wire_visible` 表（`sbyte[]`，按 eid，
   与 `scan_fac` 同处按 `scan_tick` 失效），快照只读它。
2. 已经通过 `shared` 送达的行直接跳过 `sees`。
3. 帧缓冲按实际使用长度复用（发送路径接受 `(buf, len)`），去掉 `buf[..off]` 的
   整段复制。

**预期收益**：消掉每帧绝大多数 LOS 问询与整帧复制。

**风险**：低。缓存按 tick 失效即可保持一致。

## 4. B 组：每实体每 tick 的重复工作

### B1 `Sense`：每乘员每 tick 一次地形 LOS

**位置**：`Systems/AI/Sense.cs:52-150`；`:85` 每条在场乘员对当前信念目标调
`_sees`（`:179-188`，内部 `Visibility.source` → `Sight.clear` → `Terrain.los`
→ `_march`，`Core/Terrain.cs:1206-1210`）；采集窗在 `:130` 调 `_acquire`
（`:202-249`），最多 `SIGHT_CASTS = 6` 次施法（`:42`、`:228-234`），`_worth`
（`:256-274`）另加一次。

**复杂度与频率**：每 tick `O(C)` 次 LOS 行进（视距可达 3.5 km，每次数百格），
外加每 0.45 s 的采集查询。

**现有结构**：采集查询已经走 `Scan.candidates`（网格 + `resolve_max`，
`Scan.cs:102-138`），这部分合理；瓶颈在持留目标的每 tick 复核。

**建议**：

1. A9 的烟团缓存直接减半每次 LOS 的成本。
2. 持留目标复核按 2–3 tick 节流（组件里存 `vis_tick`），目标/烟幕/地形变化
   仍立刻反映；`Crew.MEMORY` 的既有设计已容许这种延迟。

**预期收益**：乘员密集战斗里砍掉每 tick 最大的 AI CPU 项之一。

**风险**：中。会推迟“目标被遮挡”的判定 1–2 tick，节流步长需在实现时确认。

### B2 `Engage.ground_aim`：每乘员每臂每 tick 做球道积分求解

**位置**：`Systems/AI/Support/Engage.cs:73-142`（`:103-105` 三个小数组，
`:118` `FireControl.solve`，`:125` `_can_fire`）；`ShotOf` 在 `:211-238`；
求解器 `Core/FireControl.cs:112-172`（`OUTER = 4`、`INNER = 4`），
`Core/Ballistics.cs:30-131`（`flight_at` 以 1/30 s 步长积分到落点，
`zero_at` 与 `solve_elevation` 各调多次）；`:203` 的 `intercept_aim` 同理。

**循环形状**：每乘员每 tick 两条臂各解一次弹道，无论目标/视线是否移动。

**复杂度与频率**：每次 `solve` 最多 `4 × 4` 次 `zero_at`/`flight_at`；
子弹直射的 `flight_at` 是几十到一百步，火箭类走无闭式的 `solve_elevation`
（`:87-131`，7 次 `flight_at`）。`20 乘员 × 2 臂` 每 tick 上千次欧拉步。

**现有结构**：`CrewColumns` 已绑定武器与弹药列，`_can_fire` 却仍按名字取
`e.iv("mag")`/`e.fv("cool")`/`e.fv("reload_t")`（`:148-158`）。

**建议**：

1. 解开算缓存：每乘员每臂保留上一次 `Solution`，只有目标信念、视线、归零
   变化超过阈值（或每 4 tick）才重算。
2. 求解用的粗步长（如 1/10 s）与最终飞行步长分开；`saclos`/`top` 直接早退。
3. `_can_fire` 改读 `CrewColumns` 已绑定的列，把三个数组换成标量或位掩码。

**预期收益**：AI tick 上最大的一项 CPU 会明显下降。

**风险**：中。解必须与客户端 `frontend/src/fcs.js` 一致，需跑 `--check fcs`
与 `tests/cases/fcs.json`。

### B3 `AiDisperse`：每行重新绑定 30 列

**位置**：`Systems/AI/Behaviors/AiDisperse.cs:30-55`；`:39-41` 在行循环内
`g.has("ai_task_kind")` 与 `new AiTaskColumns(g)`。

**复杂度与频率**：每台带巡飞臂的机甲每 tick 一个对象分配加约 30 次字典查找。

**建议**：把绑定提到行循环之外（`bool has_task = g.has(...)` 与一次
`AiTaskColumns`），或把所需列并入该 pass 的 archetype schema（`AiMove` 的写法）。

**预期收益**：每 tick 消掉 O(机甲数) 个对象与 O(机甲数 × 30) 次哈希。

**风险**：极低。

### B4 `ThreatTable.build` 与 `index_of`

**位置**：`Systems/AI/Support/ThreatTable.cs:110-169`（8 个 `List` + 8 次
`ToArray` + `new Dictionary<int,int>` `:136-137` + 3 个 `new float[n]`）；
`index_of` 在 `:38-42`（线性扫描），调用点 `Engage.cs:182`（每个被覆盖乘员每 tick）。

**复杂度与频率**：建表每 tick 约 20 次分配；`index_of` 是 `O(C·M)` 次比较。

**建议**：`World` 持有可复用的 `ThreatTable` 实例与预增长数组；`seat` 改为
`int[]`（按 eid），`index_of` 变成一次数组读；顺带按 A2 加块索引与
`sqrt(rcs)` 预计算。

**预期收益**：`Threats.run` 稳态零分配，`index_of` O(1)。

**风险**：低。

### B5 `Paths._watch`：按 eid 的四个字典

**位置**：`Systems/AI/Nav/Paths.cs:94-97`（`_stuck`、`_clock`、`_goal_mem`、
`_retry`）；`_age` 在 `:133-148`，每 tick `new List<int>(_retry.Keys)`（`:136`）；
`_watch` 在 `:155-211`，每乘员每 tick 4–8 次哈希操作。

**复杂度与频率**：每 tick `O(C)` 次哈希与一次按重试数量的列表分配。

**现有结构**：ECS 的列模式（`Ecs/Columns.cs`）已用于乘员状态；
`AiTaskRaid` 的 `raid_stuck` 就是放在组件里的同用途字段（`AiTaskRaid.cs`）。

**建议**：把这四个量做成乘员组件列并由该系统的 schema 绑定（`Paths.reset()`
改为清列），或退一步用按 eid 的数组 + `int[]` 索引，`_age` 用复用列表。

**预期收益**：每 tick 约一两千次哈希与一次列表分配归零。

**风险**：低（需登记组件并处理 `World.reset_match` 的清理）。

### B6 `Policy.sense`：绕过本 tick 的扫描表

**位置**：`Systems/AI/Support/Policy.cs:46-83`；`:73`
`world.ecs.is_alive(tid) || world.ecs.uv("faction")[tid]` 的重复查找。

**复杂度与频率**：每乘员每 tick 2–3 次 `View` 字典查找，涵盖大部分乘员
（步兵约 150）。

**现有结构**：`Scan.faction_of(world, tid)`（`Systems/Sight/Scan.cs:144-148`）
读 `world.scan_fac[tid]`，答案与这里的判定一致。

**建议**：改用 `Scan.faction_of`；`e.uv("etype")` 提前到 `run` 顶部绑定一次。

**预期收益**：每 tick 数百次 `View` 查找归零。

**风险**：极低。

## 5. C 组：每 tick 的全表构建与分配

### C1 `Sweep.sphere_table` 与 `_block_index`

**位置**：`Systems/Sweep.cs:114-292`；`:120` `new SphereTable()`，`:149-161`
七个按 `n` 定长的数组，`:165-201` 逐机体逐球（`:197` 的
`e.uv("faction")` 在球循环内而不是机体循环外），`:203-231` 逐导弹，
`:229` 调 `_block_index`，`:244-282` 每 tick `new BlockIndex()`、
`new int[nb+1]` 与 `new int[nb]`（`nb = 15 376`，各 61 KB），并两遍遍历全部块。

**复杂度与频率**：每 tick 约十余个数组、130 KB 左右、两次 15 376 长度的循环，
空图也会分配对象。

**建议**：把 `SphereTable` 与 `BlockIndex` 作为 `World` 的持久 scratch
（只在需要时增长），`Array.Clear` 就地清表；`uv("faction")` 提到球循环外；
`n == 0` 时只清 touched 前缀。

**预期收益**：消掉每 tick 最大的一批分配（约 4.5 MB/s 的 gen0 churn）。

**风险**：低。表在本 tick 内只写一次、之后只读。

### C2 `Grid.build` 每 tick 重新匹配 archetype

**位置**：`Core/Grid.cs:66-142`；`:68-72` `new List<Group>()`、
`new HashSet<Archetype>()`，并对每个标签调 `ecs.groups(tag, "pos")`
（`params` 每次分配一个 `string[]`）；`:106` 附近 `Array.Clear(_count)`
覆盖全部 15 876 格。

**建议**：标签 → archetype 集合按 `(tags, ecs._gen)` 缓存（archetype 只增
不消失）；`groups_into` 复用 `List<Group>` 与 `Group` 对象；`_count` 只清
本 tick 触碰过的格（维护一个 touched 列表）。

**预期收益**：每 tick 25–40 个小对象与约 240 次哈希消失。

**风险**：低。

### C3 `ECS.query` / `count` / `groups` 的分配

**位置**：`Ecs/Ecs.cs:810-840`（`query` 每次 `new int[total]`）、`:875`
（`count` = `query(names).Length`，只为长度分配整份 id 数组）、`:907-913`
（`groups` 每次 `new List<Group>()` 且每个匹配 archetype 一个 `new Group(a)`）。

**复杂度与频率**：每 tick 数十次调用（`Sweep.cs:117-118`、`FirstHit.cs:181-182`、
`Datalink.cs:81`、`Spacing.cs:108`、`Targeting.cs:65`、`Locking.cs:72`、
`Beams.cs:130,350,354`、`Smoke.cs:182`、`Blasts.cs:85`、`Weapons.cs:83` 等），
`groups` 另有约 77 个调用点主要在 `Systems/`。

**建议**：

1. `count` 直接累加 `a.n`。
2. `World` 侧为高频查询准备复用缓冲并走既有的 `query_into`。
3. `groups` 增加 `groups_into(string[] names, List<Group> dst)` 或按名字集
   缓存匹配的 archetype 列表（`ecs._gen` 变化时失效）。

**预期收益**：每 tick 约 8–10 个数组分配与数十次 archetype 扫描消失。

**风险**：低。`groups` 只读，缓存失效点与 `View.Refresh` 的 `_gen` 一致。

### C4 `ECS.commit` 有死亡时扫全部 archetype 全部行

**位置**：`Ecs/Ecs.cs:702-733`（`:707` `if (_marked > 0)`，随后对每个
archetype 走完 `0..n`）。`mark_deleted`（`:676-684`）只自增计数。

**复杂度与频率**：只要有任一行被标记删除，本 tick 就 `O(实体总数)`；
战斗里几乎每个 tick 都有子弹/导弹死亡。

**建议**：`mark_deleted` 时把 id 记入一个可复用的 `List<int>`（仍保留标志列
作为真值），`commit` 直接按 id 走 `_arch`/`_row` 做 `swap_remove` 并修正
被移动行的 `_row`。

**预期收益**：每 tick 从 400–800 行降到死亡数（几十行）。

**风险**：低。需保持“同一 id 只标一次”的幂等判断与 `swap_remove` 的行修正。

### C5 `Terrain.ground_hits_many` 每次调用 12 个新数组

**位置**：`Core/Terrain.cs:748-860`（`:759-760`、`:771`、`:784`、`:795-800`、
`:819`、`:830` 等），每 tick 由 `FirstHit.Ground.run` 调一次。

**建议**：把临时数组移到 `SweepScratch` 或 `Terrain` 侧的可增长 scratch。

**预期收益**：每 tick 约 15 个分配、数十 KB 消失。

**风险**：低。

### C6 `Terrain.structure_hit` / `trunk_hit` 的迭代器

**位置**：`Core/Terrain.cs:1066-1085`（`:1071` `foreach (... in _spans(...))`）
与 `:1106-1178`（`:1112` 同），`_spans` 在 `:661-688` 是 `IEnumerable`。
每 tick 对每条弹道段（`FirstHit.cs:70-81`）调一次，约 100–400 次。
同一文件 `_march`（`:878`）已注释说明为同一原因内联了这段走格。

**建议**：与 `_march` 相同，把 DDA 走格内联进这两个函数。

**预期收益**：每 tick 消掉每段一个堆对象。

**风险**：低。算法逐行照搬。

### C7 `Terrain._march` 的局部函数闭包

**位置**：`Core/Terrain.cs:878-935`，局部函数 `sample` 在 `:901`，捕获十余个
局部变量，每次 `_march`（即每次 `los`）分配一个显示类。

**频率**：每次 LOS：AI `Sense`、`Datalink`、快照线过滤、`Beams`、
导引头都会走到。

**建议**：把捕获状态提成私有结构体/scratch 字段，或改成静态辅助函数带 `ref`。

**预期收益**：每次 LOS 一个分配消失。

**风险**：低。算术不变。

### C8 `NavQuery` 的区域数组

**位置**：`Systems/AI/Nav/NavMesh.cs:214-240`（`:238-240` `new float[n]`、
`new int[n]`、`new byte[n]`，`n = region.count`，约三万面片）；
`NavQuery` 在 `Paths._ask`（`Systems/AI/Nav/Paths.cs:230`）与 `Paths.plan`
（`:390`）每次请求新建。

**复杂度与频率**：每次绕行请求约 300 KB 分配；按源码注释约每秒十余次。

**建议**：按区域（或全局）池化这三个数组，用戳记代替清零；
`Paths._ask` 已经以 `budget` 切片，同时活跃的查询只有少数几个。

**预期收益**：消掉约 300 KB/次的 churn 与随之而来的 GC 停顿。

**风险**：低。复用加戳记即可。

### C9 `Waves.chain_of` 每回程机体每 tick 三次列表分配与排序

**位置**：`Modes/Battle/Waves.cs:146-166`（`_chain` 建 `List<Town>`、
`OrderBy(...).ToList()`、第二个 `List<Town>`）；调用点
`Systems/AI/Supply/AiSupply.cs:134-141`（`valid` 的 `:140`
`chain_of(...).Contains(t)`，由 `:121` 每台回程机体每 tick 调用）。

**建议**：加一个无分配的 `Waves.chain_contains(world, faction, town)` 谓词
（一次扫 `world.towns`），或在 `World` 上按归属代次缓存每阵营每车道链。

**预期收益**：每 tick 每台回程机体省 3 次分配 + 一次排序。

**风险**：低。

### C10 `World.emit` 每事件一个字典

**位置**：`Core/World.cs:722-732`；调用点包括 `Impact.cs:101`（每发爆炸）、
`Mortality.cs:76,151,153`、`Seeker.cs:147`（被遮挡时每 tick 一次）、
`Weapons.cs:393`（每发）、`Acquire.cs:74`、`KillFeed.cs:72`。

**建议**：事件改成结构体行（`fx_bytes` 已有同类思路），或环形缓冲；在无订阅者
时不构造负载。`Seeker.cs:147` 另可只在“锁由有到无”的跳变边沿上报。

**预期收益**：消掉每次事件 2 个对象；被遮挡的导引头每 tick 一次上报归零。

**风险**：低（负载键保持不变）。

### C11 `spawn_round` 与 `ECS.create` 的每发分配

**位置**：`Core/World.cs:486-580`（`:495` 每次 `new List<string>` 组组件名，
`:512-515` 多次 `comps.Contains`）；`Ecs/Ecs.cs:600-649`（`Key(comps)` 分配并
排序 `string[]`、`ArrayKey.GetHashCode` 逐名哈希、`init` lambda 捕获生成闭包）。

**复杂度与频率**：每发一发弹一次；30 mm / 12.7 mm 可达每秒数百发。

**建议**：按（武器 / 种类）预计算组件集合与 archetype，用
`create(arch, ...)` 直写列；避免捕获式 lambda（小结构体 + 静态委托）。

**预期收益**：每发 4–6 个对象消失。

**风险**：低-中。archetype 仍需惰性登记。

### C12 每系统每 tick 的 `groups` + `new XColumns`

**位置**：`Ecs/Ecs.cs:907-913` 与 `Ecs/Columns.cs:25-47`（每个
`XColumns` 构造函数做一次 `HashSet<Type>` 检查与十余到三十余次 `g.f/i/u8`
字典查找，例如 `Crew.cs:77-104` 绑 30 个字段，`Tasks/Tags.cs:106-127` 绑 28 个）。
`Systems/` 下约 77 个 `groups` 调用点。

**频率**：每 tick 约 60–100 次绑定，合计每 tick 一两百个对象与一两千次字符串
字典查找。

**建议**：按 `(archetype, schema)` 缓存已绑定的列对象（`_gen` 变化时失效），
或先做最小版本：`groups_into` 复用 `Group` 对象。`XColumns` 只持缓冲引用，
缓存是安全的。

**预期收益**：所有 pass 的固定开销下降；为后续每条 A/B 组优化铺路。

**风险**：低-中。缓存失效必须挂在 archetype 创建/扩容上，`ecs.validate()`
会捕获陈旧缓冲。

## 6. D 组：单 tick 内同步完成的整图规划（帧尖峰）

### D1 `AiPlan.plan_town` / `plan_return`

**位置**：`Systems/AI/Nav/AiPlan.cs:75-113`；`RETURN_BUDGET = 120000` 在 `:27`，
`:113` 把预算传给 `Paths.plan`。由任务开始、卡住重规划
（`Tasks/AiTaskRaid.cs:85-108`，`STUCK_SKIP = 2 s`）与补给回程触发。

**复杂度**：单 tick 内完成 128 m 加权 A*（15 625 节点 × 8 邻）与 16 m 面片 A*，
源码注释（`Raid.cs:189-193`）自述每次规划 20–45 ms，超过一个 33 ms 帧。

**现有结构**：切片机制已经存在（`NavQuery.step(budget)`、
`Paths.NODES_PER_TICK = 1500`、`Paths._ask` 的排队与 `_live` 表，
`Paths.cs:275-297`），只是这条路径没用它。任务状态机已有 `PLAN` /
`PLAN_RETURN` 阶段可等待。

**建议**：把 `plan_return` / `plan_town` 的面片段改成排队 `NavQuery`，
任务停在 `PLAN*` 直到查询给出结果；战略 A* 也进入同一个每 tick 预算。

**预期收益**：消掉整帧尖峰。

**风险**：中。需要在任务行上保留在途查询状态（可复用 `Request`）。

### D2 `Paths.plan`

**位置**：`Systems/AI/Nav/Paths.cs:379-398`；`:391`
`while (!q.step(budget)) { }`，默认 `budget = 40000`。

**建议**：与 D1 同一处置：走 `Paths._ask` 的排队与切片路径，或把它限制为
离线（非 tick 内）调用。

**预期收益**：同上。

**风险**：低-中（调用点都是事件触发）。

### D3 `Raid.picture` / `FieldNav` 的缓存粒度

**位置**：`Systems/AI/Strategies/Raid.cs:255-263`（缓存槽只记
`world`、`tick`、`faction`），`:340-415`（`FieldNav` 构造函数四层循环：
125×125 节点 × 每个 8×8 格，约 100 万次格子读；`:409-415` 返回新实例）。

**复杂度与频率**：每次建表 6–12 ms（源码注释 `Raid.cs:327-330`）；缓存按 tick
失效，而各计划的相位是错开的（`PLAN_GAP = 0.35 s`），所以几乎每次规划都重建。

**建议**：按（阵营，城镇归属代次）缓存 `FieldNav`（`world.wave` 或归属变更时
自增的代次号），或至少做 2 槽按阵营的缓存避免两阵营互相挤掉；`_gradient`
（`:431-472`）里的 `force`/`count`/`p`/`outv` 改为 `World` 侧 scratch。

**预期收益**：每次规划省 6–12 ms 与约 10 个数组。

**风险**：低-中。唯一契约是城镇归属变化时的失效。

### D4 `Raid._astar` / `_shortcut`

**位置**：`Systems/AI/Strategies/Raid.cs:652-723`（128 m 8 邻 A*）与
`:734-778`（`_shortcut` 每 16 m 采样一次地形）。

**建议**：`_astar` 按扩展预算切片、状态挂在任务行；`_shortcut` 改用
`Raid` 里已存在的“有限视线”式探测（`look = 4`）。

**预期收益**：消掉另一次整帧尖峰。

**风险**：中（需要保存可恢复的优先队列）。

### D5 `Paths.straighten` 的 `O(L²)`

**位置**：`Systems/AI/Nav/Paths.cs:351-375`（`:356` 外层、`:359-363`
内层倒序尝试，每对一次 `NavWalk.clear`，它在 `Nav/NavMesh.cs:59-83`
每 6 m 采样高度与碰撞）。

**复杂度与频率**：每次交付绕行时 `O(L²)` 次直线可行走测试。`_apply`
（`:300-349`）里还有逐次按名字取列与列表分配。

**建议**：改用有限视线缩短（从近端指数探测，与 `Raid._shortcut` 一致）；
`_apply` 开头把列绑定成局部变量。

**预期收益**：绕行交付成本与地形采样次数明显下降。

**风险**：低（路径形状可能略有不同，可行走判据不变）。

## 7. 现有结构未被使用的清单

| 结构 | 位置 | 谁在用 | 谁没用但本应用 |
| --- | --- | --- | --- |
| `Grid.box_into` / `Grid` | `Core/Grid.cs:174-201` | `Suppress`、`Datalink`、`Link`、`Scan` | `Blasts`、`FirstHit.Fuse`、`Beams.body_hit`、`Locking`、`Intercept` |
| `SphereTable.blocks` | `Core/SphereTable.cs:37-41` | 只有 `Sweep._leg_spheres`（`FirstHit.Units`/`Ground`/`Structures`） | `Blasts._burst`、`FirstHit.Fuse`、`Intercept`、`Beams`、`Suppress` |
| `world.scan_fac` / `scan_lock` | `Systems/Sight/Scan.cs:150-182` | `Sense`、`Link`、`Seeker` 经 `Scan.faction_of`；`Acquire`/`Recon` 经 `Scan.candidates`（`Scan.cs:118,120`） | `Policy.sense`（B6）、`Datalink.run`（A1）、`Netcode.wire_carries`（A13） |
| `world.links[faction]` 接触表 | `Systems/Datalink.cs:191-204` | `Sense`、`Netcode`、`Datalink` 自身 | `Link.run`（A7，它改画 4 km 盒） |
| 切片 `NavQuery` 排队 | `Systems/AI/Nav/Paths.cs:275-297` | `Paths._ask`（绕行） | `AiPlan.plan_town`/`plan_return`、`Paths.plan`（D1、D2） |
| `ThreatTable.seat` 字典 | `Systems/AI/Support/ThreatTable.cs:136-137` | 建表时自己用 | 建完丢弃，`index_of` 仍线性（B4） |
| `SweepScratch` / `SuppressScratch` 复用范式 | `Systems/Sweep.cs`、`Systems/AI/Suppress.cs:151` | 各自系统 | `SphereTable`（C1）、`Blasts`（A4）、`FirstHit.Fuse`（A3）、`Terrain.ground_hits_many`（C5）、`ThreatTable`（B4） |

## 8. 结构性缺口（需要新增的小工具）

1. **`SphereTable` 没有按圆/盒取球行的接口**。`BlockIndex` 已经建好，但只有
   `Sweep.LegSpheres` 一个使用者；补一个 `query_disc(centre, radius, scratch)`
   （用戳记去重）就能同时服务 A3、A4。
2. **`Grid` 只有方正盒查询**。当 `(2r+1)² ≫ grid.n` 时应退化为对
   `grid.items`/`grid.pos` 的平面扫描加距离预筛；这一条同时服务 A1、A7、
   `Acquire`/`Recon` 的长距离开采（`Scan.cs:80-95`）。
3. **没有通用的按 eid 戳记表**。`scan_fac`/`scan_lock` 是手写的一份；
   A3 的引信目标、A13 的线可见性都各需要一份同形的东西，宜先抽出一个
   可复用的 `StampTable`（或约定同处构建、按 `scan_tick` 失效）。
4. **`ECS` 没有 `groups_into`/绑定缓存**。C3、C12 共用同一个出口。

## 9. 建议实施顺序

1. **零风险、立即见效**：A9 烟团缓存 → C1 持久 `SphereTable` → C3/C12
   `count`/`query_into`/`groups_into` → C7 `_march` 闭包 → C5、C6、A10 → B3、B6。
2. **空间索引补齐**：新增 `SphereTable.query_disc` 与 `Grid` 的距离/圆形查询
   （第 8 节第 1、2 条）→ A4 `Blasts` → A3 `FirstHit.Fuse` → A1 `Datalink`
   → A2 `Intercept` → A5/A6 `Beams`/`Suppress` → A7/A8 `Link`/`Locking`。
3. **每实体每 tick 的成本**：B1 `Sense` LOS 节流 → B2 解算缓存 → B4
   `ThreatTable` → B5 `Paths` 列化 → A11、A12、C9、C10、C11。
4. **帧尖峰**：D1、D2 排队化 → D3 `FieldNav` 缓存 → D4 切片 → D5 化简。
5. **快照路径**：A13（按 tick 的线可见性表 + 帧缓冲复用）。
6. 最后是 C4（`commit` 按 id 重收）与 C8（`NavQuery` 池化）这类独立项。

每一项都可以单独提交、单独用现有 harness 验证；建议一次只做一条，避免读数
互相掩盖。

## 10. 后续验证方式

本轮未运行任何检查。后续实施时，按 `docs/dev/checks.md` 的既有口径验证：

- 功能不变：`./run_tests.sh` 与 `./dotnet.sh run -- --check wire --minutes 1`
  （快照字节不变，覆盖 A13、C12、A10 这类只改数据结构的项）。
- AI 行为不变：`./dotnet.sh run -- --check fcs`、`--check intercept`、
  `--check beam`、`--check nav`、`--check supply`、`--check stuck`。
- 开销：`MECH_PERF=1 ./dotnet.sh run -- --check battle --minutes 12` 与
  `--check tiers`，以及 `MECH_PROF=1` 下的 `cost ms/tick` 排名（`AGENTS.md`
  第 2 节）；读数只用于判断量级，不作差分基线。
