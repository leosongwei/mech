# ECS 正规化：`ecs_normalize.md` 第 5.7 章遗留阻碍调查报告

> **性质**：调查，含一项已裁决的设计决定（RNG 的归属与语义），不含代码改动。
> **输入**：`docs/plans/ecs_normalize.md` 第 5.7 章"尚不能更改的系统与原因"。
> **前提**：1.49.3（id 一次性铸造、不复用）、1.49.4（创建/销毁排队、tick 末一个提交点）、
> 1.49.5（创建在每个 pass 边界落地）已经落地，`Ecs/Ecs.cs` 的生命周期语义与写作
> 5.7 时不同。目标形态是每线程一条随机流，线程尚未引入；本轮只把流的状态放进 `World`。
> **结论**：5.7 归给"生命周期"的七条阻碍已经消失。RNG 不再作为阻碍处理：抽取顺序
> 被规定为不构成计算语义，流的归属从线程局部改为 `World`（将来随引擎移到线程）。
> 其余四类阻碍与 RNG 无关，仍然成立。

## 1. 结论摘要

1. **生命周期不再是阻碍。** `create` 只分配 id 并入队（`Ecs/Ecs.cs:600`），行在
   `end_pass()`（每个系统之后，`Core/World.cs:807`）落地；`mark_deleted` 只写标志字节
   （`Ecs/Ecs.cs:676`），真正的 `swap_remove` 只发生在 tick 末的 `commit()`
   （`Ecs/Ecs.cs:702`）。因此一个 pass 内可以安全地创建与判死实体，行集在 pass 内只增不减。
   5.7 中 `Impact`、`Smoke`、`Mortality`、`Debris`、`Weapons`、`Blasts`、`AiDisperse`
   因"遍历中创建/销毁"而保留原结构，这条理由已经作废。
2. **RNG 用语义消解，不做键化。** 抽取顺序被规定为计算语义的一部分之外的东西：
   任何系统、规则、注释、检查都不得依赖"谁先抽到哪个数"。同时把流的状态从
   `[ThreadStatic]`（`Core/Rng.cs:28`）移到 `World` 实例，为将来"每线程一条"留出迁移点。
   见 §4。
3. **不为顺序依赖新增验证手段。** 当前是单线程，harness 的读数只用于判断量级
   （`docs/dev/checks.md` 已如此规定），因此不新增 `--check rng`、不加行序反向开关、
   不做键冲突检测。
4. **其余四类阻碍与 RNG 无关，仍然成立**：并列与归约顺序、共享静态 scratch、
   跨实体写、快照表的懒构建。它们各自都有成本低的前置动作，见 §3 与 §5。

## 2. 5.7 逐条重审

"5.7 原因"照抄原表。"原先受 RNG 顺序影响"记录该系统此前是否因抽取次序而改变结果，
`是*` 表示间接继承（抽取发生在别的系统里）；按 §4 的语义裁决，这一栏已不再约束任何系统。

"现状"只有两种取值：**无阻碍**——现在就可以改造成 `groups + Columns` 行遍历；
否则写唯一仍然成立的阻碍。

| 系统 | 5.7 原因 | 原先受 RNG 顺序影响 | 现状 |
| --- | --- | --- | --- |
| `Weapons.run` | 生命周期、共享写、顺序依赖 | 是（每发 `gauss`×2 + `random`，`Weapons.cs:421,425`、`World.cs:517`） | 无阻碍 |
| `Smoke.run` | 生命周期、全局阶段 | 是（14 罐烟扇，`Smoke.cs:80,82`） | 无阻碍 |
| `Impact.run` | 生命周期、全局阶段 | 否 | 无阻碍 |
| `Blasts.run` | 共享写/规约、生命周期 | 否 | 无阻碍 |
| `Mortality.run` | 生命周期、外部输入 | 否 | 无阻碍 |
| `Debris.run` | 生命周期 | 否 | 无阻碍 |
| `AI.Suppress.run` | 共享写/规约、全局阶段 | 否 | 无阻碍 |
| `Sight.Link.run`、`AI.Sense.run` | 跨实体、全局阶段、顺序依赖 | 是（扫描时钟，`AI/Sense.cs:146`） | 无阻碍 |
| `Flights.Guidance.Saclos.run`、`Beams.run` | 跨实体 | 是*（经 `proj_seed`，抽取在 `spawn_round`） | 无阻碍 |
| `AI.Behaviors.AiDisperse` | 生命周期、顺序依赖 | 是*（经 `Weapons.pull`） | 无阻碍 |
| `AI.Wander.run` | （不在 5.7 表内） | 是（平民计时与走向，`Wander.cs:69,75`） | 无阻碍 |
| `FirstHit.*` | 共享写/规约、顺序依赖 | 否 | 输入是弹腿表与球表，不是组件组 |
| `Datalink.run` | 跨实体、共享写/规约 | 否 | 写数据链表 `LinkTable` |
| `Targeting.run` | 共享写/规约、顺序依赖 | 否 | 全局分配（排序 + 每目标两发） |
| `Spacing.run` | 共享写/规约、顺序依赖 | 否 | 静态 scratch + 原地求解 |
| `Sweep.Spheres.run` | 全局阶段、顺序依赖 | 否 | 建表（两遍计数 + CSR） |
| `AI.Tasks.AiTaskRaid` | 全局阶段、共享写/规约 | 否 | picture 预计算 + 路由提交 |
| `AI.Supply.AiSupply` | 全局阶段、共享写/规约 | 否 | depot 表 + 状态机 |
| `AI.Nav.AiPlan`、`AI.Nav.Paths` | 全局阶段、顺序依赖 | 否 | 全局规划与请求队列 |
| `AI.Strategies.Raid` | 全局阶段、生命周期、顺序依赖 | 是（`sample(lanes,2)`、拒绝采样，`Raid.cs:181,216`） | 调度阶段（picture + 路由） |
| `AI.Threats` / `ThreatTable` | 全局阶段、顺序依赖 | 否 | 建表 |
| `Rearm`、`PlayerInput`、`Economy` | 外部输入 | 是*（复活时经 `spawn_unit` 抽朝向/名称/装备） | 输入是 `world.players`，不是组件组 |
| `Locking.run` | 外部输入、共享写/规约 | 否 | 玩家级协调 + 嵌套视线查询 |
| `Range.Targets._drive`、`Range.Interceptor` | 外部输入 | 否 | 输入是 `TargetSlot.eid` |
| `Range.Targets.update` | （不在 5.7 表内） | 是（`_random_spot`/`_random_patrol`，`Targets.cs:280,306`） | 槽位表驱动 |
| `Nav.NavMesh` | 非行系统 | 否 | 非行系统（几何库） |
| `Support.KillFeed`、`Record`、模式 setup | 外部输入、非行系统 | 是*（`BattleMode` 的基地朝向、平民、开局城镇，`BattleMode.cs:112,144,156`） | 外部副作用 |

抽取的源头不在上表任何系统里：`spawn_unit`（`World.cs:371,380,382`）、`spawn_round`
（`World.cs:517`）、`spawn_mech`（`World.cs:605`）、`base_spawn`（`World.cs:752,753`）
四个工厂按 §4 的语义裁决同样不受顺序约束。

现在就可以做的一共十一项：`Weapons`、`Smoke`、`Impact`、`Blasts`、`Mortality`、
`Debris`、`Suppress`、`Sight.Link`/`Sense`、`Saclos`/`Beams`、`AiDisperse`、`Wander`。
5.7 为它们列的理由全部依赖生命周期或 RNG，两项都已解除。

净结论：**"生命周期"7 条消失；属于 RNG 的"顺序依赖"按 §4 退出讨论。仍然成立的是
共享表/scratch 的所属、全局规划阶段、外部输入与非行系统。**

## 3. 剩余的阻碍，按能否单点消除排序

本章的阻碍只在"行间并行"与"逐位复现"的意义上成立。§2 判为无阻碍的条目，在单线程下
现在就可以改造成行遍历；本章说明的是改造之后仍然挡在并行前面的东西。

### 3.1 RNG（已裁决：不再构成阻碍）

裁决内容：

1. **归属**：流的状态放在 `World` 实例上，目标形态是每线程一条；线程引入后状态随
   执行上下文一起迁移，调用点不变。
2. **语义**：**所有计算都不依赖于 RNG 的抽取顺序。** 抽取次序是实现的偶然结果，
   不是契约。

因此 28 个战斗流抽取点（`Weapons` 每发的三次、`Sense` 的扫描时钟、波次与突袭的
拒绝采样、烟幕扇、平民游走、靶场重摆）都不再需要按实体身份取流，也不需要保序：
遍历顺序改变、系统顺序调整、抽取次数变化都被允许，结果随之改变也是允许的。
代价见 §4.4。具体改动见 §4.2。

### 3.2 并列与归约顺序（与 RNG 无关，仍然成立）

| 位置 | 现状并列规则 | 建议 |
| --- | --- | --- |
| `FirstHit.Ground/Structures/Units/Fuse` | 三个系统按执行顺序写 `if (t < first_hit_t)`；球表行序 | 显式 `(t, 优先类, 目标 id)` 字典序比较 |
| `FirstHit.Units` 内部的球遍历 | 球表编号序 | 同上，键为目标的 eid |
| `Blasts` 最近球 | 球表行序 | `(距离², eid)` |
| `Sense._acquire` | 稳定插入排序，并列取先进入候选表者（= `world.grid` 序 = 行序） | `(威胁分降序, eid 升序)` |
| `Targeting` | 已按 `(d, pid, tid)` | 不动，作为其余归约的模板 |
| `LinkTable.rows`、`world.players` | `Dictionary` 迭代顺序（当前实现是插入顺序，非契约） | 按 id 排序遍历，或改为有序结构 |

按 §4 的语义裁决，这些并列同样属于"实现的偶然结果"。区别在于它们不是随机数：
一旦行间并行，同一份输入会因线程调度在不同运行里给出不同的赢家，可复现性从
"与代码路径绑定"退化为"与调度绑定"。因此建议仍然显式化——成本低，
`Targeting` 已经是现成模板。这一项是建议，不是语义要求。

### 3.3 共享静态 scratch（阻塞并行，同时是既有缺陷）

| 位置 | 内容 |
| --- | --- |
| `Systems/Spacing.cs:72-76` | `_ids/_want/_act/_prev/_next`，五个 `static readonly List` |
| `Systems/Targeting.cs:48-50` | `_free/_pairs/_taken` |
| `Systems/AI/Sense.cs:65-67` | `_cand/_score/_order` |
| `Systems/Sight/Scan.cs:58-59` | `_ids/_pts` |
| `Systems/AI/Nav/Paths.cs:94-122` | `_stuck/_clock/_goal_mem/_retry/_live/asked_by/_regions` |
| `Core/Profiler.cs:62-64` | `_stats/_stack`（仅诊断） |
| `Ecs/Columns.cs:35` | `_checked`（每行类型的名字校验缓存，首次构造时写） |

`Paths` 那一组只由 `reset_match` 清，`Raid` 已经因为同类问题改成
`ConditionalWeakTable<World, RaidState>`（`Raid.cs:124`）。这一类改造是机械的：
把缓冲搬到 `World` 上（或改成 `raid` 式的按 World 挂载），行为不变。
§4.2 把 RNG 流搬到 `World`，就是同一个动作的第一步。

### 3.4 跨实体写（需要命令缓冲，改动最大）

- `Combat.apply` 写别人的 `hp/last_*`（`Core/Combat.cs:146`），被 `Blasts`、`Impact`、
  `Mortality` 调用；顺序决定谁记了最后一击。
- `Spacing` 的 scatter 阶段写别人的 `pos/vel`，且中间求解是原地 Gauss-Seidel。
- `Datalink`/`LinkTable`、`Locking` 的通道状态、`Beams` 的通道表。
- `AI` 的 `ai_tgt` 只写自己那一行，**不构成阻碍**（机甲乘员的信念是行内状态）。

### 3.5 快照表的懒构建（隐藏的写读混合）

`world.grid`、`world.sphere_table`、`Scan` 候选表、`world.threats`、`world.sweep` 全部是
"本 tick 首次被问到时构建"（`World.cs:101,110,125` 的 `_sph_tick/_threat_tick/scan_tick`
门控）。对一个只能在行间并行的引擎而言，这是"读者写共享表"：必须把它们上提成一个
显式的阶段前置系统（`build` 类），或在首个读者处保留阶段屏障。这不是性能问题，
是并行正确性问题。

### 3.6 浮点累加顺序

`Spacing` 的求解、伤害累加、`measure_accel` 的平滑，都依赖同一顺序才能逐位复现。
它比 RNG 更弱：并行化后逐位相同不可能。处理方式是确定性归约（固定顺序的树形求和），
或按 §4 的同一立场接受量级一致的抖动。本轮不处理，写进引擎化的前提条件。

### 3.7 引擎接口缺口

- `IRow<TColumns>` 只有 `columns` 与 `index`，没有 `eid`（`Ecs/Columns.cs:83`），
  各处靠 `_c.ids[i]`。
- `Group`/`Columns` 保存的是数组快照（`Ecs/Ecs.cs:207`），`_resize` 整体换数组
  （`Ecs/Ecs.cs:137`）只保护 `View` 缓存（靠 `_gen`），不保护裸缓冲引用。
  等价于"pass 内不得触发落地"，与 1.49.5 的 `end_pass` 落地规则绑在一起，必须写进
  引擎契约。
- `groups(params string[])` 每次都分配 `List<Group>` 与字符串数组比较；`query` 复用
  `_match`。行并行前应改为 `query_into` 风格。
- 查询代数没有 `any/not`（`AiLane` 用 `Group.has()` 排除）。

## 4. RNG：归属与语义（已裁决）

### 4.1 两条决定

1. **一条流一个执行体。** 目标形态是每线程一条随机流。线程尚未引入，本轮先把流的
   状态放到 `World` 实例上，作为将来迁移到线程的最小中间态。
2. **顺序不构成语义。** 所有计算都不依赖抽取顺序；任何系统、规则、注释、检查都不得
   假定"这一次抽取在这一次之前"。

### 4.2 落地改动（现在）

| 位置 | 改动 |
| --- | --- |
| `Core/Rng.cs:28-30` | 删除 `[ThreadStatic] Random _tls`、静态 `int _n`、静态 `int _seed`；实例持有 `Random` 与自己的 seed |
| `Core/Rng.cs:26,33` | `Rng(int seed)` 的语义不变（地图构造的私有流） |
| `Core/Rng.cs` 的无参构造 | 取 `MECH_SEED`，否则一个新 seed；每个 `World` 一条，互不共享 |
| `Core/World.cs:82` | `public Rng rng = new();` 改为在 `World` 构造时按世界 seed 建立，注释改为"本世界一条流" |
| 线程安全 | websocket 的 `join`/`debug_spawn` 路径已在 `lock (_wlock)` 内（`Net/Server.cs:716,790`），与 tick 互斥，因此把流并入 `World` 不引入数据竞争 |

地图的两条私有流（`Core/Terrain.cs:2429,2842`）与按镇派生的流（`Core/Terrain.cs:2588`）
不动：它们在 tick 外构造，且必须与 seed 一一对应。

### 4.3 语义规定

- 抽取次序是实现的偶然结果。系统的遍历顺序、系统的先后、一次抽取发生的次数都可以
  改变，结果是允许改变的。
- 因此**不得**把抽取次序写成契约：`Systems/Weapons.cs:299-304` 里"in that order,
  because the battle is a replay of this sequence"这类断言需要改写为"每发弹抽取偏航、
  俯仰与弹的种子"，不带次序含义。`Core/Rng.cs:1-20` 的头注释按本节的语义重写。
- 测试与 harness 不做顺序敏感性的比较。读数只用于判断量级，与 `docs/dev/checks.md`
  的既有约定一致。
- 复现的含义收窄为：同一份代码、同一份输入、单线程执行，`MECH_SEED` 给出同一局。

### 4.4 被接受的后果

1. 行序变化（`swap_remove` 之后行序不再是 id 序）会改变对局结果。接受。
2. 系统重排、pass 拆分与合并会改变对局结果。接受。
3. 将来行间并行时，同一输入在同一 seed 下可能给出不同对局（取决于抽取发生的实际顺序）。
   接受；届时若需要"并行下逐位复现"，分叉点是每线程流 → 键化流，另开计划。
4. 数值不可与旧版本逐 tick 对照；统计性质（散布均值方差、扫描周期区间、出生点分布、
   命中率量级）保持，验收在靶场做（`./dev.sh range`），与既有约定一致。

### 4.5 将来移到线程

流的状态已经是实例字段而非线程局部，迁移点是把 `World.rng` 换成执行上下文持有的
`Rng`，调用点（`world.rng.uniform(...)` 等 28 处）不变。语义在本轮已经立好，
引入线程时不需要再改任何抽取点，只需要决定"每个 job 一条流"还是"每线程一条流"。

### 4.6 为什么不做键化流

键化流（按实体身份与 tick 派生取值）能让抽取与顺序彻底无关，但需要给 28 个抽取点
各自定义域、身份与序数，并引入"同键必同值"这一新的失效模式；它的收益是并行下的
逐位复现，而本轮的语义裁决已经放弃这个要求。记录在此，供将来需要时作为分叉点的
起点，不再重复论证。

## 5. 消解顺序建议

| 批次 | 内容 | 去掉 5.7 中的哪几条 |
| --- | --- | --- |
| R1 | §4.2 的归属改动 + §4.3 的语义落文（含 `Rng` 头注释与 `Weapons` 的次序措辞） | 全部"顺序依赖（RNG）"条目 |
| S1 | 并列与归约显式化：`FirstHit.*` 的 `(t, 类, id)`、`Blasts` 的 `(d², eid)`、`Sense._acquire` 的 `(分, eid)`、`LinkTable`/`players` 按 id 遍历 | `FirstHit.*`、`Blasts`、`Sight.Link`、`Sense`、`Datalink` 的残余顺序项 |
| S2 | scratch 归属：`Spacing`/`Targeting`/`Sense`/`Scan`/`Paths` 的静态缓冲搬到 `World`；快照表上提为阶段前置系统 | `Spacing`、`Targeting`、`Scan`、`Paths` 的"共享写"与"全局阶段" |
| S3 | 跨实体写显式化：`Combat.apply` 命令缓冲、`Spacing` 的 Jacobi 分离、`Locking`/`Datalink` 的提交阶段 | `Blasts`、`Mortality`、`Impact`、`Locking`、`Datalink` |
| S4 | 字典顺序契约：`world.players` 的遍历排序、`events` 顺序 | `Rearm`、`PlayerInput`、`Economy` 的"外部输入"里的顺序部分 |
| S5 | 引擎接口：`IRow.eid`、`query_into` 化的 `groups`、`Group` 快照失效契约、`any/not` | 引擎化前置 |

R1 是纯内部改动，不触碰产品规则，不需要 CHANGELOG。S1 与 S2 是纯内部改造。
S3 里 `Spacing` 换求解器会改变散布的细微结果，需要一次靶场粗测。

## 6. 明确不在本轮范围

- 真正的线程并行执行器、系统 DAG、自动屏障推导（R1 只准备迁移点）。
- 键化流、键冲突检测、顺序敏感性开关、`--check rng`（§4.3、§4.6）。
- 浮点累加顺序的逐位复现。
- `Nav.NavMesh` 的 A* 并行。
- 地图构造的 RNG（`Rng(int seed)`）——它必须与 seed 一一对应。
- 任何产品规则、版本号、CHANGELOG。

## 7. 附带发现（需核对，不在本报告改动范围）

1. **陈旧注释**：`Systems/Sweep.cs:101`、`:163` 声称球表按 "ascending unit id, sphere order
   within the hull" 排列，实际来源是 `world.units()` → `ecs.query("unit")` →
   archetype 块序 + 行序（`Core/World.cs:658`、`Ecs/Ecs.cs:810`），在有删除之后不再
   是 id 升序。与 `AGENTS.md` 的"文档随改动更新"相悖，应在相应改动中一并修正。
2. **死代码**：`World.rand()`（`Core/World.cs:136`）无调用方；`ECS.stamps()`
   （`Ecs/Ecs.cs:1007`）无调用方。删除功能应删干净（`AGENTS.md` 文档文风条款）。
3. **`Columns<TRow>._checked`**（`Ecs/Columns.cs:35`）是静态写缓存的读路径，
   与"系统面向 buffer 编写"无冲突，但并行前需改成 `World` 级或 immutable 表。
