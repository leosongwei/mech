# 步兵—APC 协同作战：技术路径调研

> **状态**：调查草稿（`docs/draft/`）。本轮只产出报告，模拟逻辑、前端与版本号均未改动。
> **基线**：`main` @ `669b9bb`（1.55.3）。
> **目标玩法**：玩家扮演步兵；步兵可搭乘 APC 移动；APC 自主把步兵投送到城镇边缘的低风险空地
> （树林边缘、山丘背面）；步兵沿遮蔽物渗透进 170 m 争夺圈并占下城镇。
> **读者**：后续实施该玩法的迭代。每条给出涉及的文件与行号、现有机制、推荐方案、代价与验收。

---

## 0. 结论摘要

1. **步兵与 APC 已经存在并且能打能走**，缺的只有三件事：玩家操控步兵、乘车关系、投送与渗透的
   决策。三种底盘的运动驱动（`Foot` / `Vehicle` / `Mech`）已按组件集路由，步枪兵和反坦克兵的
   武器、命中球、赏金、尸体、AI 机组都已配置完毕（`Core/Defs.cs:1252-1310`）。
2. **“玩家只可能是机甲”是硬编码，不是能力缺口。** `Player.mech`（`Core/World.cs:14`）是一个
   eid，`PlayerInput.cs:25,31` 用机甲极速并把非机甲行直接跳过，`spawn_mech`（`Core/World.cs:603`）
   只造 `ETYPE_MECH`。放开这三处，再加 `Gunnery` 的一条“人体带枪”分支，步兵就能被玩家操控。
3. **乘车按 ECS 的既有规矩做：乘客是载具上的席位数据，不是实体。** 组件集即类型、终生不变
   （`docs/dev/ecs.md` §3），所以“人 → 乘客”是一次换实体：上车时把人的 etype/hp/弹匣写进 APC 的
   一个席位槽并删掉人实体，下车时按槽里那张记录 `spawn_unit` 再造一个新人。载具新增一组
   `CARRIER_COMPS`（由 `UnitDef.tags` 里的 `"carrier"` 触发，与 `BEAM_COMPS` 同理）。
4. **APC 投送点是现有数据的组合，不需要新地图数据**：城镇圈半径（`Town.radius`）、树/楼瓦片
   （`TILE_TREE/FOREST/BUILDING`）、`Raid._gradient` 的 128 m 兵力梯度、`Raid.FieldNav` 的
   `WOOD_COST/WALL_COST/GRADIENT_COST` 代价模型都能直接复用；新增的只是一个**候选环 + 硬过滤 +
   评分**的纯函数（`Drop.choose`），每个决策只花一次 A* 与 ≤ 8 次视线判定。
5. **APC 进任务层需要一个闸门改动**：任务列 `AI_TASK_COMPS` 现在只在 `arms` 为真时挂上
   （`Core/World.cs:363-368`），即“只有机甲有任务队列”。载具要接投送任务，把闸门改成
   `arms || 带 "carrier" 标签`，新增 `TaskKind.DELIVER_SQUAD`（`Systems/AI/Tasks/Tags.cs:18-25`），
   队列、规划、到达、路线下发改这些现成机制全部可复用。
6. **步兵渗透 = 两层规划**：战略层用 64 m 网格的遮蔽代价 A*（复用 `Raid` 的 `GridNav`/`_astar`
   写法，权重符号改成“树与楼是减速的负代价”），战术层用现成 facet 导航网格
   （`Paths.plan(Terrain, NavProfile.of(etype), …)`，`Systems/AI/Nav/Paths.cs:381`，步兵半径 0.33 m、
   坡度上限 0.80 已经可用）。步兵沿路线走的驱动已经存在并在 `--check nav` 上验过：12 名步枪兵
   1.8 km 走通（`Harness/NavCheck.cs:279-332`）。
7. **占镇规则目前对步兵零阻碍**：`Waves._capture`（`Modes/Battle/Waves.cs:84-144`）只认
   `combat` 标签，步兵天然算数。**但“只准步兵占镇”会立刻打断破袭玩法**（raider 是机甲），
   所以本轮推荐**先不改占领规则**，把“是否只有步兵能占镇”作为显式产品决策，并列出三种方案及
   其对 `Raid`/`AiTaskRaid` 的连锁改动（§3.6）。
8. **网络层可以不动行格式**：玩家的 HUD 数据几乎全在 10 Hz 的 meta 里（`Net/Netcode.cs:1026-1152`，
   `arms[0]` 由 `Shop.arm_state` 按 `pl.loadout` 生成，`hp` 由 `hp_columns` 对任意实体可用），
   乘车状态加两个 meta 字段即可。把步兵升级成独立行类别（`ROW_MAN`）是可选优化，代价是
   `--check wire --dump` 重生成与 `--check net` 复查。
9. **验证路径是现成的**：靶场（`Modes/Range`，含 6 名步兵靶与 12 台 APC 靶）→ 新 harness 检查
   `--check carrier/drop/infiltrate` → `--check battle --minutes 12`、`--check supply`、
   `--check stuck` 回归；每项检查以 `ecs.validate()` 收尾（`docs/dev/checks.md` §3）。

---

## 1. 问题、范围与方法

**要实现的闭环**（一句一步）：

1. 玩家在大厅选步兵（或默认仍是机甲，见 §7 未决问题 1）→ 出生为一名步枪兵/反坦克兵。
2. 玩家走到己方 APC 附近按上车的键 → 成为该 APC 的一个席位。
3. APC（AI 机组）自己接一个“投送一个班到某座敌城边缘”的任务，选点、规划、开过去。
4. APC 在选定的下车点停下，把班（含玩家）放出来。
5. AI 步兵沿遮蔽物渗透进城镇 170 m 圈；玩家自己走过去；圈里只剩一方步兵时 9 s 完成占领。

**本轮不做**：不改任何模拟、前端、版本号与产品文档；不实现功能。`docs/product/` 只读，用来确认
新规则的归属页（§3.10）。

**方法**：先按 `AGENTS.md` §1 读产品页与工程手册；再盘点代码：单位定义、玩家链路、运动、
火控、AI 任务层、地形/遮蔽/导航、占镇、网络、客户端、验证设施（§2）；最后逐条给出推荐方案与
分阶段拆分（§3、§4）。

---

## 2. 现有机制盘点

### 2.1 单位、组件与装备模板（`Core/Defs.cs`、`Ecs/Components.cs`、`Core/World.cs`）

| 事实 | 位置 |
| --- | --- |
| etype 编号 0–9，步兵 1/2，APC 3，机甲 4，尸体 8 | `Core/Defs.cs:63-72` |
| `UnitDef` 字段：hp/arms/速度/最大坡度/半径/高/雷达/武器[2]/ai_range/sight/reward/splat/targets/spheres/death/tags | `Core/Defs.cs:1206-1240` |
| 步枪兵：10 hp、速度 5.5、半径 0.55、高 1.8、`WID_RIFLE556`、`targets={步兵}`、`tags={"unit","combat","moves","person"}`、死亡留 `ETYPE_CORPSE` | `Core/Defs.cs:1258-1270` |
| 反坦克兵：10 hp、速度 5.0、`WID_RPG`（无制导 85 mm 火箭，`@lock=0`）、`reward=40` | `Core/Defs.cs:1271-1283`、武器 `Core/Defs.cs:597-606` |
| APC：100 hp、速度 100/3.6、半径 2.2、高 2.8、`WID_MG127`+`WID_APC_ATGM`、`ai_range/sight=3000`、`reward=200`、`tags` 含 `vehicle/designator/datalink`、死亡有 30 m 爆炸 | `Core/Defs.cs:1289-1309` |
| 坡度上限：APC 0.58、机甲 0.70、步兵 0.80，统一入口 `Defs.max_gradient(etype)` | `Core/Defs.cs:1499-1503` |
| APC 驾驶常数（转弯半径 11、推力 2.0、刹车 8、倒车 0.4、到达半径一族） | `Core/Defs.cs:1517-1556` |
| 唯一工厂 `World.spawn_unit(etype, faction, x, z, owner, weapons, hp_scale, lane, extra, crew, yaw, init)`；组件集在这里一次性决定 | `Core/World.cs:324-470` |
| 组件集分组：`UNIT_COMPS`、`ARM_COMPS`（`arms` 时）、`BEAM_COMPS`（`designator` 时）、`CIV_COMPS`、`AI_TASK_COMPS`（`arms` 时）、`CREW_FCS_COMPS`、`OPTIC_COMPS`、`ALARM_COMPS`（非 `person` 时） | `Ecs/Components.cs:479-553`、挂载逻辑 `Core/World.cs:339-371` |
| **不存在**任何“乘客/载具/乘坐/下车/挂载”组件或字段 | 全仓 grep 无命中 |
| 唯一的所有权是 `owner` 列（玩家 pid，-1 为 AI），用于赏金归属、商店与重生 | `Ecs/Components.cs:63-100`、`Systems/Mortality.cs`、`Core/Shop.cs` |

结论：步兵与 APC 的**模拟侧**齐备；缺的是**关系**（谁在谁车上）与**角色**（谁是玩家）。

### 2.2 玩家链路（`Core/World.cs`、`Systems/PlayerInput.cs`、`Net/Server.cs`）

| 事实 | 位置 |
| --- | --- |
| `sealed class Player`：`int mech = -1`（唯一身体指针）、`in_yaw/in_pitch/in_move`、`fire`、`zoom`、`zero_range`、`smoke_q`、`loadout`、`money/work/respawn` | `Core/World.cs:9-69` |
| 加入与出生：`join` → `World.spawn_mech(pl)` → `spawn_unit(ETYPE_MECH, …, owner: pid, crew: false)` | `Net/Server.cs:919-945`、`Core/World.cs:603-631` |
| 输入消息 `{t:"in", yaw, pitch, mx, mz, fl, fr, z, zr, q, lb, ag, st, name}` | `Net/Server.cs:884-913` |
| `PlayerInput.run`：写 `sight_yaw/sight_pitch`、`vel_cmd`、`trigger`；**第 25 行取机甲极速，第 31 行跳过 etype≠MECH 的行**；`WorkGate.busy` 时禁动禁火 | `Systems/PlayerInput.cs:17-63` |
| `Combat.arm_alive` 对没有 `arm_hp` 的实体返回真，所以单武器的人能开火 | `Core/Combat.cs:257-262` |
| `Rearm`/`Smoke`/`Locking`/`Mortality`/`Economy` 全部只经 `pl.mech` 访问玩家身体 | `Systems/Rearm.cs:28`、`Smoke.cs:41`、`Locking.cs:78-92`、`Mortality.cs:183-193`、`Economy.cs:19-33` |

结论：把 `Player.mech` 当作“玩家当前操控的那具身体”，并让 `PlayerInput` 按身体的 `UnitDef.speed`
取值、不再按 etype 过滤，是整条玩家链路的最小改造。

### 2.3 运动（`Systems/Movement/`、`Systems/Unstick.cs`）

| 事实 | 位置 |
| --- | --- |
| 三条驱动由**组件集**路由：`OnFoot = +person`、`OnMech = +arm_hp`、`OnVehicle = +vehicle` | `Systems/Movement/Support/Integrate.cs:53-55` |
| `Foot.run`：有 `ai_crew` 的行先 `Drive.legs` 再走 `Integrate.step(wheeled:false)`；**指令即速度，无加速曲线**；`leg_yaw` 转向速率 6.0 rad/s（机甲 2.6） | `Systems/Movement/Foot.cs:15-31`、`Integrate.cs:196-207` |
| `Drive.legs` 按 `nav_route`（或 `nav_x/nav_z` 裸点）与 `nav_speed` 走，到达时写 `arr_*` | `Systems/Movement/Support/Drive.cs:57-100` |
| `Vehicle.cs` 是 APC 的自行车模型（油门/转向来自 `Drive.target`） | `Systems/Movement/Vehicle.cs:22-50` |
| 机甲五定律在 `Mech/{Steer,Thrust,Slope,Drag,Ground}.cs`，只在有 `arm_hp` 的行上跑 | `Core/World.cs:228-235` |
| 坡度与阻塞判定 `NavWalk.clear`：每 6 m 采样 `blocked`/`trunk_blocked(radius)`/上坡 `< max_grad` | `Systems/AI/Nav/NavMesh.cs:58-87` |

结论：步兵的“指令即速度”对玩家意味着**零加速、零惯性**（与 AI 步兵一致）。若要手感更重，需要在
`Foot.cs` 里给玩家步兵加一条加速度常数，属于产品决策（§7 未决问题 4）。

### 2.4 观瞄与火控（`Systems/Gunnery.cs`、`Weapons.cs`、`Systems/Sight/`）

| 事实 | 位置 |
| --- | --- |
| `Gunnery` 三路分派：有 `vehicle` → 炮塔是枪（`sight_yaw = turret_yaw`）；`ETYPE_MECH` → 车体/手臂追随 `sight`（`MECH_HULL_RATE 80°/s`、`MECH_ARM_RATE 50°/s`、俯仰限位 -0.45..0.75）；**其余 etype → 复原 `sight_yaw = yaw, sight_pitch = pitch`（“身体就是枪”）** | `Systems/Gunnery.cs:50-73,96-140` |
| `Weapons.bore_of`：APC 用 `turret_yaw/pitch`，其余用 `yaw/pitch` | `Systems/Weapons.cs:44-52` |
| 玩家瞄准链：鼠标 → `sight_yaw/pitch` → `Gunnery` 摆好 `yaw/pitch` → `Weapons` 从炮口出管；**视线与枪管是两根轴** | `Systems/PlayerInput.cs:34-37`、`Systems/Gunnery.cs:119-134` |
| `Locking` 只对带 `beam_tgt`（`designator` 标签）且持有 `lock≠0` 武器的玩家生效；步兵两样都没有，天然为空操作 | `Systems/Locking.cs:66-92` |
| 观瞄头（`gaze/gaze_cmd/eye/fov/reach`）只有机组与弹有；玩家机甲无 `gaze`，快照回落到 `sight_yaw` | `Ecs/Components.cs:543-546`、`Net/Netcode.cs:918-922` |
| AI 步兵瞄准在 `EngageFoot`：整具身体以 `BODY_RATE = 3.2` 转向目标，`Gunnery` 再把 `yaw/pitch` 镜像到 `sight` | `Systems/AI/EngageFoot.cs:22-68` |

结论：`Gunnery` 现在只有“枪在炮塔/手臂上”和“身体就是枪（AI 自己就是瞄准者）”两种。玩家步兵需要
第三种：**鼠标写 `sight`，身体以有限速率追 `sight`**，俯仰限位换成肩射限位。分派依据用
“有没有 `ai_crew`”：有机组 → 现行为；无机组的人 → 追 `sight`（与玩家机甲 `crew:false` 同理）。

### 2.5 AI 层（`Systems/AI/`）

| 事实 | 位置 |
| --- | --- |
| 机组是组件包：`crew:true` → `ai_crew`；`arms` → `mech_ai` + `AI_TASK_COMPS`；`person` → `foot_ai`；非人 → 告警盘 | `Core/World.cs:354-371`、`Systems/AI/Support/Tags.cs:23-29` |
| 任务种类：`NONE/ADVANCE_LEG/CAPTURE_TOWN/RELEASE_LOITER_ALL/SUPPLY`；阶段 0–9（`IDLE/PLAN/MOVE/CAPTURING/HOLDING/RELEASING/SELECT/PLAN_RETURN/RETURNING/SERVICING`） | `Systems/AI/Tasks/Tags.cs:18-44` |
| 队列容量 4，记录 `{kind, town, x, z, progress, limit}`；`set` 总把阶段置 `PLAN`、+1 代次 | `Systems/AI/Tasks/AiTaskQueue.cs:32-172`、`Core/Defs.cs:1082` |
| 策略：`AiTaskFront`（车道前沿）、`AiTaskRaid`（raider 独占，`OnMech + "raider"`）、`AiSupplyPolicy`（补给阈值） | `Systems/AI/Tasks/AiTaskFront.cs:39`、`AiTaskRaid.cs:33`、`AI/Supply/AiSupplyPolicy.cs:24` |
| 规划：`AiPlan` 消费 `NEED_PLAN`，`CAPTURE_TOWN` → `Raid.plan_to` 或 facet `Paths.plan`；失败等 `AI_PLAN_GAP 12 s` | `Systems/AI/Nav/AiPlan.cs:29-140` |
| 路线下发：`AiMove.publish` 把 `nav_route/nav_x/nav_z/nav_speed` 交给驾驶员 | `Systems/AI/Behaviors/AiMove.cs:105-127,171-180` |
| 到达回收：`AiNavigate.take_arrival` 读 `arr_*`；终点 60 m 内（`AI_LEG_ARRIVE`）置 `ARRIVED` | `Systems/AI/Nav/AiNavigate.cs:81-110`、`Core/Defs.cs:1086` |
| 执行：`advance_leg`/`capture`/`stand`/`holding`（`Raid.TOWN_STOP = 150 m` 内进 `CAPTURING`） | `Systems/AI/Tasks/AiTaskExecute.cs:129-210`、`Systems/AI/Strategies/Raid.cs:89` |
| **没有任务列的机组走 `AiLane`**：沿车道走、看到就停；`if (g.has("ai_task_kind")) continue;` | `Systems/AI/Behaviors/AiLane.cs:14-77` |
| `WorkGate.busy(work_remaining) => > 0`：补给/整备时禁动禁火，作用于 `AiMove/AiFire/AiDisperse/PlayerInput` | `Systems/AI/Support/WorkGate.cs:19-23` |
| 波次中的步兵与 APC 都带 `extra = {front_mission, crew_engage}`，`crew:true`，因此只会走车道 | `Modes/Battle/Waves.cs:27,245-253,286-302` |

结论：APC 要“自主选点投送”，最省事的路是把载具纳入任务层（队列/规划/到达/路线下发全是现成的），
而不是给它单写一套策略。前提是改 §2.1 里那个 `arms` 闸门。

### 2.6 地形、遮蔽与视线（`Core/Terrain.cs`、`Systems/Sight.cs`）

| 事实 | 位置 |
| --- | --- |
| 16 m 瓦片，1000×1000；`TILE_GRASS/ROAD/BUILDING/TREE/ROCK/BASE/SOLID/FOREST`；`BLOCKING` 集合 | `Core/Terrain.cs:111-126` |
| `Town`：`index,x,z,tile_x,tile_y,owner,progress,name,neutral,radius,lane,lane_i,inf_t,apc_t,contested`；半径 10–14 格 = 160–224 m | `Core/Terrain.cs:36-54,224` |
| 28 座城（25 固定位 + 3 中立），每城 120–200 栋楼，楼高 2–8 层（`walls` 每格楼高） | `Core/Terrain.cs:191-214,2285-2354` |
| 920 片林地（半径 2–11 格，62% 填 `TILE_TREE`，内 62% 升为 `TILE_FOREST`），树的位置是过程生成 + 每格懒缓存，**没有空间索引**（只有瓦片网格） | `Core/Terrain.cs:1579-1660,2710-2745` |
| 采样 API：`height_at`、`slope_along`、`wall_at`、`sight_wall`、`tile_type`、`blocked`、`trunk_blocked` | `Core/Terrain.cs:435-622` |
| 视线的唯一入口：`Terrain.los(a,b,step=8)`（地面 + 楼柱 + 树冠解析求交，树干不遮挡）；带 128 m 块最大值剔除；实测 `los ≈ 0.021 ms/次 @1000 m`、`height_at 68.8 ns` | `Core/Terrain.cs:1206`、`docs/dev/checks.md:313`、`Harness/TerrainCheck.cs:144-167` |
| 烟幕与地形合并的判据：`Sight.why/clear`（先 `Smoke.blocks` 再 `terrain.los`）；`LOS_STEP = 8 m` | `Systems/Sight.cs:26-44` |
| `terrain.los` 的调用者（每 tick 的常客）：`AI/Sense`（每机组每 0.45 s 采样 + 每 tick 跟踪一次）、`Datalink`、`Locking`、`Weapons`、`Beams`、`wire_carries` 等 | `Systems/AI/Sense.cs:181-234`、`Systems/Datalink.cs:109,165`、`Systems/Netcode.wire_carries` |

结论：**遮蔽、林缘、坡、城镇边界全都是现成的纯函数或瓦片读取**，没有隐藏数据源。要注意的是
`los` 的单价（21 µs）——任何“对每个候选点做多次视线判定”的设计都必须给预算。

### 2.7 导航（`Systems/AI/Nav/`、`Systems/AI/Strategies/Raid.cs`）

| 事实 | 位置 |
| --- | --- |
| 路线表 `Core/Nav`：`Route`、`Nav.add/get/at/seg/passed/arrive/advance/route_speed`（只是一张路点表，不是格子） | `Core/Nav.cs:18-192` |
| facet 网格：16 m 瓦片 × 2 三角；`NavProfile { max_grad, radius }`，`NavProfile.of(etype)` 取 `d.max_grad`、`d.radius*0.6` | `Systems/AI/Nav/NavMesh.cs:28-44` |
| `NavRegion` 每 facet 存坡度与“可走”（只判瓦片墙，**不判树干**）；`NavQuery` 增量 A*，`Paths` 每 tick 1500 节点、队列化、卡住重规划 | `NavMesh.cs:97-236`、`Paths.cs:49,155-293` |
| 公共 API：`Paths.plan(Terrain, in NavProfile, sx, sz, gx, gz, budget = 40000)`；`straighten` 用 `NavWalk.clear` | `Paths.cs:381-396,351` |
| 战略 128 m 网格 `Raid.FieldNav : GridNav`：每节点 `open`（≥50% 实心瓦片或 >25% 陡面即关）与 `cost = 1 + WOOD_COST·wood + WALL_COST·build + GRADIENT_COST·min(cap, force)` | `Raid.cs:314-405` |
| 兵力梯度 `Raid._gradient(world, faction)`：每个带枪敌方按自己 `sight` 做三角核铺开，权重 `FORCE_WEIGHT`（机甲 3.0、APC 2.0、反坦克兵 1.0、步枪兵 0.5）；**按距离铺开，不查视线** | `Raid.cs:100-106,431-505` |
| 八邻 A* `Raid._astar`（权重 1.6、对角需两侧开）；`Raid.plan_to(world, faction, sx, sz, goal)` = 128 m 网格到 `HANDOVER 400 m` + facet 收尾 | `Raid.cs:652,238-251,79` |
| 步兵走的驱动已经验过：`--check nav` 的 `walk()` 放 12 名机组步枪兵横穿 1.8 km 靶场，300 s 内全员到达 | `Harness/NavCheck.cs:279-332` |

结论：**“步兵会走到任意点”已经成立**；缺的只是“走哪条路更不容易被发现”的代价函数，以及
“谁是这条路的受益者”（一个班共用一条 vs 每人各算一条）。

### 2.8 占镇、波次与胜负（`Modes/Battle/`）

| 事实 | 位置 |
| --- | --- |
| 常数：`MECH_INTERVAL 120`、`INF_INTERVAL 60`、`APC_INTERVAL 60`、`CAPTURE_TIME 9`、`CAPTURE_RADIUS 170`；步兵排 = 6 反坦克 + 4 步枪 | `Modes/Battle/Waves.cs:21-37` |
| 占领判据：**`CaptureColumns` 只取 `{combat, pos, faction}`**，任何战斗单位都算；圈内仅一方且非持有方 → `+dt`；两方同在或无人 → `-0.5·dt`；进度满 `owner = holder` 并发 `capture` 事件 | `Waves.cs:84-144,316-345` |
| 前线链与补给城：`_chain`/`front_town`/`respawn_town` | `Waves.cs:146-225` |
| 城镇波次：每座前线城 60 s 一排步兵（10 人，城心外 40–70 m 环，取空地 `clear_near`）**与** 一台 APC，同一拍 | `Waves.cs:227-302` |
| 破袭：每 120 s 每方 2 台机甲，`CAPTURE_TOWN` + `limit = RAID_HOLD 90 s`，站到城心 150 m 内即算占圈 | `Systems/AI/Strategies/Raid.cs:57-112,149`、`AiTaskRaid.cs:33` |
| 胜负：指挥部归零 → `world.winner` + 40 s 倒计时；倒计时内占领与出兵停 | `Systems/Mortality.cs:91-98`、`Waves.cs:84` 前置判 `winner` |
| `Waves._capture` 每 tick 全扫所有 `combat` 行 × 28 座城 | `Waves.cs:84-110` |

结论：**步兵现在就能占镇**（它是 `combat`）。若产品要“只有步兵能占镇”，代价落在破袭队上（§3.6）。

### 2.9 快照、meta 与客户端（`Net/Netcode.cs`、`frontend/src/`）

| 事实 | 位置 |
| --- | --- |
| 行类别 5 个（`ROWS = 5`）：机甲 80 B、载具 52 B、基地 32 B、结构 27 B、软目标 22 B；类别由 **etype** 决定，步兵/平民/尸体都进软目标 | `Net/Netcode.cs:62-70,535-560` |
| 软目标行只有 `etype, faction, pos, yaw`——**没有 hp、武器、弹匣、速度、视线** | `Net/Netcode.cs:950-957`、`Netcode.cs:862-870` |
| 头部 `CLOCK + 8 个 u16 计数`，现有 5 类只用了 5 个槽 | `Net/Netcode.cs:709` |
| 每帧每连接按兴趣过滤（`SnapshotView.mech`、`inside()`、`wire_carries` 做全量扫描 + 视线） | `Net/Netcode.cs:476,515-518,603-605,648-760` |
| meta（10 Hz，`META_EVERY = 3`）：`["mech"]`、`["hp"]`（`hp_columns`，对无 `arm_hp` 的实体给出 `[hp,0,0,0]`）、`["arms"]`（`Shop.arm_state` 按 **`pl.loadout`** 取 `wid`，`mag/ammo` 读 `pl.mech` 的列）、`["smoke"]`、`["work"]`、`["locks"]`、`["lasers"]`、towns 增量 | `Net/Server.cs:318`、`Net/Netcode.cs:266-284,1004-1152`、`Core/Shop.cs:84-116` |
| 客户端解码：`frontend/src/net/rows.js:44-135` 镜像 `CLASSES` 与 `PUT`（`etype → e.type`）；`frontend/src/scene/index.js:26-34` `EMIT = {1: infantry, 2: infantry, 3: apc, 4: mech, …}` | `frontend/src/net/rows.js`、`frontend/src/scene/index.js:26-42` |
| 客户端玩家态：`meta.mech` 是“我的身体”；`app/systems/camera.js` 用 `defs.mech.eye=5.05 m`、`muzzles[2|3]`、`armReach`；`hud/overlays.js:32-83` 读行的 `e.weapon[arm]/e.mag/e.ammo/e.hp[2..3]`；`hud/status.js:66-95` 画四个模块条 | `frontend/src/app/systems/camera.js`、`hud/overlays.js`、`hud/status.js` |
| 输入：`frame.js` 的 `sendInput` 用 `own.tyaw` 把 WASD 转成车体坐标；`input/sight.js:69-84` | `frontend/src/app/frame.js:82-135` |

结论：协议不必改就能承载“玩家是一具 SOFT 行里的步兵 + meta 说清楚他是谁”；但**客户端对
“我的身体是机甲”的假设最多**（相机眼高、炮口偏移、双武器面板、四模块条、倍率/调零）。

### 2.10 经济、重生与商店

| 事实 | 位置 |
| --- | --- |
| 没有“兵种价格表”，只有武器的 `cost`/`ammo_cost`；步兵武器 `cost = -1`（不可购买） | `Core/Defs.cs:964-972,583-606` |
| 商店：`quote`/`deal` 只操作 `pl.mech` 的手臂、血、烟幕；没有实体时返回 “NO MECH” | `Core/Shop.cs:121-261,125-127` |
| 整备：`Rearm.run` 对 `pl.mech` 递减 `work_remaining_time`，身体死了就取消作业 | `Systems/Rearm.cs:22-49` |
| 收入 100$/60 s；重生：`pl.respawn -= dt` → `spawn_mech(pl)`；阵亡时 `pl.mech = -1`、`deaths++`、`respawn = mode.respawn_delay(...)` | `Systems/Economy.cs:19-33`、`Systems/Mortality.cs:183-193` |
| 战斗模式重生等待按“死亡点到敌基地距离”插值 1.5–20 s；靶场 1 s；重开 3 s | `Modes/Battle/BattleMode.cs:122-130`、`Modes/Range/RangeMode.cs:19`、`Modes/Mode.cs:43` |
| 步兵死亡：**没有击杀播报行、不计击杀数**，但赏金照付 | `Systems/Support/KillFeed.cs:50,151`、`Systems/Mortality.cs:168-173` |

结论：步兵不需要“买兵种”；需要的是**步兵玩家的重生落点**（不能在两公里外徒步）与**统计口径**
（玩家的步兵击杀/阵亡要不要进击杀流与 KILLS）。

### 2.11 验证设施（`Harness/`、`tests/`、`Program.cs`）

| 事实 | 位置 |
| --- | --- |
| 检查入口：`Program.cs:70-96` 的 `switch`，用法串在 `Program.cs:48`；每项检查 `static int run()` 以 `world.ecs.validate()` 收尾、返回码即判决 | `Program.cs:26-96`、`docs/dev/checks.md` §3 |
| 场景搭子：`Check.Pilot`（假玩家）、`Check.Unit`（`spawn_unit` + `commit`）、`Check.Round`、`Check.drive` | `Harness/Check.cs:28,419,431,443` |
| 靶场：12 台 APC 靶（10 静 2 巡）、2 台机甲巡逻、**6 名步兵靶**（3 步枪 + 3 反坦克，距出生点 260 m、间距 26 m）、5 个碉堡、1 个拦截哨；目标不还手；`world.add_player` 的脚本玩家可驱动 | `Modes/Range/Targets.cs:42-79,120-212`、`Modes/Range/Bunkers.cs:15-27`、`Modes/Range/Interceptor.cs:28-31`、`Harness/Check.cs:180-217` |
| 双端契约测试：`tests/cases/{fcs,height,wire}.json`；`run_tests.sh [cs|js|compare]`；行格式变化要 `--check wire --dump tests/cases/wire.json` 重生成 | `tests/`、`docs/dev/checks.md` |
| 已有回归项：`nav/stuck/supply/battle/range/hit/intercept/beam/net/tiers` | `docs/dev/checks.md:96-108` |
| 复杂度审计已点名的热点：`Sense` 每机组每 tick 一次视线、`Sight/Link` 每 0.45 s 重画 4 km 盒、`Datalink` 每 tick 大盒、`wire_carries` 每连接全量扫描、`AiPlan`/`Paths.plan`/`FieldNav` 的同步 A* 尖峰 | `docs/draft/complexity_audit.md`（B1、A7、A1、A13、D1–D4） |

---

## 3. 推荐技术路径

下面每条先列**涉及文件**，再列**现有机制**，最后是**推荐方案**与代价。阶段编号（P1…P6）对应 §4。

### 3.1 玩家步兵操控（P1）

**涉及文件**：`Core/World.cs`、`Core/Defs.cs`、`Systems/PlayerInput.cs`、`Systems/Gunnery.cs`、
`Systems/Economy.cs`、`Systems/Mortality.cs`、`Systems/Shop.cs`、`Net/Netcode.cs`、`Net/Server.cs`。

**现有机制**：玩家唯一指针 `Player.mech`；`spawn_mech` 只造机甲；`PlayerInput` 取机甲极速并按 etype
过滤；`Gunnery` 对非机甲是“身体就是枪”的镜像；`Weapons`/`arm_alive` 已经容忍没有 `arm_hp` 的单武器
实体；`Shop.arm_state` 按 `pl.loadout` 取武器。

**推荐方案**：

1. **兵种字段**。`Player` 增 `public int body_etype = Defs.ETYPE_MECH;`，`spawn_mech` 改名
   `spawn_body`（`Core/World.cs:603`）：`spawn_unit(pl.body_etype, faction, x, z, owner: pid,
   weapons: loadout, crew: false, yaw)`，并把 `pl.loadout` 写成该兵种的固定武器
   （步枪兵 `{WID_RIFLE556, WID_NONE}`、反坦克兵 `{WID_RPG, WID_NONE}`）。这样 meta 的 `arms[0]`
   （`Net/Netcode.cs:1004-1015` → `Shop.arm_state`）**无需改动**就能报出单武器的 `wid/mag/reserve`。
2. **`PlayerInput` 去机甲化**（`Systems/PlayerInput.cs:25,31`）：极速改成
   `Defs.UNIT_DEFS[e.uv("etype")[eid]].speed`；删除 etype 过滤，改成“玩家身体是 `moves` 且没有
   `rider` 列”的形态判断（`rider` 在 P2 引入；P1 只需 `e.is_alive(eid)` + `etype != NONE`）。
   其余（`sight_*`、`vel_cmd`、`trigger` 位、`WorkGate.busy`）原样复用：`trigger` 位 0 = 主武器，
   `arm_alive` 对无臂实体返回真（`Core/Combat.cs:257-262`）。
3. **`Gunnery` 加第四路**（`Systems/Gunnery.cs:96-140`）：按组件集分派，不按 etype：
   - 有 `vehicle` → 炮塔（现状）；
   - 有 `arm_hp` → 双臂（现状）；
   - 有 `ai_crew`（**机组**的人：AI 步兵）→ 现状“身体自己瞄，镜像到 `sight`”；
   - **无 `ai_crew` 的 `person`（玩家步兵）** → `yaw` 以 `FOOT_BODY_RATE`（建议 6.0 rad/s，与
     `Integrate.cs:196-207` 的腿转身同量级）追 `sight_yaw`，`pitch` 以 `FOOT_BODY_RATE` 追
     `sight_pitch` 并限位在 `FOOT_PITCH_MIN/MAX`（建议 -0.5 .. 0.7 rad，肩射）。常数放
     `Core/Defs.cs` 的步兵段。
   分派用“有没有 `ai_crew`”是安全的：玩家身体本来就 `crew:false`（`Core/World.cs:603-631`）。
4. **`Locking` 不动**：步兵没有 `beam_tgt`，`Locking.run` 的 `e.has(eid,"beam_tgt")` 直接跳过
   （`Systems/Locking.cs:81`）；反坦克兵的 `WID_RPG` `@lock = 0`（`Core/Defs.cs:604`），本来就不靠锁。
5. **重生与阵亡**：`Player.mech` 复用作“当前身体”；`Economy`/`Mortality` 只把 `spawn_mech` 换成
   `spawn_body`；`spawn_body` 的落点由模式给（§3.9）。
6. **眼高与相机**：`Head.eye_of` 对非机甲取 `height * 0.8`（`Systems/Sight/Head.cs:26-31`），步兵
   1.8 m 即 **1.44 m** 的“眼睛”，服务端的视线判定用的就是这个高度；客户端相机要按身体高度换成同一
   个眼高（现在是 `defs.mech.eye = 5.05 m`），否则玩家看到的与服务器判定的视线不一致。属于 §3.8。

**代价与影响**：无协议变化（玩家步兵仍走 SOFT 行，位置与朝向在行里；hp/武器在 meta 里）。
需要客户端能读“我是不是人”（见 §3.8）。**风险点**：`hp_columns` 对步兵返回 `[hp,0,0,0]`（已验证
`Net/Netcode.cs:266-284`），`hud/status.js` 需按兵种隐藏手臂条；`Shop.quote` 对步兵应拒绝换装
（步兵没有可买武器），或在 UI 上不显示商店面板（§3.9）。

### 3.2 乘车与下车：组件归属与状态机（P2）

**涉及文件**：`Core/Defs.cs`、`Ecs/Components.cs`、`Core/World.cs`、`Systems/Movement/Foot.cs`（不改）、
`Systems/Mortality.cs`、`Systems/PlayerInput.cs`、`Net/Netcode.cs`、`Net/Server.cs`、`Core/Shop.cs`。

**三个候选方案对比**：

| 方案 | 做法 | 优点 | 代价 |
| --- | --- | --- | --- |
| A. 骑手实体常驻（人保留 eid，挂 `rider_on` 列） | 人实体一直在场，位置跟随载具 | 玩家指针不换；血/弹自动保留 | **要改**：`Foot`（不驱动）、`SphereTable`/`Sweep`（不被打，或反过来打）/`FirstHit.Fuse`（近炸引信只认 `person`，会把骑手当目标）、`Sense`（不观测）、`Netcode`（不进行）、`Mortality`（连带死）；且“位置由谁写”多出一个写者，违反“一辆车一份 `pos`”的单一写入者约定（`docs/product/systems/movement.md` §1.1） |
| B. 乘客是载具上的席位数据（**推荐**） | 上车删掉人实体、把记录写进载具列；下车按记录造新人 | 零系统改动：所有系统看不到骑手；死亡、爆炸、快照自然只看载具；与“组件集即类型、状态变化换实体”一致（`docs/dev/ecs.md` §3） | 身体的 id 会变（玩家指针要重指向）；席位容量固定；要写“连带死亡”一段 |
| C. 人在车里但挂在载具的“乘客表”全局字典 | 用 `Dictionary<eid, …>` 存关系 | 不改组件集 | 违反 `AGENTS.md`“决策全部在组件里，不按 eid 建表” |

**推荐方案 B（席位清单）**：

1. **新组件组 `CARRIER_COMPS`**（`Ecs/Components.cs:479-553` 同区），由 `UnitDef.tags` 新增标签
   `"carrier"` 触发（`Core/Defs.cs:1289-1309` 给 APC 加标签；`Core/World.cs:339-371` 加一段
   `if (tags.Contains("carrier")) comps = Components.Cat(comps, CarrierComps);`）。
   列（`APC_SEATS = 10`，与 `Waves.INF_SQUAD` 的 10 人一致，常数放 `Core/Defs.cs` APC 段）：
   ```
   pass_n        u8      已占床位数
   pass_etype    u8[10]  0 = 空（ETYPE_NONE = 0）
   pass_hp       u16[10]
   pass_mag      u16[10]
   pass_ammo     u16[10]
   pass_owner    i16[10] 玩家 pid，-1 为 AI 步兵
   ```
   用 `u8/u16/i16` 数组而不是每席位一套组件：席位是载具的属性，容量固定、数量小，列式存储
   一次绑定即可（与 `ai_tgt[8]`、`weapon[2]` 同写法的数组列，`Ecs/Components.cs:131-145,194-206`）。
2. **上车**（一个服务端函数 `Carrier.board(world, man_eid, carrier_eid)`）：
   - 条件：载具同阵营、有 `carrier` 与空位、人没在车里、距离 ≤ `BOARD_RADIUS`（建议 8 m）、
     载具速度 ≤ `BOARD_MAX_SPEED`（建议 4 m/s，约 APC 极速的 15%）。
   - 动作：找一个空槽写入 `etype/hp/mag/ammo/owner`，`pass_n++`，`ecs.mark_deleted(man_eid)`；
     若 `owner >= 0`（玩家）则 `pl.mech` 暂存，`pl.ride = carrier_eid`（P2 用 `Player.ride` 字段）。
   - 因为删实体在 `commit` 落地（`Core/World.cs:762-767`），同 tick 内 `pass_n > 0` 的载具已进入
     “载人”状态，其他系统在下一 tick 才看不见那个人——安全。
3. **下车**（`Carrier.drop(world, carrier_eid, count, out …)`）：按槽顺序取出，对每个槽在载具
   周围的空地调用 `spawn_unit(etype, carrier.faction, x, z, owner: pass_owner[q], crew: true,
   extra: {"infiltrate", "crew_engage"}, yaw)`，写回 `hp/mag/ammo`（`spawn_unit` 支持 `init` 回调，
   `Core/World.cs:324`，用它覆盖 `hp` 与 `mag/ammo` 列即可）。玩家槽的 `pl.mech` 指向新 eid、
   `pl.ride = -1`。落点搜索复用 `BattleMode`/`Waves.clear_near` 的环形取空地写法（`Waves.cs:227`），
   半径 `DROP_SPOT_R_MIN = 3 m`..`DROP_SPOT_R_MAX = 12 m`，用 0.6 m 半径做 `blocked`/`trunk_blocked`
   与 `slope_along ≤ FOOT_MAX_GRADIENT` 检查。
4. **连带死亡**：`Mortality` 在消灭一台带 `pass_n > 0` 的载具时，对每个槽走一遍步兵阵亡
   （点数/赏金按该兵种 `reward`，玩家槽走 `_plan_respawn`）。这一步与“爆炸/烧毁”同时发生，
   放在 `Mortality` 的同一次判定里，不要另起系统（`docs/dev/pipeline.md` §11：判决只归一个系统）。
   骑手所在载具被击毁时，玩家死亡地点就是载具位置（`death_pos` 沿用 `Mortality` 的算法）。
5. **输入**：`in` 消息加两个瞬时位 `bd`（board，请求上车）与 `dm`（dismount，请求下车）——建议
   放在 `Net/Server.cs:884-913` 的字段表里，语义是**边沿触发**：服务端读到就清零。上车只接受
   “玩家身体在自己 8 m 内最近的一台友方 carrier”；下车只接受“载具速度 ≤ 4 m/s 且周围有空地”，
   否则丢弃请求（不做排队，玩家自然会再按一次）。
6. **上车后玩家能做什么**：按目标玩法，玩家是乘客、载具由 AI 机组开；`PlayerInput` 遇到
   `pl.ride >= 0` 时只写“看向哪”（若允许环视）或全跳过。相机跟随载具。这是 §3.8 的一部分。
7. **`Player.mech` 改名 `Player.body`**（顺带把 meta 的 `"mech"` 改 `"body"`）：
   客户端与服务端同仓同构建，没有版本偏斜，改名只需一次机械替换（`Net/Netcode.cs:1031-1127`、
   `frontend/src/app/game.js:172-176`、`hudstate.js` 等）。**建议与 P2 同时做**，因为从这一刻起
   “mech”这个名字不再诚实；不做的代价是后面每处读代码的人都得先确认它到底是不是机甲。

**代价与影响**：不新增系统；`Mortality`/`Waves._capture` 各加一小段；`Foot`/`Sweep`/`Sense`/`Netcode`
**完全不动**。风险在于“删实体再重建”会消耗 eid（eid 不复用，`Ecs/Ecs.cs:783-802`），
每次上下车多一个 eid；一场战斗每方 60 s 一台 APC × 10 人，12 分钟约 120 个 eid，可忽略。

### 3.3 所有权与指令关系

**现状**：`owner` 列 = 玩家 pid（赏金归属、商店、重生），AI 单位 `-1`。APC 与步兵在战斗里都由
`Waves` 以 `owner = -1` 生成，没有“谁指挥谁”的关系。

**推荐**：

- **载具归 AI 阵营所有**：`owner` 仍为 `-1`，玩家是乘客（`pass_owner = pid`），不是车主。
  好处：载具任务（投送）由 AI 决定，玩家的“指挥”只体现在**请求下车**；击杀载具的赏金归击毁者，
  乘客的阵亡归乘客自己（`last_pid` 走 `Mortality` 的既有路径）。
- **下车后无隶属**：步兵下车即独立单位，带 `infiltrate` 任务标签，各走各的路（或共用一条路线，
  见 §3.5），彼此不跟随。这符合“机组说去哪、机器说怎么去”（`docs/product/systems/ai.md` §1.2），
  也避免引入“编队”这个新概念。
- **玩家下车后同样独立**：玩家自己走，AI 步兵不跟他走。
- **不新增列**：指令关系靠任务组件（载具）+ 标签（步兵）；现在不需要 `leader`/`squad_id`。
  如果以后要“班组跟随”，那是一条独立的产品需求，再加列不迟。

### 3.4 APC 选点下车决策（P3）

**涉及文件**（新增/改动）：`Systems/AI/Strategies/Drop.cs`（新建，常数放文件顶部，符合
`AGENTS.md` §1）、`Systems/AI/Tasks/Tags.cs`（`TaskKind` 与阶段）、`Systems/AI/Tasks/AiTaskExecute.cs`、
`Systems/AI/Nav/AiPlan.cs`、`Systems/AI/Tasks/AiTaskFront.cs` 或新 `AiTaskDrop.cs`、
`Core/World.cs:363-368`（任务列闸门）、`Core/Defs.cs`（`APC_SEATS` 等）。

**现有机制**（全部可复用）：`world.towns` 的 `x/z/radius/tile_*`；`terrain.tile_type/blocked/
trunk_blocked/slope_along/height_at`；`Raid._gradient`（128 m 兵力梯度，按阵营每 tick 缓存一份）；
`Raid.FieldNav`（`open`/`cost`）与 `Raid._astar`；`Raid.plan_to`；`Paths.plan`；`Sight.clear`；
`NavWalk.clear`；`NavProfile.of(etype)`；任务队列/规划/到达/路线下发一整条链。

**推荐方案**：

**任务种类**：在 `Systems/AI/Tasks/Tags.cs:18-25` 增
```csharp
public const byte DELIVER_SQUAD = 5; // carry a squad to a town edge, drop it, then go
```
阶段复用 `PLAN`、`MOVE`，新增 `DROPPING = 10`（放人，`DROP_STAGGER` 逐个出）。完成后
`SUCCEEDED`，载具回到 `AiLane` 或接 `ADVANCE_LEG`。**不复用 `CAPTURE_TOWN`**：载具不该进入
170 m 圈（它一进圈就会自己把城占了，见 §3.6）。

**闸门**：`Core/World.cs:363-368` 现在把 `AI_TASK_COMPS` 只挂给 `arms` 的实体；改成
`arms || 带 "carrier" 标签`，并把 `Components.cs:498-501`、`Core/World.cs:363-367` 的注释与
`AiLane.cs:14,26` 的“只有机甲有任务”说明改掉（`docs/dev` 的“肯定式表述”要求：把旧断言改对，
不留否定句）。

**策略**（`AiTaskDrop.run`，排在 `AiTaskFront` 之前、只对 `carrier` 生效）：若载具 `pass_n > 0`
且手上无任务 → 选城（复用 `Raid.choose_town` 的选法，或“本线最近的敌方/无主城”）→ 入队
`DELIVER_SQUAD`，`limit = DROP_HOLD`（下车后原地等待的时间上限，建议 20 s）。

**选点纯函数** `Drop.choose(world, carrier, town, out int slot)`（只在任务 `PLAN` 阶段调一次）：

1. **候选环**：`DROP_ANGLES = 24`（15° 一格），半径
   `r = max(town.radius * Terrain.TILE, CAPTURE_RADIUS) + DROP_RING_PAD`（`CAPTURE_RADIUS = 170 m`、
   城半径 160–224 m、`DROP_RING_PAD = 45 m`）。候选点 = 城心 + 方向 × r；
   只保留朝**我方来向**的半环（与“城心 → 最近的己方城/基地”向量点积 > 0），避免绕城。
2. **硬过滤**（都是瓦片/采样读取，无 A*）：
   - `terrain.blocked(x,z)` 假、`trunk_blocked(x,z, APC.radius*0.6)` 假；
   - `slope_along` 沿两个方向（朝向与切线）≤ `APC_MAX_GRADIENT`（0.58）；
   - 下车扇面：从候选点沿来向的反方向铺 `DROP_FAN_SPOTS = 10` 个点（半径 3–12 m、±60°），
     每点需 `blocked` 假、`trunk_blocked(0.6)` 假、坡度 ≤ `FOOT_MAX_GRADIENT`（0.80）；够
     `min(pass_n, DROP_FAN_SPOTS)` 个才算合格（不够就把候选点丢掉，步兵没有落点比晚一点投送更糟）；
   - 到城心距离 ≥ `CAPTURE_RADIUS + 5 m`（载具别踩进争夺圈）。
3. **评分**（同一遍循环，全部常数在 `Drop.cs` 顶部）：
   `score = -RISK_W * force(node) - LOS_W * exposure - COVER_W * cover + LEN_W * approach_len / 1000`
   - `force(node)` = `Raid._gradient(world, faction)` 在该 128 m 节点的值（**现成、每 tick 已算**）；
   - `exposure` = 候选点到最近 ≤ `DROP_LOS_RANGE`（建议 800 m）内敌方的 `Sight.clear` 次数
     （每候选至多 `DROP_LOS_CASTS_PER_CAND = 2`，只对短名单做，见下）；
   - `cover` = 候选点 3×3 瓦片窗口里 `TILE_TREE/TILE_FOREST/TILE_BUILDING` 的占比，
     再乘一个“**林缘**”系数：候选格本身不是树、但与树相邻 → ×1.5。这一项直接对应
     “乘客在树林边缘下车”的产品要求，且只需 9 次 `tile_type` 读。
4. **代价控制**（`docs/draft/complexity_audit.md` D1–D4 点名同步 A* 会抽帧）：
   - 24 个候选 → 硬过滤后按 `force + cover` 排前 `DROP_SHORTLIST = 4` → 对这 4 个各花最多 2 次
     `Sight.clear`（共 ≤ 8 次 × 21 µs ≈ 0.17 ms，一次性）；
   - 选第一名后**只调一次** `Raid.plan_to(world, faction, sx, sz, 候选点)`（或 `Paths.plan`）；
     失败就试第二名，至多 `DROP_PLAN_TRIES = 2`；再失败就把任务标 `FAILED` 等 `AI_PLAN_GAP`。
   - 整个决策发生在任务 `PLAN` 阶段（一次下车一次决策），不进每 tick 路径。
5. **停放与下车**：`MOVE` 阶段沿路线开到候选点，`AiMove.publish` 用裸点把 `nav_x/nav_z` 交给
   驾驶员；到达（`AI_LEG_ARRIVE` 或距点 `DROP_ARRIVE = 15 m` 且速度 ≤ `DROP_STOP_SPEED = 2 m/s`）
   后进 `DROPPING`：每 `DROP_STAGGER = 0.25 s` 放一人（10 人 2.5 s），放完 `SUCCEEDED`。
   下车动作本体走 §3.2 的 `Carrier.drop`。
6. **车道波次如何用上**：`Waves._town_waves`（`Waves.cs:286-302`）现在同一拍出一排 10 人与一台
   APC；改法有两种：(a) 那一排人直接装进同拍出的 APC 的席位（`spawn_unit(..., crew:true)` 之后
   调一次 `Carrier.board` 匿名填入 10 个 `owner = -1` 的槽），车上人就不再是场上实体；
   (b) 保留徒步步兵排，APC 只投送自己那份。**推荐 (a)**：一台 APC 装一个班正好是 `APC_SEATS = 10`，
   产品叙述最顺（“60 s 一排人一台车”→“车把人送过去”）。代价：前线的步兵压力变小（人在车里），
   需要战斗实测调 `INF_INTERVAL`/`APC_INTERVAL`（见 §5 风险）。

### 3.5 步兵渗透路线规划（P4）

**涉及文件**：`Systems/AI/Strategies/Drop.cs` 或新 `Systems/AI/Nav/CoverField.cs`（新建）、
`Systems/AI/Behaviors/AiInfiltrate.cs`（新建）、`Systems/AI/Support/Pipeline.cs`（注册行为）、
`Systems/AI/Support/Tags.cs`（新标签 `"infiltrate"`）、`Core/Nav.cs`（若要“一班共用一条路线”）。

**现有机制**：facet 导航网格 + `Paths.plan(Terrain, in NavProfile, …)`（步兵 profile 已可用：
`max_grad = 0.80`、`radius = 0.33`）、`NavWalk.clear`、`Paths` 的 per-crew 卡住重规划、
`Raid.FieldNav` 的代价写法与 `_astar`、`Raid._gradient`、`Sight.clear`、`Drive.legs` 已能让机组
步兵沿 `nav_route` 走（`NavCheck.walk` 12/12 到达）。

**推荐方案**（两层，与破袭同一套路）：

1. **战略层：遮蔽代价网格**（`CoverField : GridNav`，格宽 `INF_CELL = 64 m`，500×500 最坏 6.25 万节点，
   A* 用 `Paths` 式的分帧预算，不在一 tick 里跑完）：
   ```
   cost(n) = clamp(1 + INF_RISK_W * min(INF_RISK_CAP, force(n)) - INF_COVER_W * cover(n),
                   INF_MIN_COST, INF_MAX_COST)
   closed(n) = 瓦片实心占比 ≥ 0.5 或 陡面占比 > 0.25（沿用 FieldNav 的判据）
   ```
   - `force(n)` = `Raid._gradient` 采样（**按距离的三角核，不查视线**，零额外成本）；
   - `cover(n)` = 该 64 m 格里 `TILE_TREE/TILE_FOREST/TILE_BUILDING` 的占比（纯瓦片读）；
   - 建议初值 `INF_RISK_W = 0.35`、`INF_RISK_CAP = 12`（与 `Raid` 同尺度，`Raid.cs:79-88`）、
     `INF_COVER_W = 2.0`、`INF_MIN_COST = 0.35`。含义是：**树与楼比空地便宜，兵力比空地贵**——
     与 `Raid` 的 `WOOD_COST = +8`（机甲绕着树走）正好相反，因为步兵在树里是躲藏不是绕路。
2. **战术层**：战略 A* 到城心外 `INF_HANDOVER = 128 m`（一个战略格）后，用
   `Paths.plan(terrain, NavProfile.of(ETYPE_INF_RIFLE), …)` 补完最后一段到圈内集结点
   （`CAPTURE_RADIUS - 30 m`），再用 `NavWalk.clear` 拉直（`Paths.straighten`）。
3. **精度升级（可与第一版并行，也可后置）**：把 `force(n)` 换成**视线暴露**
   `Exposure.field(world, faction, town)`——只在城周围 1 km 盒（8×8 = 64 个 128 m 节点）上，对每个
   节点数“有多少敌方眼睛真正看得见这里的 1.7 m 眼高”，每节点至多 `EXPOSURE_CASTS = 4` 次
   `Sight.clear`，并用静态预算 `EXPOSURE_BUDGET = 24 次/秒` 摊到多 tick（照 `Paths.NODES_PER_TICK`
   的写法）。这一层才是真正的“山丘背面 / 楼影”，第一层的 `force` 只是距离衰减。
4. **谁算这条路**：
   - **一个班共用一条路线**：APC 在 `DROPPING` 前（或同一次 `Drop.choose`）把路线 `Nav.add` 进
     `world.routes`，下车时把路线 id 写进每个步兵的 `nav_route`、`path_i = 0`。
     10 人 1 条路线而不是 10 条（审计已指出 `Paths` 的重规划开销是热点，B5/D5）。
   - **步兵行为**（`AiInfiltrate`，只对带 `"infiltrate"` 标签、且没有 `ai_task_kind` 的行生效）：
     `MOVE` 期沿 `nav_route` 走（`Drive.legs` 已会跟路线，`Drive.cs:57-100`）；进入
     `CAPTURE_RADIUS - 20 m` 后改为“就地找遮蔽站住”（在 12 m 内取一个 `cover` 最高、
     坡 ≤ `FOOT_MAX_GRADIENT` 的点，写 `nav_x/nav_z` 且 `nav_speed = 0`），停下后交回 `AiFire`
     照常射击。**不进任务层**：步兵没有 `AI_TASK_COMPS`（10× 的数量，审计 B1 已提示每机组每 tick
     一次视线的成本），用一个行为槽比给每个人排队列便宜得多。
   - **玩家步兵不自动走**：玩家自己控制；如果以后要给指引，只需把小地图上的目标城高亮
     （`towns` 已在 meta 里）。
5. **路线失效**：`Paths` 的卡住重规划（`_watch`/`_ask`，`Paths.cs:155-260`）对步兵本来就有
   `RETRY_FOOT = 15 s`；行为层在 `nav_route` 被回收（`Nav.get == null`）时退化成“直着走向目标
   城心”（`nav_route = -1`），与 `AiNavigate` 的兜底一致。

### 3.6 占镇规则适配步兵（P5，需要产品决策）

**现状**（`docs/product/rules/map.md` §1.7、`docs/product/modes/battle.md` §1.7、`Waves.cs:84-144`）：
170 m 圈里只按“站着的 `combat` 单位”判，1 个单位站 9 s 就拿城。步兵天然算数，**所以玩家步兵
现在就能占镇，零改动**。

三种方案：

| 方案 | 规则 | 代码改动 | 连锁影响 |
| --- | --- | --- | --- |
| **A（推荐，先做）** | 不改：任何战斗单位都占圈 | 无 | 玩家步兵立刻能占镇；APC 依靠 `Drop` 的“不进圈”约束而不是规则约束自己不进圈；破袭队照旧 |
| B | **只有步兵能累积进度**；载具/机甲在圈内只“争夺”不推进 | `Waves.CaptureColumns` 迭代时按 `g.has("person")` 分两桶（`Waves.cs:92-144`）；文档改 `rules/map.md` §1.7 与 `modes/battle.md` §1.7/§2 | **破袭队（机甲）从此占不了城**：`AiTaskRaid` 的 `CAPTURE_TOWN` 与 `Raid._pick_town`/`plan_to` 必须改成“投送步兵的破袭队”，`RAID_SIZE`、`RAID_HOLD`、破袭队的编成（谁生谁）全要重写；`AiTaskExecute.capture` 对机甲永远 `CAPTURING` 失败 |
| C | 加权：步兵 1.0/s、载具 0（只争夺），破袭队改带步兵 | 同 B + `CAPTURE_TIME / n` 的多人加速项 | 同 B，外加一条新数值（几个人满速） |

**推荐**：P5 采用 **A**，把 B/C 写成一条显式的产品决策留给用户/产品页，并在文档里承认“现在是
任何战斗单位都能占镇”这一事实（`rules/map.md` §1.7 已经这么写了）。如果用 B，建议拆成两个
独立的迭代：先“载具不能占圈”（只改 `Waves._capture` 的一个桶，破袭仍是机甲，但破袭要靠走到
城心 150 m 内的**圈外**不能占 → 那也不行……所以 B 与破袭重做必须同一迭代，不能拆）。

**顺带要做的适配**（无论 A/B/C）：

- **载具不能占圈**这件事在玩法上仍然值得一个软约束：`Drop.choose` 的硬过滤里“候选点 ≥
  `CAPTURE_RADIUS + 5 m`”就是它；把这条写进 `rules/map.md` §1.7 的边界（“APC 下车点永远在
  争夺圈外”）即可，不必动占镇代码。
- **性能**：`Waves._capture` 现在是 O(所有 `combat` 行 × 28 城)。徒步步兵排从“场上 10 实体”
  变成“车上 10 条记录”后，这个数**反而下降**；若采用 B，需要按 `person` 分桶，成本不变。
- **统计**：步兵死亡既无击杀流也无击杀数（`KillFeed.cs:50,151`、`Mortality.cs:168-173`）。
  建议：**击杀数与分数照常计入**（`pl.kills`/`score`，不区分兵种）；**击杀流只播报与玩家有关的
  步兵击杀**（杀手或死者是玩家），否则一排 10 人会把播报刷屏。这是产品文案层面的取舍（§7）。

### 3.7 网络同步与快照（P6，可与 P1 合并的最小版）

**结论：第一版不改任何行格式**，只加 meta 字段；`ROW_MAN` 作为可选的第二步。

| 需求 | 最小方案 | 可选方案 |
| --- | --- | --- |
| 玩家自己的步兵位置/朝向 | SOFT 行已有 `etype/faction/pos/yaw`（`Net/Netcode.cs:950-957`） | — |
| 玩家自己的 hp/武器/弹匣/备弹 | meta 已有：`["hp"]`（`hp_columns` 对无臂实体给出 `[hp,0,0,0]`）、`["arms"][0]`（`Shop.arm_state` 按 `pl.loadout` 生成 `wid`，`mag/ammo` 读行的列） | `ROW_MAN`（见下） |
| 乘客状态 | meta 加 `["ride"] = carrier eid or -1`、`["ride_seats"] = [n, APC_SEATS]`；相机跟 `meta.ride` | — |
| 其他玩家看到 APC 里的 10 个人 | 不需要：人在车里没有实体，看不到 | 给 `ROW_VEHICLE` 加一个 `pass_n` 字节（52→53 B，`tests/cases/wire.json` 要重生成） |
| 其他玩家看到场上的步兵 | 已有 SOFT 行 | — |
| 其他玩家打步兵（瞄准框/血条） | 现在 `hud/aim.md` 本来就不给步兵画载具框 | `ROW_MAN` 带 hp |

**`ROW_MAN` 的代价（如果要做）**：新增第 6 个行类别（`ROWS = 5 → 6`，头部 8 个 u16 槽还有 3 个空位，
`Net/Netcode.cs:709`），字段建议 `{etype, faction, pos(3), yaw, hp, weapon, mag, ammo, vel(3)?}` 约
30–34 B（软目标 22 B）；所有步兵（战斗里每城一排 10 人 × 前线城）从 22 B 涨到 ~32 B，必须重新测
`--check net --minutes 30 --from 8` 与 `--check tiers`；`class_of`（`Net/Netcode.cs:538-546`）与
`frontend/src/net/rows.js:44-135`、`tests/cases/wire.json` 同步改。**建议：等 B 方案（只有步兵
占镇）确定后再评估**——只有人到场才算数时，客户端本来就要更好地画步兵。

**客户端解码与渲染**：`EMIT` 已覆盖 etype 1/2（`frontend/src/scene/index.js:26-34`），步兵模型
`frontend/src/scene/units/infantry.js` 已存在；**渲染不需要新代码**，只需要相机/准星/HUD 换到
“人体视角”（§3.8）。

### 3.8 HUD、输入与相机（P1 最小版 + P2 乘车版）

**涉及文件**：`frontend/src/app/{game.js,frame.js,state/hudstate.js,systems/camera.js,systems/aim.js,
systems/lead.js}`、`frontend/src/hud/{overlays.js,status.js,reticle.js}`、`frontend/src/input/*`、
`frontend/src/net/view.js`。

| 现有假设（机甲） | 位置 | 步兵形态 |
| --- | --- | --- |
| 眼高固定 `defs.mech.eye = 5.05` | `app/systems/camera.js:17-94`、`app/systems/aim.js` | 按身体的 `UnitDef.height * 0.8`（步兵 1.8 m → 1.44 m，与 `Head.eye_of` 同值）；第三人称偏移同比例缩 |
| 两臂面板、左右扳机、`e.weapon[arm]`、`e.mag/e.ammo[arm]`、`e.hp[2..3]` | `hud/overlays.js:32-83` | 单武器：只画 arm 0（meta `arms[0]`）；右键无武器 |
| 四个模块条（底盘/躯干/左臂/右臂） | `hud/status.js:66-95` | 只有一条（底盘/生命），`meta.hp[0]` |
| 倍率四档 + 调零八格 | `hud/overlays.js:132-152`、`controls.md` §3 | 步兵无瞄具、无调零：整行隐藏 |
| 炮口/枪口几何 `defs.mech.muzzles[2|3]`、`reach` | `app/systems/aim.js`、`systems/lead.js:56,170` | 单枪口：身体位置 + `eye/2` 高度，前向 0.6 m（或复用 `Weapons.aim_of` 的步兵分支 `Weapons.cs:44-78`） |
| 弹道预瞄用机甲炮速与眼高 | `app/systems/lead.js` | 用该兵种 `wid` 的 `vel`/`g`（客户端已有 `defs.weapons`） |
| `meta.mech` 是“我的身体”；`game.js:172-176` 用 `net.entities.get(meta.mech)` | `app/game.js:172-176`、`hudstate.js:40-95` | 改名 `meta.body`（§3.2 第 7 条），并加 `meta.body_kind`（`"mech"`/`"person"`）让 HUD 一处分支 |
| 小地图：己方单位/城镇，不区分兵种 | `hud/` 小地图 | 无需改；乘客在 `meta.ride` 时相机跟载具 |
| 输入：WASD 按车体坐标、鼠标写 `sight`、滚轮倍率、Q 烟幕 | `app/frame.js:82-135`、`input/sight.js:69-84` | 步兵：WASD 按身体朝向；**新键 `F` 上车 / `G` 下车**（`in` 消息的 `bd`/`dm` 位）；无倍率/调零；烟幕看 §7 未决问题 3 |
| `ownEntity()` 画自己的机体，无瞄具头 | `scene/index.js:15-16` | 步兵：第一人称/越肩相机；自己模型可隐藏或画腿 |

**乘车时的 HUD**：`meta.ride >= 0` 时，相机跟随载具（第三人称/车载视角），HUD 显示
`RIDING APC · seats n/10`，隐藏武器面板；不接收移动与扳机输入（`PlayerInput` 跳过），
上/下车键仍有效。

### 3.9 经济、重生与统计（P1/P2/P5）

| 问题 | 现状 | 推荐 |
| --- | --- | --- |
| 步兵玩家的出生/重生落点 | `spawn_mech` → `mode.mech_spawn`（战斗模式：己方前线城 40–70 m 环或基地 70–130 m 环，`BattleMode.cs:80-100`） | `Mode.mech_spawn` 改名 `body_spawn`；步兵玩家的落点规则：**先找己方前线城内/圈外有座位的 APC 上一个空位**（`APC_SEATS` 有空），没有就按徒步步兵落在同一环上。这样步兵玩家不必从基地徒步 3 km（5.5 m/s 走 1 km ≈ 3 分钟） |
| 重生等待 | 按死亡点到敌基地距离插值 1.5–20 s（`BattleMode.cs:122-130`） | 沿用，不区分兵种 |
| 商店/整备 | `Shop` 只操作机甲（`Core/Shop.cs:125-127` 的 “NO MECH”）；整备作业挂在 `pl.mech` | 步兵没有可买武器（`cost = -1`）：`Shop.quote` 对 `body_etype != ETYPE_MECH` 返回“无（步兵不换装）”；`Rearm` 沿用“身体死了/没有身体就取消作业”的既有分支 |
| 烟幕 | `Smoke` 用 `pl.smoke_charges` / `smoke_q`（`Systems/Smoke.cs:41`） | 步兵没有烟幕发射器（`UNIT_COMPS` 里没有 smoke 列），`PlayerInput` 对步兵忽略 `q`；或产品决定给一个手投烟幕（新武器/新列） |
| 收入 | 100$/60 s + 赏金 | 沿用；步兵击杀赏金 20/40 已存在（`Defs.cs:1270,1283`） |
| 击杀流/统计 | 步兵死亡无播报、不计击杀数，钱照付（`KillFeed.cs:50,151`、`Mortality.cs:168-173`） | `pl.kills`/`pl.deaths` **计入**；击杀流**只播与玩家有关的一行**（杀手或死者是玩家），避免一排 10 人刷屏 |
| 重生装备 | 重置为 `DEFAULT_LOADOUT` 且烟幕补满（`World.cs:603-613`） | 步兵重生：`pl.loadout = {兵种固定枪, WID_NONE}`，`body_etype` 不变（除非玩家在大厅重新选） |

### 3.10 文档归属（实施时必须落的页）

| 页面 | 章节（行号） | 要写的内容 |
| --- | --- | --- |
| `docs/product/controls.md` | §1 键位总表 `:10-29`、§2 视角、§3 缩放、§4 扳机 `:52-60` | 上/下车键、步兵视角（无倍率/调零）、单扳机、步兵走速 |
| `docs/product/rules/units.md` | §2.1 单位表 `:39-63`、§3 边界 `:189-205` | 步兵 10 hp/速度/无告警盘/无数据链（已有）；玩家步兵的说明；“步兵不会被锁/不给瞄准框” |
| `docs/product/rules/map.md` | §1.7 据点与争夺圈 `:108-120`、§3 边界 `:158-175` | 若选 B：只有步兵推进度；`APC 下车点在圈外` |
| `docs/product/modes/battle.md` | §1.4 增援 `:53-67`、§1.7 占领 `:132-147`、§2 数值 `:171-191`、§3 边界 `:192-205` | APC 载一个班、投送规则、下车点数值、占镇权（A/B）、破袭是否改组成步兵 |
| `docs/product/modes/range.md` | §1.3/§1.5、§2 数值 | 步兵靶与 APC 靶用于测投送与渗透；可新增一个“可搭乘的友方 APC”场景 |
| `docs/product/systems/ai.md` | §1.9 任务层 `:218-251`、§1.10–1.12、§1.14 流水线位置 `:333-380`、§2.4 数值 `:436-459` | 新任务 `DELIVER_SQUAD`（含 `DROPPING`）、`Drop.choose` 的候选环/过滤/评分/常数、`CoverField` 权重、`AiInfiltrate` 行为 |
| `docs/product/systems/movement.md` | §1.1 一个位置一个速度 `:15-30`、§1.6 轮式 `:70-78`、§2.5/§2.6 常数 `:173-200` | “乘客没有位置”：人在车里不是实体，位置唯一属于载具；上下车的到达半径/速度阈值 |
| `docs/product/systems/sight.md` | §1.2–1.3 地形与树冠 `:19-46`、§1.6 表 `:76-90`、§2 常数 `:98-110` | 步兵眼高 `height * 0.8` 的视线（若新检查用到）；林缘/楼影作为遮蔽的判定方式 |
| `docs/product/systems/net.md` | 行类别/行宽、meta 字段表 | 若加 `ROW_MAN` 或 `meta.ride`/`meta.body` 的字段说明 |
| `docs/product/hud/{hud,aim,panels,messages,lobby}.md` | `hud.md` §2 `:30-44`、§5 `:69-77`、§6 `:78-101`、§10 `:147-162`；`aim.md` §1 `:12-22`、§4 `:51-72`；`panels.md`:`12-78`；`messages.md` §4 `:49-70`；`lobby.md` `:53-65` | 步兵 HUD（单武器、单条生命、无倍率/调零）、乘车提示、步兵击杀播报、大厅选步兵（若做） |
| `docs/product/rules/spawn.md` | §1.4 `:58-74`、§1.5 `:75-82`、§2 `:83-94` | 步兵玩家的重生落点（先抢座位，其次徒步）、“每条命都是标准机”改为按兵种 |
| `docs/product/rules/economy.md` | §2.2 价格 `:40-63`、§3 边界 `:79-105` | 步兵无换装/无整备、步兵击杀赏金与玩家的口径 |
| `docs/dev/checks.md` | §3 检查表 `:96-108`、读数 | 新检查 `carrier`/`drop`/`infiltrate` 的读数 |
| `docs/product/CHANGELOG.md` 与 `MechServer.csproj` `<Version>` | 顶部 / `<Version>1.55.3</Version>` | 每个面向产品的阶段改版时按 `AGENTS.md` §1 更新（新功能第二位递增） |

---

## 4. 分阶段实施顺序与工作项拆分

顺序的原则：**先让玩家能站在战场上（P1），再让他上车（P2），再让车会选点（P3），再让人会藏
（P4），最后才碰占镇规则与统计数据（P5）与网络/客户端的可选项（P6）。** 每个阶段的产物都能单独
在靶场/检查里看见。

| 阶段 | 目标 | 主要改动 | 新增/回归检查 |
| --- | --- | --- | --- |
| **P0 规则定稿（0.5 天，纯文档）** | 定 `body_etype` 选择方式、占镇 A/B/C、步兵重生落点、烟幕、击杀播报口径 | 仅 `docs/product/` 草稿与本节结论；不改代码 | — |
| **P1 玩家步兵操控** | 玩家能出生为步枪兵/反坦克兵、走、瞄、开火、死、重生；HUD 单武器、相机眼高 | `Player.body_etype`、`spawn_body`、`PlayerInput`、`Gunnery` 人形分支、`Economy`/`Mortality`、`Netcode` meta `body_kind`、客户端相机/HUD/准星（§3.1/§3.8 最小版） | 新 `--check foot`（脚本玩家步兵 100 m 移动时间/开火命中口径）；`--check range`、`--check fcs`、`tests` 回归 |
| **P2 席位与上下车** | 玩家能上/下一台友方 APC；乘客随载具移动；载具被毁乘客同死 | `CARRIER_COMPS`、`APC_SEATS`、`Carrier.board/drop`、`in` 消息 `bd`/`dm`、`Player.ride`、meta `ride`、`Mortality` 连带死亡、`Player.mech→body` 与 meta `mech→body` 改名、相机跟随 | 新 `--check carrier`（脚本：10 人上车 → 载具开 500 m → 下车 → 10 人的 hp/弹匣/位置；载具被击毁 → 10 人死亡、玩家重生）；`--check range` 回归 |
| **P3 APC 投送任务** | APC 自己接任务、选点、开到、放人；波次里的 APC 装一个班 | `TaskKind.DELIVER_SQUAD`、`AiTaskDrop` 策略、`Drop.choose`、任务列闸门 `arms‖carrier`、`AiPlan`/`AiTaskExecute` 新阶段、`Waves._town_waves` 装人（§3.4） | 新 `--check drop`（对全部 28 座城跑选点：每城的候选数、硬过滤通过率、选中点离城距离/遮蔽占比/兵力梯度、决策耗时 ms；再放 2 台 APC 实跑 3 座城，读数“下车点距城心 / 到达时间 / 下车人数”）；`--check supply`、`--check stuck`、`--check battle` 回归 |
| **P4 步兵渗透** | 下车后的班沿遮蔽路线进圈并站住；不穿开阔地 | `CoverField`（64 m 网格 + 分帧 A*）、`AiInfiltrate` 行为、`Drop` 下发共用路线、`Pipeline` 注册（§3.5） | 新 `--check infiltrate`（对 N 座城比较“直线路线 / 遮蔽路线”的累计距离、暴露时长（用 `Sight.clear` 从若干假想敌方眼位采样）、进圈时间；并核对 10 人全部进圈 ≤ 时间上限）；`--check nav`、`--check stuck` 回归 |
| **P5 占镇规则与统计** | 按 P0 决定改占镇（A：无改动 / B：只认 `person`，并重做破袭编成）；步兵击杀进统计 | `Waves._capture` 分桶（若 B）、`Raid`/`AiTaskRaid` 改组（若 B）、`KillFeed`/`Mortality` 玩家相关步兵播报与计数、`Waves._town_waves` 数值微调（§3.6/§3.9） | `--check battle --minutes 12`（每方城镇占领数、步兵/APC 存量、TPS 与 tick 开销）、`--check supply`、`--check stuck`、`--check range` |
| **P6 网络与客户端可选项** | `ROW_MAN` 行类别或维持 meta-only；乘车提示、小地图、击中标示 | `Net/Netcode.cs` 行类别与 `class_of`、`frontend/src/net/rows.js`、`planes`/HUD、`tests/cases/wire.json` 重生成（§3.7/§3.8） | `--check wire --dump tests/cases/wire.json`、`tests`、`--check net --minutes 30 --from 8`、`--check tiers` |

**建议的 WI 序号**（供调度器拆分，粒度与仓库既有工作项相当）：

1. `P0` 规则决策记录（只改 `docs/product/` 草稿/本报告附注）。
2. `P1a` 服务器：`Player.body_etype` + `spawn_body` + `PlayerInput`/`Gunnery` 人形分支。
3. `P1b` 客户端：步兵相机/准星/单武器 HUD/模块条（`meta.body_kind`）。
4. `P1c` `--check foot` 与 `--check range` 回归 + 产品文档与版本号（`docs/product/` 三页 + CHANGELOG + 版本第二位）。
5. `P2a` 服务器：`CARRIER_COMPS` + `Carrier.board/drop` + `in` 的 `bd`/`dm` + `Mortality` 连带死亡 + `Player.mech→body` 改名（含 meta/客户端）。
6. `P2b` `--check carrier` + 文档/版本。
7. `P3a` `DELIVER_SQUAD` 任务 + `Drop.choose` + 闸门（服务器）。
8. `P3b` `Waves` 装人 + `--check drop` + 文档/版本。
9. `P4a` `CoverField` + `AiInfiltrate` + 共用路线（服务器）。
10. `P4b` `--check infiltrate` + 文档/版本。
11. `P5` 占镇决策落地（A 仅文档结论；B 另拆 2 个 WI：`Waves` + `Raid` 编成）+ 统计 + `--check battle`。
12. `P6`（可选）`ROW_MAN` + 客户端；`--check wire`/`net`/`tiers`。

---

## 5. 风险与取舍

| 风险 | 说明 | 缓解 |
| --- | --- | --- |
| **破袭玩法被占镇规则打断** | 若采用 B（只认步兵），`Raid`/`AiTaskRaid` 的机甲破袭队永远占不了城；`RAID_SIZE/RAID_HOLD/_pick_town/plan_to` 全要重写 | P0 先定；P5 单独迭代；在 P0 里给出“破袭队改成载步兵的 APC”还是“破袭保留机甲占城例外”的结论 |
| **一排步兵藏进车里，前线压力下降** | `Waves._town_waves` 每 60 s 出 10 人 + 1 车；改成装车后场上少 10 个射击者 | `--check battle` 实测每方前线城镇数与波次；必要时调 `INF_INTERVAL`/`APC_INTERVAL`（都是 `Waves.cs` 顶部常数） |
| **`Sight.clear`/`Terrain.los` 预算被打爆** | 现有调用者已把 `Sense`/`Datalink`/`wire_carries` 推到热点（审计 B1/A1/A13）；任何“每候选多次视线”都会成倍放大 | `Drop.choose` 的短名单（≤4 候选、≤8 次判定、每次决策一次）；`CoverField` 第一版不查视线；`Exposure.field` 走静态预算摊到多 tick |
| **同步 A* 抽帧** | `Raid.plan_to`、`Paths.plan`、`FieldNav` 都是同步跑完（审计 D1–D4）；投送给每台 APC 一次 | 选点只做一次 `plan_to`，失败重试 ≤ 2；`CoverField` 用 `Paths` 式分帧预算；`MECH_PERF=1 --check battle` 看 `cost ms/tick` 排名 |
| **eid 涨得快** | 上下车删/造实体；eid 不复用（`Ecs/Ecs.cs:783-802`），`e.alive.Length` 是整局高水位 | 量级小（每方 10 人 × 每 60 s 一台 APC ≈ 12 min 120 个）；`--check stuck` 与 `--check battle` 的实体普查可核 |
| **玩家上车后“无事可做”** | 乘客不能开火/不能指挥，只能看；体验上可能空窗（APC 从城镇开到下一个城可能 30–60 s） | P0 决定是否给“请求下车”（已设计，`dm` 键，速度 ≤ 4 m/s 才允许）；`--check battle`/试玩后调 `Drop` 目标城选择（优先最近的敌城） |
| **客户端假设机甲的地方比预想多** | 相机、预瞄、HUD、准星、商店面板、小地图 | P1b 单独一个 WI，逐处按 §3.8 的表改；先让 `--check range` 与手测过，再动 P2 |
| **`Player.mech` 改名波及面** | meta 的 `"mech"`、客户端 `meta.mech`/`ownEntity`、商店、重生、Locking、Smoke、Rearm | 与 P2 同一个 WI 做（同仓同构建，无版本偏斜）；改名后 `grep -n "pl.mech"` 应为空 |
| **乘客席位容量与编成不一致** | `INF_SQUAD` 10 人 = `APC_SEATS` 10；若将来改 `INF_SQUAD`，两个常数会漂 | 在 `Waves` 用 `APC_SEATS` 断言/截断；`--check carrier` 读数含 `pass_n/APC_SEATS` |
| **步兵 10 hp 一击死** | 玩家步兵在开阔地几乎必死（12.7 mm 一发、5.56 三发），体验可能太脆 | 这是既有数值（`docs/product/rules/units.md` §2.1 已写明理由），不改；靠“沿遮蔽走 + 乘车投送”而不是加血来活；实测后再议 |
| **占镇 A 方案下 APC 仍可独自占城** | 规则上 APC 进圈 9 s 就占城，玩家的步兵不是必须的 | 用 `Drop` 的“候选点 ≥ 圈外 5 m”软约束 + 下车后 APC 立即离开（`DELIVER_SQUAD` 完成即走）避免；若要硬约束，走 B |

---

## 6. 验证方式

**测试顺序（`AGENTS.md` §2、`docs/dev/checks.md` §4）**：先在靶场粗测（`./dev.sh range`，控制台
`debug_spawn` 造友方 APC/步兵），再上 harness，最后才战斗模式。

**新增检查**（`Program.cs:70-96` 各加一条；每个 `static int run()` 以 `ecs.validate()` 收尾，
返回码即判决；读数只作量级参照，不做基线差分）：

| 检查 | 场景 | 读数（打印） | 判据 |
| --- | --- | --- | --- |
| `--check foot` | `World(seed:7, mode:"range")` + 一名脚本玩家步兵（`Check.Pilot`），设置 `pl.body_etype = ETYPE_INF_RIFLE` | 100 m 直线行走时间/平均速度（对比 `UnitDef.speed 5.5`）；对 6 名步兵靶开火 30 s 的命中数与耗弹；`sight` 与 `yaw` 的滞后角 | 走速误差 ≤ 5%；开火产生 `shot` 事件；`ecs.validate()` 绿 |
| `--check carrier` | range，1 台友方 APC + 10 名步枪兵（含 1 名脚本玩家） | 上车耗时；载具 500 m 行驶；下车 10 人的重构 hp/弹匣/位置；载具被 `Check.Round` 击毁后 10 人阵亡且玩家进入重生倒计时 | 10/10 上下车；hp/弹匣与上车前一致；阵亡数 10；无越界 |
| `--check drop` | 战斗图（`Terrain.generate(11)`），对 28 座城各跑一次 `Drop.choose`；再放 2 台 `carrier` APC + 各 10 人实跑 3 座城 | 每城：候选数、硬过滤通过数、选中点离城心距离、遮蔽占比、兵力梯度、决策耗时 ms；实跑：下车点距城心、从出生到下车的时间、下车人数 | 28/28 城有解；选中点全部在圈外且 ≥ 170 m；决策单次 ≤ 1 ms（量级）；实跑下车人数 = 10 |
| `--check infiltrate` | 同 `drop` 选出的下车点，放 10 名 `infiltrate` 步兵；对照组直走向城心 | 累计路程、从若干敌方假想眼位（`Sight.clear`）采样的“暴露秒数”、进圈时间 | 遮蔽路线暴露秒数 < 直走路线（比例打印）；10/10 在时间上限内进圈 |
| `--check capture`（若 P5 选 B） | 一座中立城：① 1 台 APC 在圈内 10 s；② 1 名步枪兵在圈内 10 s；③ 各 1 台/1 人同在 10 s | `town.owner`/`progress` 的变化 | ① 不推进、记为争夺；② 9 s 占下；③ 冻结回退 |

**既有检查的回归门槛**：`--check range`、`--check nav`、`--check supply`、`--check stuck`、
`--check battle --minutes 12`、`--check wire --minutes 1`（若动行格式则先 `--dump` 重生成）、
`MECH_PERF=1 --check battle --minutes 12`（看 `cost ms/tick` 前八名里 `Paths`/`Sense`/`Waves._capture`
有没有抬头）、`--check net --minutes 30 --from 8` 与 `--check tiers`（若动快照）；
`./run_tests.sh cs|js|compare` 全绿；前端改动后 `./npm.sh run build` 与 `./dotnet.sh build` 零警告。

**双端契约**：本方案不改 fcs/height；若 P6 动行格式，`tests/cases/wire.json` 由
`--check wire --dump tests/cases/wire.json` 重生成，并在 PR 里贴新行宽（`frontend/src/net/rows.js`
同时改）。若以后 `Drop.choose` 的评分需要客户端镜像（例如小地图画下车点），才需要新的
`tests/cases/drop.json` 与 `tests/frontend/<feature>/*.test.mjs`（照 `height.json` 的写法：
`tests/backend/HeightTests.cs` + `tests/frontend/height/height.test.mjs` + `tol.mjs`/`MiniTest.Tol`
两边同值）。

**手动验收（靶场）**：`./dev.sh range` 后在大厅选 RED、控制台
`debug_spawn etype 3`（APC，`docs/dev/checks.md:344`）与 `debug_spawn etype 1`（步枪兵），
用 `g.input` 走进 8 m、按上/下车键、观察相机与 HUD（配方见 `docs/dev/browser.md`）。

---

## 7. 未决问题（需要产品决策，不阻塞 P1）

1. **玩家如何成为步兵**：大厅 `DEPLOY` 前可选兵种（新 UI，`hud/lobby.md` §5）、还是玩家永远是
   机甲、步兵只是“可下车”的状态？本报告按“可选兵种（默认仍机甲）”写，成本最低、回滚最容易。
2. **占镇权限**：§3.6 的 A/B/C。推荐先 A，把 B 作为独立决策。
3. **步兵有没有烟幕**：机甲有烟幕发射器（`Smoke.cs:41`）；步兵没有对应装备。建议 P1 无烟幕。
4. **步兵运动手感**：现在“指令即速度”（零加速、零惯性，`Foot.cs:15-31`）。要不要给玩家步兵
   加速度/减速常数（`FOOT_ACCEL`/`FOOT_BRAKE`）？建议先原样，试玩后再定。
5. **上/下车键位与触发方式**：本报告建议 `F`/`G` 瞬时请求、服务端校验（8 m / 4 m/s / 有空位）。
6. **玩家下车后 AI 步兵是否跟随玩家**：本报告按“不跟随”设计（无编队概念）。
7. **步兵击杀播报**：只播与玩家有关的（推荐）还是全播（会刷屏）？击杀数与分数是否照计（推荐计）。
8. **破袭队是否改组成“载步兵的 APC”**：只在选 B 时需要；与 §3.6 同一决策。
9. **`Player.mech`/`meta.mech` 是否改名 `body`**：推荐在 P2 同步改，代价是一次机械替换；
   不改则后续每处都要先确认它是不是机甲。
10. **`ROW_MAN` 要不要做**：若 B 方案（只有步兵占镇）落地，或要给步兵画血条/瞄准框，就做；
    否则维持 meta-only。

---

## 8. 附录：关键文件与行号索引

**单位与组件**：`Core/Defs.cs:63-72`（etype）、`:1206-1240`（`UnitDef`）、`:1252-1310`（步兵/APC）、
`:1499-1503`（坡度）、`:1517-1556`（APC 常数）；`Ecs/Components.cs:479-553`（组件组）、
`Core/World.cs:324-470`（`spawn_unit`）、`:603-631`（`spawn_mech`）。

**玩家链路**：`Core/World.cs:9-69`（`Player`）、`:202-302`（`_build_pipeline`）；
`Systems/PlayerInput.cs:17-63`；`Systems/Gunnery.cs:50-73,96-140`；`Systems/Weapons.cs:44-52,422-497`；
`Systems/Locking.cs:66-92`；`Systems/Rearm.cs:22-49`；`Systems/Economy.cs:19-33`；
`Systems/Mortality.cs:168-193`；`Net/Server.cs:884-945`（`in`/`join`）。

**运动**：`Systems/Movement/Support/Integrate.cs:53-55,196-207`；`Foot.cs:15-31`；`Vehicle.cs:22-50`；
`Support/Drive.cs:57-100`；`AI/Nav/NavMesh.cs:28-87`。

**AI**：`Systems/AI/Tasks/Tags.cs:18-44`；`AiTaskQueue.cs:32-172`；`AiTaskFront.cs:39`；
`AiTaskRaid.cs:33`；`AiTaskExecute.cs:129-210`；`AiPlan.cs:29-140`；`AiNavigate.cs:81-110`；
`Behaviors/AiMove.cs:105-127,171-180`；`Behaviors/AiLane.cs:14-77`；`Support/WorkGate.cs:19-23`；
`Strategies/Raid.cs:57-112,230-251,314-505,652`；`AI/EngageFoot.cs:22-68`；`AI/Sense.cs:181-234`。

**地形/遮蔽/导航**：`Core/Terrain.cs:36-54,111-126,435-622,1206,1579-1660,2285-2354,2710-2776`；
`Systems/Sight.cs:26-44`；`Systems/AI/Nav/Paths.cs:49,155-293,351-396`；`Core/Nav.cs:18-192`。

**占镇/波次**：`Modes/Battle/Waves.cs:21-37,84-144,146-225,227-345`；`Modes/Battle/BattleMode.cs:45-165`；
`Modes/Range/{RangeMode,Targets,Bunkers,Interceptor}.cs`。

**网络/客户端**：`Net/Netcode.cs:62-70,266-284,476-605,535-560,648-760,797-957,1004-1152`；
`Net/Server.cs:318,618`；`frontend/src/net/rows.js:44-135`；`frontend/src/scene/index.js:15-42`；
`frontend/src/app/{game.js:172-176,frame.js:82-135,systems/camera.js,systems/aim.js,systems/lead.js}`；
`frontend/src/hud/{overlays.js:32-83,132-152,status.js:66-95,reticle.js}`。

**验证**：`Program.cs:26-96`；`Harness/{Check,NavCheck,TerrainCheck,SupplyCheck,StuckCheck}.cs`；
`docs/dev/checks.md:79-108,313-324`；`tests/cases/*.json`；`run_tests.sh`。
