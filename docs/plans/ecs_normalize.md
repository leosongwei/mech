# ECS 系统正规化执行计划

> **状态**：待执行
> **目标**：把可以保持行为不变的 `Systems/` 与模式内逐实体 pass 统一为
> `ecs.groups(schema) → new Columns(group) → foreach row`，为后续把两层循环控制
> 上提到引擎层建立稳定入口。
> **本次范围**：只执行第 3 章列出的 M01–M15 机械修改。第 5 章是背景盘点，
> 其中的局部改造与保留项不属于本次工作。系统集合、`World._build_pipeline` 顺序、
> 实体组件集、产品规则、玩家可见行为与版本号保持不变。

## 1. 调研结论

当前代码已经完成一部分正规化：飞行、观瞄头、运动、AI 任务与行为中的许多 pass 已是
标准的双层缓冲遍历。剩余工作分为三类：

1. **补完机械化重构**：外层已是 `groups + Columns`，行内仍通过 `View/eid` 散读，
   或查询组件集没有覆盖实际访问的列。
2. **局部机械化**：可以列化候选枚举、数据收集或写入，但系统主体仍是跨实体算法，
   例如全局贪心分配、空间扫描、弹腿归并、伤害归约。
3. **保留协调器**：输入源在 ECS 外，或包含实体创建/销毁、RNG、玩家状态、世界表与
   外部副作用。这类系统保留现有职责，仅整理其中适合批处理的局部。

统一的目标形状如下：

```csharp
foreach (var g in world.ecs.groups(XColumns.OnX))
{
    var c = new XColumns(g);
    foreach (var r in c)
    {
        // 当前行拥有的组件通过 r 访问；跨实体关系通过稳定表或单实体 helper 访问。
    }
}
```

本阶段两层循环仍留在 `run()` 中。把循环控制、archetype 调度与线程划分上提到引擎，
属于后续工作；本次先保证每个 pass 的查询集合、行访问与副作用边界足够清晰。

## 2. 判定标准

### 2.1 机械可重构

同时满足以下条件的局部标记为“可机械重构”：

- 输入实体由组件集唯一确定，保留现有 archetype 划分。
- 行内计算、分支、常量与状态转换顺序不变。
- `View[eid]`、`slot(eid)`、`locate(ids)` 可替换为同一行的列缓冲访问。
- 不改变空间候选来源、并列选择、RNG 抽取顺序或实体分配/销毁时机。
- 不增加、删除或重排系统，不改变系统间屏障。

“可机械重构”允许增加私有 `Columns` 类、抽出 `process_row()`、把重复绑定移到组级。
这些调整保持系统公开入口与流水线位置不变。

### 2.2 局部可重构

系统的外层循环可改为缓冲遍历，但内层仍包含以下至少一种结构：

- 观察者与目标、爆炸与球表、弹丸与发射机等跨实体关系；
- 网格候选或世界表驱动的空间查询；
- 共享 scratch、统计计数、事件或玩家状态；
- 弹腿、爆弹或任务请求的跨行归约。

这类系统只整理可独立成立的收集/枚举阶段，协调算法保持原结构。

### 2.3 保留原结构

以下局部保留命令式实现：

- `world.players`、`Town`、`TargetSlot` 等 ECS 外状态是天然输入；
- 创建/销毁实体与 ID 复用顺序属于当前实现契约；
- RNG、玩家字典顺序或事件顺序影响可复现结果；
- 全局 A*、缓存建设、请求队列与拓扑调度；
- 网络、日志、文件与回调等外部副作用。

## 3. 本次可机械修改清单

本章是执行 agent 的唯一改动范围，共 15 项。每项只调整组件查询、缓冲绑定与行访问；
算法、系统顺序、候选来源、RNG 和实体生命周期保持原样。第 5 章的全量盘点用于解释
分类，标记为“局部改”“保留”“支撑”的条目不进入本次执行。

### 3.1 飞行与观瞄缓存

| 编号 | 文件 | 精确改动 | 验收重点 |
| --- | --- | --- | --- |
| M01 | `Systems/Flights/Expire.cs` | 在 `Flights.Arm.run` 第二遍新增 `AccColumns : Columns<int>`，查询并绑定 `acc/a_dir/a_want`，用 `foreach (var r in c)` 清零三个缓冲。第一遍不动。 | 清零实体集合与三列值不变；先于全部制导与气动 stage。 |
| M02 | `Systems/Recon.cs` | 新增 `ReconColumns`，查询 `SeekerColumns.OnSeeker + orbit + orbit_act + drone`，绑定 `orbit/orbit_act` 并以行下标访问。`OnRecon` 使用同一组件集。 | schema 覆盖实际读取；目标跟随、记忆清除与报告顺序不变。 |

### 3.2 运动

| 编号 | 文件 | 精确改动 | 验收重点 |
| --- | --- | --- | --- |
| M03 | `Systems/Movement/Support/Integrate.cs`、`Systems/Movement/Support/Drive.cs` | 在 `MoveColumns.names` 增加 `arr_route/arr_leg/arr_x/arr_z/arr_skip`，绑定对应 int/float/byte 数组并暴露行访问器；`Drive.note` 改为写当前 `MoveRow`，移除 `world.ecs.iv/fv/uv`。 | 到达记录的五列值、写入次数与消费时点不变；`path_i` 推进先于 `note`。 |
| M04 | `Systems/Movement/Mech/CrewDrive.cs`、`Systems/Movement/Mech/Steer.cs` | 新增 `CrewDriveColumns`，在 `MoveColumns.OnMech` 上追加 `ai_crew/ai_man_on/ai_man_phase`；`Steer` 的机组分支绑定该 schema，`CrewDrive.legs` 从 columns 与 row 读取机动列。非机组分支和全组 `turn_legs` 保持。 | 机组与 puppet 分界不变；`Drive.target → weave → Drive.drive` 顺序不变。 |

### 3.3 Scan 缓存

| 编号 | 文件 | 精确改动 | 验收重点 |
| --- | --- | --- | --- |
| M05 | `Systems/Sight/Scan.cs` | 新增 `CombatScanColumns { combat,faction,etype }` 与 `LockableColumns { lockable }`；`read_tables()` 的两组原始 `groups()` 改为对应 Columns 行枚举，缓存键、静态缓冲与 tick 门控不动。 | 缓存内容与顺序不变；继续从 `world.grid` 取得候选，不改为当前位置全场扫描。 |

### 3.4 AI 任务与行为

| 编号 | 文件 | 精确改动 | 验收重点 |
| --- | --- | --- | --- |
| M06 | `Systems/AI/Tasks/AiTaskFront.cs` | 用 `AiTaskColumns.OnFrontMech = AiTaskColumns.OnMech + front_mission` 作为唯一查询，移除组级 `g.has(FRONT)` 与重复的 `CrewColumns` 绑定；以包含任务列的真实 schema 替换当前未使用的 `FrontColumns`。 | 入队条件、FIFO、补给等待与 lane cursor 全部保持。 |
| M07 | `Systems/AI/Tasks/AiTaskExecute.cs` | 新增任务执行 schema，追加 `weapon/arm_hp/mag/ammo`；`capture()` 使用行内 `pos/faction`，`release()` 使用行内武器与弹药列，移除对应 `FView/UView`。 | 任务阶段推进、捕获判定、弹药条件与 `AiDisperse.has_round/has_arm` 等价。 |
| M08 | `Systems/AI/Nav/AiNavigate.cs` | 新增 `NavigateColumns`，在 `AiTaskColumns.OnMech` 上追加 `arr_route/arr_leg/arr_x/arr_z/arr_skip`；到达记录读取、清除和路线失效判断全部走当前行。 | `arr_skip` 不构成到达；记录消费一次；路线代次判断不变。 |
| M09 | `Systems/AI/Behaviors/AiFire.cs`、`Systems/AI/Support/WorkGate.cs` | 将 `work_remaining_time` 加入 `MechColumns` 必需列；`WorkGate` 增加接收行内数值的重载，`AiFire` 不再按 eid 读取。 | 工单期间 trigger 清零、sight 保持；cover/belief 分支不变。 |
| M10 | `Systems/AI/Behaviors/AiMove.cs` | 新增 `MoveBehaviorColumns = CrewColumns + path_i`；`nav_route/nav_x/nav_z/nav_speed/ai_tgt` 使用 Crew 行访问，`path_i` 使用新列。保留现有 `g.has(FRONT)` 分组。 | `pub_seq == route_seq` 发布门控、任务/lane/裸点选择与停车策略不变。 |
| M11 | `Systems/AI/Behaviors/AiManeuver.cs` | 使用 `AiTaskColumns.pos` 替换 `FView pos`；新增机动 schema 绑定 `work_remaining_time` 并替换 `WorkGate.busy(eid)`。 | eid 派生相位、资格判断、偏移衰减与写入顺序不变。 |
| M12 | `Systems/AI/Behaviors/AiObserve.cs` | 新增 `ObserveColumns = AiTaskColumns.OnMech + tgt` 并绑定 `tgt`；查询直接替换组级 `g.has("tgt")`，`pos` 使用任务行列。 | 轮盘写入槽位、权重与观察条件不变。 |

### 3.5 模式

| 编号 | 文件 | 精确改动 | 验收重点 |
| --- | --- | --- | --- |
| M13 | `Modes/Battle/Waves.cs` | 新增 `CaptureColumns { combat,pos,faction }`；`_capture()` 用 groups/Columns 替换 `world.combat_units() + View`，保留“城镇在外、实体行在内”的两层顺序。 | 半径边界、争夺、进度、事件与城镇遍历顺序不变。 |
| M14 | `Modes/Range/Targets.cs` | 新增 `OccupiedColumns { etype,hp,pos }`；`_occupied()` 用 Columns 替换 `world.all_units() + View`，保留 etype 业务筛选。 | 候选集合与 APC/DEBRIS/CORPSE 占用判断不变。 |
| M15 | `Modes/Range/Record.cs` | 新增 `TraceRoundColumns` 与 `TraceUnitColumns`。弹体 schema 保留 `proj_kind/proj_wid` 及现有 `kind` 筛选；单位 schema 使用 `lockable,etype,faction,pos,vel,hp`。两个采样循环改用行缓冲。 | 采样 ID、字段、事件关联、`recent` 更新与输出顺序不变。 |

### 3.6 执行规则

1. 按 M01–M15 顺序执行；每组完成后运行第 8 章对应检查。
2. 每项只改其登记文件与必要的私有 schema；公共 API 保持兼容。
3. 不执行第 5 章中“局部改”“保留”条目，不顺带改造其他系统。
4. 不修改 `Core/World.cs` 的 pipeline，不修改 `Ecs/Ecs.cs` 的查询或生命周期实现。
5. 新增 schema 的 `Names` 与查询数组使用同一静态集合，组件名以 `Ecs/Components.cs`
   的注册名为准。
6. 某项若需要改变候选来源、并列规则、RNG、创建/销毁时机或系统顺序，停止该项并
   记录原因；通过缩小改动范围保持机械重构边界。

## 4. 共同约束

### 4.1 Schema 与组件访问

- `Columns.Names` 同时承担查询集合与绑定集合，必须覆盖该 schema 实际无条件访问的组件。
- 可选组件继续通过 `Group.has()` 判断后绑定，不为了统一形状把可选列加入必需查询。
- 平台与任务身份继续使用正向 tag：`person`、`vehicle`、`arm_hp`、`ai_crew`、
  `mech_ai`、`foot_ai`、`front_mission`、`raider`、`drone` 等。
- 行 ID 使用 `c.ids[r.index]`。`IRow<T>` 当前没有统一 `eid` 成员，本阶段不为循环
  正规化修改该接口。
- 同一 Group 可以被多个 Columns 从同一行号读取，例如 `SeekerColumns` 与
  `SightColumns`；两个 schema 的查询并集必须覆盖实际绑定。
- 跨实体读取先按目标类型建立最小 Columns 或把缓冲提升到组级/阶段级。单实体几何
  helper 保留 `eid` API，避免为形式统一复制算法。

### 4.2 查询语义

- `groups(names)` 与 `query(names)` 都是正向合取，按 archetype 块、块内行顺序返回。
- 当前查询不支持 `any/not`。`AiLane` 对 `ai_task_kind` 的排除继续使用
  `Group.has()`；不新增查询代数。
- 网格与 `SphereTable` 是阶段快照。批量化不得把“按本 tick 起始网格查候选”替换为
  “按当前位置全场扫描”，也不得移动快照构建时点。
- 同分选择、最早命中、最老激光通道等并列规则保持现有比较符与遍历来源。

### 4.3 结构变更与副作用

- `Group.n/ids/bufs` 与 Columns 保存的是当前数组快照。组遍历期间禁止创建/销毁实体，
  禁止触发 archetype 扩容。
- 对自身列表执行销毁的 pass 使用“按现有顺序收集→读取/计数完成后按原顺序提交”，
  或保留 ID 快照遍历。提交阶段结束后再进入下一个系统。
- 创建与销毁交错、且新 ID 可能立即复用的系统，本阶段保留原实现，典型是
  `Smoke._pop`、`Impact` 与 `Mortality`。
- `world.rng` 保持串行。`Wander`、`Sense`、`Raid` 及武器创建链不为行并行预生成随机流。
- `Nav.free`、`Nav.add`、统计累加、事件、日志、文件写入与玩家状态变更保持串行提交。

### 4.4 验证方式

重构验收使用已有 harness 的规则与状态断言，不做全量浮点快照差分。遍历顺序变化可能
改变浮点结合或无关 ID，但以下性质必须保持：系统阶段、命中平局规则、任务代次、
RNG 消费次数与顺序、实体生命周期时点、玩家可见事件。

## 5. 全量系统盘点（背景）

本章用于说明哪些条目可以机械修改、哪些需要保留。执行范围只由第 3 章的 M01–M15
定义；本章的“局部改”“保留”“支撑”均为后续工作背景。

图例：

- **已符合**：已是目标双层循环，本阶段以审计和局部补列为主。
- **机械改**：可在保持算法的前提下完成缓冲化。
- **局部改**：仅收集、枚举或写入阶段适合机械化，协调器保留。
- **保留**：不是逐实体 pass，或结构变更/副作用使其不适合本阶段机械化。
- **支撑**：Schema、行 helper、纯函数、阶段清单或全局库，不单独生成系统循环。

### 5.1 共享段、火控与伤害链

| 系统/文件 | 判定 | 注意事项与执行内容 |
| --- | --- | --- |
| `Rearm.run` | 保留 | 输入是 `world.players.Values` 与 `Player.work`；完成时写玩家状态、工单、事件并调用 `Shop.apply_line`。保留玩家级协调器，计时列化不改变完成回调时机。 |
| `PlayerInput.run` | 保留 | 输入是玩家手柄，实体来自 `Player.mech`。可局部用 `slot + buffer`，但改为全场 `moves` 查询会丢失玩家与机甲的对应；保持 `hp`、手臂存活与工单的不同门控。 |
| `Datalink.run` | 局部改 | 观察者与目标当前是两次相同 `query("datalink")`；可合并候选集并引入观察者/弹体 Columns。保留先计龄、后观察写入的顺序，以及 hull 的 `stale == 0` 与 projectile 的 `link.has` 分支。 |
| `Targeting.run` | 局部改 | 可用专用 Drone Columns 收集空闲弹；全局 `(distance,pid,tid)` 排序、每目标两发容量与 `LinkRow.drones` 写入保持串行。scratch 的本阶段单线程性质保持不变。 |
| `Spacing.run` | 局部改 | gather/scatter 可列化；中间 pair solver 原地更新共享 scratch，不能直接并行或改写 Jacobi。保留 `_ids` 来源、重合中心的 eid 派生方向与 sweep 内更新顺序。 |
| `Gunnery.run` | 已符合 | 保持 `vehicle`、`gaze_eye` 的可选绑定与组级平台分支。车辆强制 sight 跟随炮塔；非机甲 sight 跟随车体；只有机甲执行机械追随。 |
| `Locking.run` | 保留 | 外层是玩家，内层是 `lockable` 候选；包含嵌套视线查询、玩家候选和四通道设计器状态。可提供 `LockableColumns` 候选视图，玩家协调与并列选择保持不变。 |
| `Smoke.run` | 局部改 | `_launch` 保留玩家/RNG 创建链；`_fly/_fade` 可引入 Canister/Puff Columns，但 `_pop` 的销毁后立即创建涉及 ID 复用，本阶段保留原调用顺序。`blocks()` 保持嵌套查询 API。 |
| `Weapons.run` | 局部改 | 倒计时可封装 `WeaponColumns`；开火候选可用单位 Columns 枚举。`just_reloaded`、RNG、光束通道、玩家锁、事件与 `spawn_round` 保持串行协调。保留 `pull/fire/aim_of/bore_of` 公共 API。 |
| `Unstick.run` | 已符合 | 保留每 10 tick 的门控、只处理机甲与车辆的范围，以及传送时 `pos/vel` 同写。 |
| `Sweep.Spheres.run` | 局部改 | 单位与导弹可用 `UnitSphereColumns`、`MissileSphereColumns` 填表；两遍计数、CSR、单位球在前导弹球在后的顺序与快照时点保持不变。 |
| `Beams.run` | 局部改 | 外层发射机与 lockable 目标可列化；四通道顺序、友军车体遮挡、最老通道并列规则与 `painting()` 输出顺序保持。`lay/free/free_all/body_hit/painting` 公共 API 保留。 |
| `FirstHit.Ground/Structures/Units/Fuse` | 保留 | 外层输入是本 tick 的 `SweepScratch` 弹腿，不是组件组。保留四路严格 `t < first_hit_t` 合并与阶段平局；Fuse 的 person/interceptable 查询保持。 |
| `Impact.run` | 保留 | 可用 Impact Columns 描述弹丸，但当前遍历中销毁弹丸并立即创建 blast，ID 复用顺序敏感。本阶段保留 ID 快照与 `_detonate` 命令内核。 |
| `AI.Suppress.run` | 局部改 | 可把 crew 索引阶段改为 Alarm Columns；`index_crews → laser_clocks → whiz → blasts` 四阶段与间接 `alarm` 写回保持。禁止并发累计激光 charge。 |
| `Blasts.run` | 局部改 | 外层可封装 Blast Columns；每个 blast 对球表的最近球归约保持。多个 blast 串行写 `hp/last_*`，销毁按现有顺序延迟到本阶段末提交。 |
| `Mortality.run` | 保留 | 可用 Columns 枚举死亡候选，但击杀播报、奖励、复活、胜负、残骸、Link 清理与创建/销毁必须保持串行命令内核。 |
| `Economy.run` | 保留 | 玩家收入、复活计时与 `spawn_mech` 属于玩家阶段，输入不是组件组。 |
| `Debris.run` | 局部改 | `WreckColumns { wreck_t }` 可完成倒计时；按现有 ID 顺序收集到期实体，读完本阶段后按原顺序销毁。 |
| `Support/KillFeed.cs` | 保留 | 单实体归因与外部播报 helper；保持销毁前读取与 `announce → publish` 顺序。 |

### 5.2 飞行与观瞄头

| 系统/文件 | 判定 | 注意事项与执行内容 |
| --- | --- | --- |
| `Flights.Expire.run` | 已符合 | 保持寿命/线缆截止、`first_hit_record` 写入与 `sweep.begin()` 时点。 |
| `Flights.Arm.run` 第一遍 | 已符合 | 保持 `first_hit_t/proj_prev` 重置，先于所有制导与气动 stage。 |
| `Flights.Arm.run` 第二遍 | 机械改 | 原始 `groups("acc","a_dir","a_want")` 改为 `AccColumns` 行枚举；清零范围保持现有组件集语义。 |
| `Flights.Ballistic.run` | 已符合 | `OnBullet` 查询、半步欧拉与 `_move` 保持不变；子弹没有 `acc`，不会与 Integrate 重复积分。 |
| `Flights.SeekerStare/LoiterSearch` | 已符合 | 保持 `stare_ok`、`target` 跳过条件与 `Look → Slew.round → Seeker` 顺序。 |
| `Sight.Slew.hull/round` | 已符合 | 保持 `gaze/gaze_cmd` 成对写入、角速度积分和 `SightColumns.OnHull/OnRound` 分工。 |
| `Seeker.run` | 已符合 | 外层保持；目标真身读取可提升缓冲，但保留直接视线、记忆、重捕分支及报告副作用。 |
| `Acquire.run` | 已符合 | 保持网格候选、距离最小选择与 `off >= best_off` 平局规则；不得替换为全场扫描。 |
| `Recon.run` | 机械改 | 当前 `OnRecon` 声明了 `orbit`，实际还读 `orbit_act`。新增 `ReconColumns`，把两者纳入 Names 并绑定；保持 `Acquire → Recon`。 |
| `Flights.Guidance.Top.run` | 已符合 | 保持 `TopColumns` 与已结算 seeker 状态的读取。 |
| `Flights.Guidance.Saclos.run` | 局部改 | 弹体行已是 Columns；发射机 `beam_*` 读取可封装 `BeamLauncherColumns`。保留 `Beams.run → Saclos` 和嵌套烟雾视线查询。 |
| `Flights.Guidance.Loiter.run` | 已符合 | 保持读取 `orbit_act` 而非 `orbit`，以及地形巡航与确定性 `proj_seed` 摆动。 |
| `Flights.Airflow/AoA/Lift/Drag/Thrust/Gravity/Integrate` | 已符合 | 七个 schema 与阶段屏障保持不变；四个力 stage 只累加 `acc`，Integrate 是唯一移动点。 |
| `Flights.Thrust.Commanded.run` | 已符合 | 保持独立电机 pass 与 `ThrustColumns.OnDrone` 查询。 |
| `Sight.Link.run` | 局部改 | 外层 Sense Columns 保持；内层网格候选、Scan 懒表、Datalink 与 Visibility 保持。仅 `Datalink` 来源写轮盘的分支不得扩大。 |
| `Sight.Scan.read_tables` | 机械改 | 两组原始 groups 改为 `CombatScanColumns { combat,faction,etype }` 与 `LockableColumns { lockable }`；保留 tick 缓存、静态 scratch 与网格快照语义。 |
| `Sight.Head.cs` | 支撑 | 单实体几何 helper，保留 `eid` API。 |
| `Sight/Columns.cs`、`Sight/Tags.cs` | 支撑 | 统一观瞄头 schema 与状态常量，不生成循环。 |
| `Visibility.cs` | 支撑 | 知识可见性 helper，保留物理视线与 Datalink 的调用顺序。 |
| `Flights/Columns.cs`、`Flights/Flights.cs` | 支撑 | 共享 schema 与 `flying/_arm/_move`，不生成新系统。 |

### 5.3 运动

| 系统/文件 | 判定 | 注意事项与执行内容 |
| --- | --- | --- |
| `Movement.Foot.run` | 已符合 | 保持 intent → `turn_legs` → `Integrate.step`；puppet 使用已有 `vel_cmd`。 |
| `Movement.Vehicle.run` | 已符合 | 保持 `Drive.target/route_speed → wheels → Integrate.step`；puppet 命令不被重算。 |
| `Movement.Mech.Steer.run` | 已符合 | 保持先写 `vel_cmd`、后转 `leg_yaw`，位于 Thrust 之前。 |
| `Movement.Mech.Thrust/Slope/Drag/Ground.run` | 已符合 | 五阶段屏障、速度累加、水平阻力与最终地形积分顺序不变。 |
| `Movement.Support.Drive.target/drive` | 已符合 | 行内路线推进、Fan 探测与纯追踪保持。 |
| `Movement.Support.Drive.note` | 机械改 | 当前按 eid 写 `arr_route/arr_leg/arr_x/arr_z/arr_skip`。把这些列加入 driver schema 或专用 Drive Columns，保持一次到达只写一次。 |
| `Movement.Support.Integrate.cs` | 已符合 | 共享 `MoveColumns` 与行内核保持；`step` 的 X/Z 碰撞滑动优先级和位移反算速度不变。 |
| `Movement.Mech.CrewDrive.legs` | 机械改 | `ai_man_on/ai_man_phase` 当前按 eid 散读。新增 CrewDrive schema 绑定这两列，保持 `Drive.target → weave → Drive.drive`。 |
| `Unstick.run` | 已符合 | 见共享段。 |

### 5.4 AI 感知、支持与策略

| 系统/文件 | 判定 | 注意事项与执行内容 |
| --- | --- | --- |
| `AI.Threats.run` | 保留 | 本体是共享 `ThreatTable` 构建阶段；现有两套 Columns 与 seeker 回填保持。表顺序是同分威胁选择的输入。 |
| `AI.Intercept.run` | 已符合 | 保持每行先清 `ai_cover/ai_threat`，再线性扫描本 tick 威胁表；同分保留首项。 |
| `AI.Watch.run` | 已符合 | 行间独立；保留 18 槽轮盘顺序、寿命衰减与 `Watch → Slew.hull → Sense`。 |
| `AI.Sense.run` | 局部改 | 主循环已是 Sense Columns；目标 `pos/etype/vel` 可提升为目标缓冲。静态候选 scratch、网格并列与 RNG 顺序本阶段保持串行。 |
| `AI.Suppress.run` | 局部改 | 见共享段。 |
| `AI.Wander.run` | 已符合 | 保留每 tick timer 递减与到期时两次 RNG 调用；当前共享 RNG 保持串行。 |
| `AI.EngageFoot.run` | 已符合 | 平台由 `foot_ai` 查询承担；保持 cover/belief/trigger 分支与 tick parity。 |
| `AI.EngageVehicle.run` | 已符合 | 保持写 `turret_yaw/pitch`，与步兵的 `yaw/pitch` 分离。 |
| `AI.Support.Crew.cs` | 支撑 | `CrewColumns/CrewRow` 是共享基础；可选 `arm_hp/arm_hpmax` 与结构化 belief stride 保持。 |
| `AI.Support.Engage.cs` | 支撑 | 行火控 helper；`cool/reload_t/mag/ammo` 等隐式列读取应上浮到调用方 schema。 |
| `AI.Support.Pipeline.cs` | 支撑 | 阶段顺序清单，是后续引擎 DAG 的输入；本阶段不重排。 |
| `AI.Support.Policy.cs` | 支撑 | 策略 helper；目标存活与 faction 的跨实体读取保持。 |
| `AI.Support.Tags.cs`、`ThreatScore.cs` | 支撑 | tag、状态与纯评分函数，不生成循环。 |
| `AI.Support.ThreatTable.cs` | 支撑 | tick 级预聚合表，保留双阶段构建与表顺序。 |
| `AI.Support.Wheel.cs` | 支撑 | `*_of()` 同时衰减状态，依赖分析按读写处理。 |
| `AI.Support.WorkGate.cs` | 支撑 | 单实体谓词；调用方 schema 补充 `work_remaining_time`。 |
| `AI.Strategies.Raid.run` | 保留 | faction 时钟、生成、RNG 与静态状态使其保持调度阶段；`Raid.run → Pipeline.battle()` 不变。 |
| `Raid.choose_town/plan_to` 的 per-raider 部分 | 局部改 | 可由 raider Columns 提供输入；enemy picture 缓存、A* 与地图预聚合保持全局阶段。 |

### 5.5 AI 任务、补给、导航与行为

| 系统/文件 | 判定 | 注意事项与执行内容 |
| --- | --- | --- |
| `Tasks/Tags.cs` | 支撑 | `AiTaskColumns` 作为统一任务 schema；本阶段整理其派生查询。 |
| `Tasks/AiTaskQueue.run` | 已符合 | 行队列与 `route_seq` 递增保持；`Nav.free` 保持串行。 |
| `Tasks/AiTaskFront.run` | 机械改 | 当前先查 `OnMech` 再 `g.has(FRONT)`，且重复绑定 Crew Columns。建立 `AiTaskColumns.OnFrontMech`，以真实任务 schema 替换当前未使用的 `FrontColumns` 查询定义。 |
| `Tasks/AiTaskRaid.run` | 局部改 | `raid_stuck/vel_cmd/vel` 纳入 Raid Columns；`Raid.choose_town` 的 picture 建设与 `Nav.free` 保持全局/串行。 |
| `Tasks/AiTaskExecute.run` | 机械改 | `capture()` 改用行内 `pos/faction`；`release()` 所需 `weapon/arm_hp/mag/ammo` 进入显式 schema。任务状态机 switch 保持。 |
| `Supply/AiSupplyPolicy.run` | 已符合 | 保持请求锁存与队列顺序；`AiSupply.latched` 统计保持串行。 |
| `Supply/AiSupply.run` | 局部改 | `pos/work_remaining_time` 与 refill 列进入 Supply Columns；补给链/可用 depot 的世界表逻辑保持，不改变四阶段状态机。 |
| `Nav/AiNavigate.run` | 机械改 | `arr_route/arr_leg/arr_x/arr_z/arr_skip` 纳入 Navigate Columns；到达记录读取后清除的顺序不变。 |
| `Nav/AiPlan.run` | 局部改 | 行阶段可收集规划请求并绑定 `pos/faction/etype`；A*、picture 建设、路由分配与代次提交保持调度器。 |
| `Nav/Paths.run` | 局部改 | 仅 `_watch()` 实体观察适合行枚举；`_age/_ask/_advance/_apply`、region cache、请求代次与重新 `row_of(eid)` 保持。 |
| `Nav/NavMesh.cs` | 保留 | 地形几何与分片 A* 库，输入不是 ECS 行。 |
| `Behaviors/AiFire.run` | 机械改 | `work_remaining_time` 加入 Mech Columns，替换 `WorkGate.busy(eid)` 的散读；意图与 trigger 分支保持。 |
| `Behaviors/AiMove.run` | 机械改 | 用 Crew 已有 `nav_*/belief` 列，补 `path_i`；FRONT 身份进入查询或保留组级判断；发布代次逻辑不变。 |
| `Behaviors/AiManeuver.run` | 机械改 | 使用行内 `pos` 与 work gate 列；eid 派生相位、资格判断与写入顺序保持。 |
| `Behaviors/AiObserve.run` | 机械改 | 建立 `AiTaskColumns + tgt` 查询，替换组级 `has("tgt")` 与 `pos` View。 |
| `Behaviors/AiLane.run` | 局部改 | 行回调可抽出；FRONT 正向条件进入查询，`ai_task_kind` 排除继续用组级 `has`。不得把该排除改成运行中删除组件。 |
| `Behaviors/AiDisperse.run` | 局部改 | `cool/weapon/arm_hp/mag/ammo` 可列化并复用 Task Columns；`Weapons.pull` 的创建、RNG 与事件保持串行提交。 |

### 5.6 模式

| 系统/局部 | 判定 | 注意事项与执行内容 |
| --- | --- | --- |
| `Battle.Waves._capture` | 机械改 | 使用 `CaptureColumns { combat,pos,faction }`；保留“城镇在外、实体行在内”的顺序、半径边界、争夺与进度计算、串行事件。 |
| `Waves._send/_base_waves/_town_waves` | 保留 | 世界计时器与工厂调用，保持生成顺序和 RNG。 |
| `Range.Targets._drive` | 保留 | 输入是 `TargetSlot.eid`，不能改成遍历所有 moves。可改为 `slot + buffer`，保持槽位与实体对应及 `moves` 检查。 |
| `Range.Targets._occupied` | 机械改 | 使用 `OccupiedColumns { etype,hp,pos }`，保留现有候选范围、APC、DEBRIS、CORPSE 的业务筛选与占用槽逻辑。 |
| `Targets` 构造与随机选点 | 保留 | 靶场实体建立与 RNG 不属于逐实体 pass。 |
| `Range.Interceptor.update/spawn` | 保留 | 单槽位存活检查、重生计时与创建；本阶段保持 `is_alive + has("moves")`。 |
| `Range.Record.sample` | 机械改 | 拆为 `TraceRoundColumns` 与 `TraceUnitColumns`；保留 top 弹筛选、ID、事件关联、`recent` 与文件输出。 |
| `Record.attach` 与文件生命周期 | 保留 | 外部资源管理。 |
| `BattleMode`、`RangeMode` 的 setup/生成 | 保留 | 工厂与模式初始化。 |
| `Range.Bunkers.place` | 保留 | 创建与初始姿态写入。 |
| `Mode.cs`、`Modes.cs` | 支撑 | 模式接口与注册表，不生成循环。 |

### 5.7 尚不能更改的系统与原因

以下系统当前只保留访问方式，不进入 M01–M15。原因统一使用以下简要分类：

- **生命周期**：遍历中创建/销毁实体，涉及 `swap_remove` 与 ID 复用。
- **跨实体**：依赖实体关系、空间候选或嵌套查询。
- **共享写/规约**：多行写共享状态，或需要跨行归约。
- **全局阶段**：承担建表、规划、缓存或请求调度。
- **外部输入**：输入来自玩家、槽位、文件或回调。
- **顺序依赖**：RNG、平局规则或浮点累加顺序属于当前契约。
- **非行系统**：全局几何库、初始化或生命周期入口。

| 系统 | 原因 | 前置设计 |
| --- | --- | --- |
| `Weapons.run` | 生命周期、共享写、顺序依赖 | 分开倒计时与开火提交；定义命令缓冲和 RNG 保序。 |
| `Smoke.run` | 生命周期、全局阶段 | 分开 launch/fly/pop/fade；确定 ID 复用与延迟销毁。 |
| `Impact.run` | 生命周期、全局阶段 | 分开归约、伤害命令与销毁提交；保持阶段屏障。 |
| `Blasts.run` | 共享写/规约、生命周期 | 定义 blast 规约、最近球归约与销毁提交。 |
| `Mortality.run` | 生命周期、外部输入 | 保持串行死亡命令；明确事件与世界副作用归属。 |
| `Debris.run` | 生命周期 | 定义延迟销毁命令与提交时点。 |
| `FirstHit.*` | 共享写/规约、顺序依赖 | 保留弹腿驱动；定义确定性 min-reduce 与平局优先级。 |
| `AI.Suppress.run` | 共享写/规约、全局阶段 | 拆分四阶段；明确 scratch 与间接写回。 |
| `Datalink.run` | 跨实体、共享写/规约 | 分开观察与 Link 提交；定义共享表屏障。 |
| `Sight.Link.run`、`AI.Sense.run` | 跨实体、全局阶段、顺序依赖 | 明确缓存、候选快照与 RNG 保序。 |
| `Flights.Guidance.Saclos.run`、`Beams.run` | 跨实体 | 建立发射机与遮挡目标只读视图。 |
| `Targeting.run`、`Spacing.run` | 共享写/规约、顺序依赖 | 分开 gather/solver/scatter；定义稳定规约。 |
| `Sweep.Spheres.run` | 全局阶段、顺序依赖 | 保留 table-build；明确球表行序。 |
| `AI.Tasks.AiTaskRaid` | 全局阶段、共享写/规约 | 分开行观察、picture 预计算与路由提交。 |
| `AI.Supply.AiSupply` | 全局阶段、共享写/规约 | 预建 depot 表；分开状态推进与 refill。 |
| `AI.Nav.AiPlan`、`AI.Nav.Paths` | 全局阶段、顺序依赖 | 保留请求调度；定义代次失效与实体重定位。 |
| `AI.Behaviors.AiDisperse` | 生命周期、顺序依赖 | 分开发射意图与串行发射提交。 |
| `AI.Strategies.Raid` | 全局阶段、生命周期、顺序依赖 | 保持调度阶段；明确 picture 与规划屏障。 |
| `AI.Threats` / `ThreatTable` | 全局阶段、顺序依赖 | 保留 table-build；定义稳定表序。 |
| `Rearm`、`PlayerInput`、`Economy` | 外部输入 | 确定玩家与实体关联及命令归属。 |
| `Locking.run` | 外部输入、共享写/规约 | 定义候选视图与通道提交规则。 |
| `Range.Targets._drive`、`Range.Interceptor` | 外部输入 | 确定槽位身份方案。 |
| `Nav.NavMesh` | 非行系统 | 保留全局几何库。 |
| `Support.KillFeed`、`Record` 文件生命周期、模式 setup/生成 | 外部输入、非行系统 | 保留命令式入口。 |

这些条目需要先完成对应的阶段、状态、顺序或身份设计，再单独制定执行计划。
M01–M15 不承担上述设计工作。

## 6. 本次 Schema 清单

本表只列 M01–M15 需要的 schema。组件名以 `Ecs/Components.cs` 的注册名为准；
`Names` 与查询数组使用同一静态集合，`Components.Cat` 负责去重。

| 编号 | Schema | 查询组件集 | 绑定用途 |
| --- | --- | --- | --- |
| M01 | `AccColumns` | `acc, a_dir, a_want` | 三列清零。 |
| M02 | `ReconColumns` | `SeekerColumns.OnSeeker + orbit + orbit_act + drone` | 盘旋中心与已执行中心。 |
| M03 | 扩展 `MoveColumns` | 原 `names + arr_route, arr_leg, arr_x, arr_z, arr_skip` | 到达记录五列。 |
| M04 | `CrewDriveColumns` | `MoveColumns.OnMech + ai_crew, ai_man_on, ai_man_phase` | 机组机动输入。 |
| M05 | `CombatScanColumns` | `combat, faction, etype` | Scan 目标表。 |
| M05 | `LockableColumns` | `lockable` | Scan 可锁定 ID 表。 |
| M06 | `FrontTaskColumns` | `AiTaskColumns.OnMech + front_mission` | 前线任务行。 |
| M07 | `ExecuteColumns` | `AiTaskColumns.OnMech + weapon, arm_hp, mag, ammo` | 任务捕获与释放条件。 |
| M08 | `NavigateColumns` | `AiTaskColumns.OnMech + arr_route, arr_leg, arr_x, arr_z, arr_skip` | 到达记录消费。 |
| M09 | 扩展 `MechColumns` | 原查询 + `work_remaining_time` | 工单门控。 |
| M10 | `MoveBehaviorColumns` | `CrewColumns.names + path_i` | 移动意图发布。 |
| M11 | `ManeuverColumns` | `AiTaskColumns.OnMech + work_remaining_time` | 机动资格与相位。 |
| M12 | `ObserveColumns` | `AiTaskColumns.OnMech + tgt` | 任务关注轮盘。 |
| M13 | `CaptureColumns` | `combat, pos, faction` | 城镇占领行。 |
| M14 | `OccupiedColumns` | `etype, hp, pos` | 靶场占用行。 |
| M15 | `TraceRoundColumns` | `proj_kind, proj_wid, pos, vel, proj_age, proj_trav, target, tgt_mem, tgt_vel, hp, proj_src, proj_pid` | top 弹采样。 |
| M15 | `TraceUnitColumns` | `lockable, etype, faction, pos, vel, hp` | 单位采样。 |

现有 `MoveColumns`、`MechColumns`、`AiTaskColumns` 为 sealed 时，执行 M03/M04/M06–M12
可按现有 Schema 继承模式调整可见性；不改变其字段布局、已有查询与行访问语义。

## 7. 执行批次

### 批次 0：建立审计基线

1. 记录当前 pipeline 顺序、系统注册点与 `Modes/*/` 的 pre/post 列表。
2. 运行现有单测与相关 harness，确认开始前的功能状态。
3. 核对 M01–M15 涉及的现有组件名、工厂保证与当前访问位置。

产出：测试结果与 M01–M15 核对表。本批次不修改代码。

### 批次 1：核心 Schema 与行访问

按编号完成 M01–M05：

1. M01：`AccColumns`。
2. M02：`ReconColumns`。
3. M03：`MoveColumns` 到达列与 `Drive.note`。
4. M04：`CrewDriveColumns` 与 `Steer` 机组分支。
5. M05：Scan 的两个缓存表。

完成后运行飞行、观瞄、运动与导航相关检查。共享 Schema 扩展后，立即运行其全部
现有调用方的检查。

### 批次 2：AI 任务与行为

按编号完成 M06–M12：

1. M06：`AiTaskFront`。
2. M07：`AiTaskExecute`。
3. M08：`AiNavigate`。
4. M09：`AiFire` 与 `WorkGate`。
5. M10：`AiMove`。
6. M11：`AiManeuver`。
7. M12：`AiObserve`。

每项单独验证，避免把多个任务阶段改动放进同一次不可定位的变更。

### 批次 3：模式与收尾

1. 完成 M13–M15。
2. 扫描 M01–M15 登记文件，确认目标 `View/slot/locate` 访问已替换，未扩大改动范围。
3. 核对新增 Columns 的 `Names`、绑定与 `Group.has()` 条件。
4. 核对系统数量、pipeline 顺序与 pre/post 注册点未变。
5. 运行第 8 章完整验证，记录每项结果。
6. 本计划属于内部重构，不增加产品 CHANGELOG，不递增版本号。

### 不在本次执行批次中的工作

第 5 章标记为“局部改”“保留”的系统，以及 `Datalink`、`SACLOS`、`Beams`、
`Weapons`、`Sweep`、`Debris`、`Smoke`、`Blasts`、`Targeting`、`Spacing`、
`Suppress`、`AiSupply`、`AiPlan`、`Paths`、`AiDisperse` 的进一步改造，均留待后续
独立计划。执行 agent 不顺带处理这些条目。

## 8. 验证矩阵

| 范围 | 检查 |
| --- | --- |
| 基础构建与契约 | `./dotnet.sh build`、`./run_tests.sh cs`、`./run_tests.sh compare` |
| M01 | `--check airframe` |
| M02 | `--check drone`、`--check gaze` |
| M03–M04 | `--check drive`、`--check nav`、`--check supply` |
| M05 | `--check gaze`、`--check datalink`、`--check fcs` |
| M06–M12 | `--check supply`、`--check nav`、`--check stuck`、`--check fcs` |
| M13 | `--check battle --minutes 12` |
| M14–M15 | `--check range --minutes 2` |
| 最终回归 | `--check airframe`、`--check beam`、`--check drone`、`--check gaze`、`--check datalink`、`--check fcs`、`--check drive`、`--check hit`、`--check intercept`、`--check nav`、`--check supply`、`--check stuck`、`--check range --minutes 2`、`--check battle --minutes 12` |

前端未修改时仍按仓库约定在最终收尾执行 `./npm.sh run build`，确认版本显示与资源构建正常。

补充验收条件：

- 每次系统改动的 harness 检查均以 `ecs.validate()` 正常结束。
- 战斗与靶场检查无实体受困、无任务阶段死锁、无无效 archetype 访问。
- 击杀、命中、拦截、补给与占领的产品规则保持不变。
- 系统日志中的错误与警告为零；服务器构建零警告。
- 若检查暴露行为差异，先定位访问方式、快照时点或副作用顺序；需要改规则时另开产品改动，
  不混入本计划。

## 9. 后续引擎化接口（背景）

本计划稳定后，后续把循环上提引擎时沿用以下边界：

- 引擎接收 schema、组查询与 `process_row(world,row,dt)`，不获得创建/销毁权限。
- 玩家、槽位、弹腿、球表、全局规划与外部副作用继续由系统协调器驱动。
- 共享 RNG、事件、玩家表、Link 表、Nav 路由表与统计保持阶段屏障。
- `Sense` 静态 scratch、`SuppressScratch`、`Scan` 缓存与 `Targeting/Spacing` scratch
  在并行执行前改为每 World 或每 job 所有。
- 并行前为同分选择、命中合并、伤害累加与 RNG 分配定义确定性的归约或保序规则。
- 查询 `any/not`、generation handle、延迟销毁命令队列、自动 DAG 与系统级并行执行器
  属于独立引擎设计，不随本次访问方式正规化引入。
