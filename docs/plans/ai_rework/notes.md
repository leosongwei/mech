# AI 重构执行笔记：实现决策与代码地图

> 压缩上下文后读本文件即可续做，不必重新调查。内容随实现更新。
> 设计来源：`docs/plans/mech_AI_rework.md`（下称"设计稿"）。

## 0. 起点事实（已调查，勿重复调查）

### 0.1 tick 顺序

`Core/World.cs::_build_pipeline`：

```
Rearm, PlayerInput, Datalink, Targeting, Spacing
mode.pre_systems()            # Systems/AI/Support/Pipeline.cs
Gunnery, Locking, Smoke, Weapons, Unstick,
Movement(Foot, Mech.Steer, Thrust, Slope, Drag, Ground, Vehicle),
Sweep.Spheres, Beams, Flights.*, FirstHit.*, Impact,
AI.Suppress, Blasts, Mortality, Economy, Debris
mode.post_systems()           # Waves
```

`Pipeline.battle()` = `sense(Threats, Intercept, Link, Watch, Slew.hull, Sense)`
+ `Front.run, Raid.run, Paths.run, EngageMech/Vehicle/Foot, Wander`。
`Pipeline.range()` 同 battle 但无 `Raid`。`Pipeline.defence()` = sense + 三个 Engage。

### 0.2 现状要点

* `Drive.target`（`Systems/Movement/Support/Drive.cs`）只推进 `path_i`，无到达信号；
  `Drive.legs` 是机甲/步兵共用的追踪 + 扇面避障；`Vehicle.run` 自己调 `Drive.target`。
* `Drive.LEGS_ARRIVE = 55f`。
* `Nav`（`Core/Nav.cs`）：`add/free/get/at/passed/advance/route_speed`；`Route{pts, arrive}`；
  `world.routes` 由 `World.register_routes()` 清空重建（车道路线占前 `lanes*2` 槽）。
* `Paths`（`Systems/AI/Nav/Paths.cs`）：静态 `_stuck/_clock/_goal_mem/_retry/_live/_queue/_regions`，
  `_apply` 无校验地改 `nav_route`/`path_i`。→ 阶段 A 要加代次校验 + 跨局清理。
* `Paths.plan(terrain, profile, sx, sz, gx, gz)` 是"一次规划到底"的入口（Raid 用）。
* `Waves.respawn_town(world, faction, x, z)` 已是 A/B/C 纯选择（拍卖局/城镇）；补给复用它。
* `Waves` 独占 `Town.owner/progress/contested`；`CAPTURE_RADIUS=170`, `CAPTURE_TIME=9`。
* `Rearm` 只遍历 `world.players`；`work_remaining_time` 是玩家整备计时。
* `PlayerInput` 的 busy 门控：busy 时保留 `sight_*`、`vel_cmd=0`、`trigger=0`。
* `Munitions.run` 直接 `Weapons.pull` 发巡飞弹，不读任何门控。
* `EngageMech.run` 是机甲（`mech_ai + arm_hp`）的扳机唯一写者。
* `Raid`（`Systems/AI/Strategies/Raid.cs`，1101 行）：`RaidState` 按 world 存
  `raid_timer/raid_paths/raid_retry/raid_route/raid_serial`；`_launch` 派队、
  `_replan`（`_pick_town` + `_astar` 力梯度 + `_route`）、`_hand_over` 写 `nav_route`、
  `_drive` 推进 `ai_state` ADVANCE/ASSAULT/HOLD 并轮询 `Town.owner`。
* `Front.run` 每 tick 重写 `ai_state`（ADVANCE/ENGAGE/SUPPRESS），`_route` 在 `nav_route<0` 时给车道路线。
* `AiState`（`Systems/AI/Support/Tags.cs`）：ADVANCE/ASSAULT/HOLD/ENGAGE/SUPPRESS + 未实现的
  ATTACK_FLANK/CAPTURE/WITHDRAW/RESUPPLY（设计稿要求删除未实现的名字）。
* 组件注册在 `Ecs/Components.cs`；`ECS.register(name, Kind, count, default)`；
  `Kind{U8,U16,I,F}`；访问 `e.fv/iv/uv/u16v`，`Group.f/i/u8/u16`；
  `Archetype.get_f/set_f/get_i/set_i/get_u8/set_u8`。
* 组件集常量：`UNIT_COMPS`、`ARM_COMPS`、`CREW_FCS_COMPS`、`OPTIC_COMPS`、`ALARM_COMPS`；
  工厂 `World.spawn_unit(etype, faction, x, z, lane:, extra:, crew:)` 在 `crew` 为真时
  加 `ai_crew` + `mech_ai`/`foot_ai` + `CREW_FCS_COMPS` + `OPTIC_COMPS` + 机器的 `ALARM_COMPS`。
* `CrewColumns`（`Systems/AI/Support/Crew.cs`）绑定公共缓冲；`CrewRow` 是访问器；
  **`CrewColumns` 未绑定 `ammo`**（只有 `mag`）。`Policy.Situation` 只有 `mag_left`。
* `Watch` 是 `gaze_cmd/gaze_state` 的唯一写者（轮盘五分支）；`Sense` 是 `ai_tgt/ai_src/target` 的唯一写者。
* `Engage.intercept_aim/ground_aim` 给解算；`Engage.trigger` 是扳机几何门控。

## 1. 已定实现决策

### 1.1 组件（`Ecs/Components.cs`）

* `UNIT_COMPS` 增加 `arr_route / arr_leg / arr_x / arr_z / arr_skip`：驱动器的到达记录
  （`arr_leg = -1` 表示本 tick 没有记录）。
* 新增 `components.AI_TASK_COMPS`，只在 `World.spawn_unit(crew && arms)`（即 `mech_ai`）时加入：
  `ai_task_*`（id/kind/phase/flags/town/x/z/progress/limit）、`ai_next_*`、`ai_q_*`
  （固定容量 `Defs.AI_TASK_QUEUE`）、`ai_supply_requested`、`ai_lane_cursor`、
  `ai_route_id / ai_route_seq / ai_pub_seq / ai_plan_retry`、`ai_man_*`。
* `Core/Nav.cs` 的 `Route` 增加 `gen`（每次 `Nav.add` 递增），供绕行与任务路线校验代次。
* `Core/Terrain.cs` 的 `Town` 增加 `index`（任务用字节存城镇号）。

### 1.2 系统与流水线顺序（`Systems/AI/Support/Pipeline.cs`）

感知（Threats, Intercept, Link, Watch, Slew.hull, Sense）→
任务（AiTaskFront, AiTaskRaid, AiSupplyPolicy, AiTaskQueue, AiNavigate, AiPlan, AiTaskExecute,
AiSupply）→ 行为（AiObserve, AiManeuver, AiMove, AiLane）→ Paths → 接战（AiFire,
EngageVehicle, EngageFoot）→ AiDisperse → Wander。battle 的 `pre_systems` 先跑 `Raid.run`
（派队时钟）。`defence()` = sense + AiFire + EngageVehicle。

### 1.3 关键实现点

* **到达**：`Drive.target` 在推进游标时写 `arr_*`（真实到达 vs 被跳过），也处理裸点
  （`nav_route == -1`）。`AiNavigate` 读后清空，落在 `AI_LEG_ARRIVE` 之内才置 `ARRIVED`。
* **路线交付**：`AiPlan` 只写 `ai_route_id/ai_route_seq`；`AiMove` 按 `ai_pub_seq != ai_route_seq`
  把路线（或裸点）交给 `nav_*`，并置 `path_i`。
* **车道任务**：`ADVANCE_LEG` 的路线就是世界自己的车道路线（`route_id = -1`，不释放），
  `progress` 是车道点号；`AiTaskFront` 沿车道量出 ≥ `AI_LEG_SPAN` 的点。
* **破袭任务**：`CAPTURE_TOWN` 用 `Raid.plan_to`（128 m 力梯度 + 街道网 handover），
  失败则退化为裸点直走；`Raid.picture()` 每 tick 每方缓存一次力梯度与网格。
* **受阻**：破袭的推墙计时（`raid_stuck`）到 `STUCK_SKIP` 就把路线交回规划层
  （`route_id = -1` + `NEED_PLAN` + `route_seq++`），不再自己拨游标。
* **补给**：`AiSupplyPolicy.needs` 用整数交叉相乘（`*100 < *PCT`）保证边界精确；
  `AiSupply.select` 复用 `Waves.respawn_town`；服务写 `work_remaining_time`，`WorkGate` 统一门控；
  归零时 `AiSupply.refill` 补满双臂弹匣/备弹、车体与双臂 HP，并清零 `cool`/`reload_t`。
* **机动姿态**：`AiManeuver` 只写 `ai_man_*`；`CrewDrive.legs` 用 `NavWalk.clear` 检查整条走廊，
  不合格退回纯追踪；`Drive.legs` 拆成 `legs` + `drive`，机甲走 `CrewDrive`，步兵走 `Drive`。

### 1.4 踩过的坑（勿重犯）

* **视图按 eid 索引，列按行索引**：`e.fv("pos")[eid*3]` 是错的（`FView` 的索引器按实体，
  再乘 stride）；向量分量要用 `view.get(eid, 0/2)`。行索引只用于 `Group` / `Columns` 的数组。
* 流水线顺序：策略在队列**之前**（否则"完成"与"下一段"不在同一 tick），执行在规划**之后**。
* `AiSupply` 必须处理 `TaskPhase.PLAN`（任务入队时的初始阶段），否则补给永远停在 plan。
* 去掉 `AiLane` 会让装甲车与步兵**停在原地**（他们没有任务组件）。

## 2. 文件地图

新增/改动（`git diff --stat main` 为准）：

```
Systems/AI/Tasks/{Tags,AiTaskQueue,AiTaskExecute,AiTaskFront,AiTaskRaid}.cs
Systems/AI/Supply/{AiSupplyPolicy,AiSupply}.cs
Systems/AI/Nav/{AiPlan,AiNavigate}.cs
Systems/AI/Behaviors/{AiObserve,AiMove,AiLane,AiFire,AiDisperse,AiManeuver}.cs
Systems/AI/Support/WorkGate.cs
Systems/Movement/Mech/CrewDrive.cs
Harness/SupplyCheck.cs
删除：Systems/AI/Strategies/Front.cs、Systems/AI/EngageMech.cs、Systems/Munitions.cs
改动：Ecs/Components.cs、Core/{World,Nav,Terrain,Defs}.cs、Modes/Battle/{Waves,BattleMode}.cs、
      Systems/{PlayerInput,Weapons}.cs、Systems/AI/{Support/*,Strategies/Raid.cs,Watch.cs,Nav/Paths.cs}、
      Systems/Movement/{Support/Drive.cs,Mech/Steer.cs}、Harness/Check.cs、Program.cs、
      MechServer.csproj（1.49.0）
```

## 3. 与设计稿的偏差（有意）

1. **`Paths` 仍直接落地绕行**，而不是交给 `AiNavigate` 代发。理由：绕行层服务所有机组
   （包括没有任务组件的车与步兵）；真正的风险是"旧结果覆盖新任务"，由请求携带的
   `(nav_route, Route.gen)` 与 eid/archetype 校验拦掉。
2. **`Shop` 未抽出补满 helper**：补给只补实体自己的列，与交易无关，写在 `AiSupply.refill`。
3. **`RELEASE_LOITER_ALL`** 有执行者、快照语义与 `--check supply` 的读数，但当前没有策略发布
   它；把它接到车道/破袭策略上属于战术调参，需要先在靶场标定。
4. 补给目的地严格复用 `respawn_town`（设计稿 R5），因此高战损下回程可达 2–8 km——这是规则
   的结果，不是缺陷；`--check battle` 的漏斗读的就是它的代价。
