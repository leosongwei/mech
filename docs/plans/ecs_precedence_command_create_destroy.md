# ECS 生命周期后移：创建走命令，销毁走标记

> **状态**：已执行（1.49.4）
> **落地后的两轮收紧**：（1）删除不用 id 名单，`should_be_deleted` 那一列本身就是队列，`commit`
> 按 archetype 扫这一列；`ECS.destroyed` 一并退休，读者改用 `ecs.is_marked(eid)`。（2）创建路径
> 每次 spawn 的分配从 2.8 KB 降到约 260 B：键改为"一个数组、就地排序去重"，archetype 字典以
> 名数组为键（`ArrayKey` 结构比较），命令条目改 struct。
> **落地时的偏离**：`ECS` 的两扇建场门是 `ECS.create_now` / `ECS.delete_now`（`create` /
> `mark_deleted` 加一次 `commit`），而不是让每个建场块自己调 `commit`；`Harness/Check.cs`
> 因此多了 `Unit` / `Round` / `Pilot` 三个"建完就地提交"的包装，107 处 `spawn_*` 改走它们。
> `Core/World.cs` 的构造函数也调一次 `commit`（模式建场在构造里，不是 `reset_match`），
> 否则 `world.interceptor` 这类模式夹具在第一个 tick 之前没有行。
> **目标**：把一 tick 内的实体创建收敛为一个命令队列、把实体销毁收敛为
> `should_be_deleted` 标记，两者在一 tick 末尾由引擎统一提交，使一 tick 之内
> archetype 的行集不再变化。
> **本次范围**：只改生命周期。涉及 `Ecs/Ecs.cs` 的两个入口、`Ecs/Components.cs` 的一条
> 注册、`Core/World.cs` 的三个工厂与 tick 收尾、6 处系统级调用点、`Net/Server.cs` 与
> `Harness/` 的建场代码。系统算法、流水线顺序、archetype 的组件集内容、产品规则、
> 玩家可见数值与版本号均保持不变。

## 1. 动机

`Archetype.swap_remove` 是唯一会改 `row` 的操作，而它今天可以在任何系统内部发生：
`Mortality`、`Impact`、`Blasts`、`Debris`、`Smoke`、`remove_player` 都直接调用
`ECS.destroy`。于是同一 tick 内，任何一个已取到的 `Group` / `Columns` 快照都可能失效——
`n` 与 `ids` 指向的行集被搬动过。`docs/plans/ecs_normalize.md` §4.3 已把这件事列为禁止项
（"组遍历期间禁止创建/销毁实体"），代价是每个可能销毁的 pass 都要自带"收集→提交"或 id
快照，读者无法假设行集稳定。

把生命周期后移到 tick 末尾之后，一 tick 之内 archetype 的行集只增不减地保持原状，
`Group.n` / `Columns.ids` / 缓冲指针在整个 tick 内有效。这是下一阶段把循环控制、archetype
调度与线程划分上提到引擎层的前提：并行划分需要"本 tick 的行集"是一个常量。

代价有两项，均已接受：

1. **延迟一个 tick**。命令在 tick 末尾落地，因此新实体在下一 tick 的系统中才可见。
2. **语义模糊**。一 tick 的余下时间里，已标记销毁的实体仍然是活的：它仍出现在查询里、
   仍可被选作目标、仍参与捕获判定。同一件事因此可能被结算两次（一具尸体占了一 tick 的
   城镇、一具尸体被两个 AI 各瞄一次），这是接受的代价：重复结算的结果是幂等的或无关紧要的。
   本来就不允许结算两次的地方各自带着自己的记录——弹体命中有 `first_hit_record`，
   `mark_deleted` 幂等，死亡判定只发生在 `Mortality` 的一处、每 tick 一次——因此读者侧
   不需要为这次改动新增"是否已经死了"的判断。

## 2. 现状盘点

### 2.1 创建入口

`ECS.create(comps)` 是唯一决定组件集的地方。调用点共 14 处：游戏侧 6 处、`Harness/` 8 处。

| 位置 | 建的东西 | 组件集 | 返回值的使用 |
| --- | --- | --- | --- |
| `Core/World.cs:356`（`spawn_unit`） | 单位、尸体前置、靶场目标、基地、平民 | `UNIT_COMPS` ＋类型 tag＋`ARM_COMPS`／`BEAM_COMPS`／`CREW_FCS_COMPS` | 调用方立刻写入 `yaw`/`leg_yaw`/`sight_yaw`，并存入 `Player.mech`、`TargetSlot.entity`、`world.links` |
| `Core/World.cs:491`（`spawn_round`） | 弹体 | `PROJ_COMPS` 系 ＋种类 tag＋`AIRFRAME_EXTRA`／`DRONE_COMPS` | 返回值在 `Weapons.fire` 中不用于读，但 `spawn_round` 自身要写入 20 余列 |
| `Systems/Smoke.cs:84` | 烟幕罐 | `CANISTER_COMPS` | 立刻写入位置、速度、引信、半径 |
| `Systems/Smoke.cs:146` | 烟团 | `PUFF_COMPS` | 立刻写入位置、寿命、半径 |
| `Systems/Blasts.cs:47` | 爆炸 | `BLAST_COMPS` | 立刻写入 11 列，并返回 `bid` |
| `Systems/Mortality.cs:203` | 残骸 | `DEBRIS_COMPS` | 立刻写入 9 列 |
| `Harness/{Fcs,Beam,Gaze,Datalink}Check.cs`（8 处） | 场景里的烟幕罐与烟团 | `CANISTER_COMPS`、`PUFF_COMPS` | 由 `Puff`／`Canister` 私有 helper 建立，返回 id 交给同场景的其余设置 |

`World.spawn_unit` / `spawn_round` / `spawn_mech` 的调用点共 124 处：`Harness/` 107 处、
`Modes/` 7 处、`Net/Server.cs` 3 处、`Systems/` 2 处（`Weapons.fire` 与 `Raid`）、`Core/` 5 处
（工厂互调）。其中 `spawn_mech` 是最常用的一条路径：`add_player`、`Economy` 的重生、
`Server` 的 `joined` 都经它落地。

这些调用点普遍在拿到 id 之后立即写列或立即交给别的表，因此今天返回的 id 可以当作可用句柄。
`World.spawn_mech` 自身也在 `spawn_unit` 之后写三个 `yaw` 并写 `Player.mech`。

### 2.2 销毁入口

`ECS.destroy(eid)` 调用点共 9 处：

| 位置 | 销毁什么 | 紧随其后的动作 |
| --- | --- | --- |
| `Systems/Mortality.cs:103`（`_kill`） | 单位 | 同函数内 `Blasts.spawn` 生成死亡爆炸 |
| `Systems/Mortality.cs:156`（`_kill_round`） | 被击落的导弹 | 无 |
| `Systems/Impact.cs:81` | 命中或到期的弹体 | 同函数内 `_detonate` → `Blasts.spawn` |
| `Systems/Blasts.cs:80` | 到期的爆炸 | 无 |
| `Systems/Debris.cs:26` | 到期的残骸 | 无 |
| `Systems/Smoke.cs:145` | 爆开的烟幕罐 | 同函数内创建烟团（同一位置） |
| `Systems/Smoke.cs:167` | 消散的烟团 | 无 |
| `Core/World.cs:617`（`remove_player`） | 断线玩家的机甲 | 无 |
| `Net/Server.cs:786` | 断线玩家的机甲 | 同处随后 `remove_player` |

### 2.3 依赖"同 tick 可见"的既有行为

四处行为今天依赖销毁与创建在同一 tick 内立即生效：

1. `Impact._detonate` → `Blasts.spawn`：爆炸在 `Blasts.run` 中当 tick 起爆。
2. `Mortality._kill` → `_leave_wreck`（残骸）：残骸在本 tick 稍后的 `Debris` 查询中出现。
   同一函数创建的死亡爆炸本来就由下一 tick 的 `Blasts` 起爆。
3. `Smoke._pop`：烟幕罐在 `_fly` 中销毁，同一 tick 内的后续视线判定看到的是烟团，
   罐体本身从未被当作遮蔽物。
4. `Modes/Range/Targets`：靶标被摧毁后，`_occupied()` 在同 tick 的替换中把刚销毁的目标
   位置算作"不可复用"，新靶标因此不会叠在旧残骸上。

后移之后这四处都会慢一 tick。(4) 的行为自然保持：`_occupied()` 读的是 `all_units()` 的
`etype`，被标记的实体仍在其中，因此刚销毁的靶标位置在替换时仍算作占用。

### 2.4 现有 `ECS.destroyed` 的语义

`destroyed` 是"本 tick 已被销毁的 id"名单：`destroy` 追加，`World.update` 开头清空，
唯一读者是 `Blasts._burst`（用它剔除"本 tick 已被收走、但还留在本 tick 早些时候建好的
球表里"的壳体）。后移之后名单的写入点从"真的销毁"变成"打上标记"，语义变成"本 tick 已被
判死的 id"，读者不变，`Blasts` 的剔除逻辑继续成立。

## 3. 目标语义

一个实体在一 tick 之内有四个状态：

| 状态 | `alive[eid]` | 有 archetype 行 | 出现在 `query`/`groups` | 可写组件 | 如何进入 |
| --- | --- | --- | --- | --- | --- |
| 预留（reserved） | false | 否 | 否 | 否（只能由命令的 `init` 写） | `create(comps, init)` |
| 活（alive） | true | 是 | 是 | 是 | tick 末尾提交 |
| 待销毁（flagged） | true | 是 | 是 | 是（读者照常处理） | `mark_deleted(eid)` |
| 已销毁（gone） | false | 否 | 否 | 否 | tick 末尾提交 |

时间轴：

```
tick 开始
  ecs.destroyed.Clear()          // 名单只覆盖一个 tick
  grid.build(...)                // 看不到预留实体，看得到待销毁实体
  各系统 run()
    create(...)                  // 只入队；id 已铸造，实体不存在
    mark_deleted(eid)            // 只置标记；实体仍然活着
  模式 post-systems（波次）
  ecs.commit()                   // 引擎收尾，一 tick 唯一提交点
    1) 扫删除：标记位为 1 的行 swap_remove，alive = false
    2) 落创建：按入队顺序造行、置 alive、执行 init
  胜负检查与 reset_match
```

## 4. API 设计

### 4.1 引擎层（`Ecs/Ecs.cs`）

```csharp
// 入队一次创建；id 当场铸造，实体在 commit 时出现。
public int create(string[] comps, Action<int>? init = null);

// 打上销毁标记；幂等，重复调用无副作用。
public void mark_deleted(int eid);

// 唯一的提交点：先扫删除，再落创建。可重入调用，队列为空时是空操作。
public void commit();
```

* `create` 在入队时完成组件名的解析与 archetype 的查找（未知组件名就地抛出，与今天一致），
  只把 `Archetype.add` 留到 `commit`。
* `create` 铸造 id 后写 `alive[eid] = false`、`_arch[eid] = -1`，因此预留实体对所有
  `is_alive` / `has` / `slot` / `arch_of` / `query` / `groups` / `View` 读都表现为"不存在"。
  写组件的 `View.set` 会抛 `KeyNotFoundException`，这是迁移期间想要的失败方式。
* `init` 在 `commit` 内、实体已 `alive` 之后执行，因此 `init` 内的 `View` 写入正常，
  而 `init` 之前的 `is_alive(eid)` 为 false。
* `mark_deleted` 置 `should_be_deleted = 1` 并把 id 追加进 `ECS.destroyed`（`Blasts` 依赖它）；
  标记位已是 1 时直接返回，因此 `destroyed` 里不会出现重复 id。
* `commit` 之后队列清空、`_pending_deletes` 清空；`destroyed` 保留到下一 tick 开头。
* `validate()` 增加两条断言：队列为空；没有 `alive` 为真的 id 带着标记位。

### 4.2 组件（`Ecs/Components.cs`）

```csharp
ecs.register("should_be_deleted", Kind.U8);   // 引擎的销毁标记
```

`ECS.create` 把 `should_be_deleted` 追加进每个 `comps` 列表，因此没有任何 `Components.*_COMPS`
常量需要修改，也没有调用点需要声明它。它出现在每个 archetype 的 key 中，查询一律是正向合取，
现有 schema 因此不受影响。标记位是可读的组件（`Group.u8("should_be_deleted")`），给需要它的
pass 用；本次迁移不要求任何 pass 读它。

### 4.3 世界层（`Core/World.cs`）

三个工厂签名不变，返回值仍是 id，语义改为"预留 id"：

```csharp
public int spawn_unit(int etype, int faction, float x, float z, ...);
public int spawn_round(int src, int faction, int wid, int kind, Vec3 pos, Vec3 vel, ...);
public int spawn_mech(Player player);
```

* 每个工厂的函数体拆成两部分：**在调用点执行的前置计算**（RNG 抽取、`lane_index_near`、
  `Head.eye_of`、`name_id` 查表、`mode_mod.*` 查询、`base_spawn`）与**由 `init` 执行的写入**
  （把今天的 `e.fv(...)`/`e.uv(...)` 序列整段搬进 `init`）。前置计算留在调用点，RNG 的消费顺序
  与今天完全一致。
* `spawn_mech` 写 `Player.mech = eid`、`respawn = 0`、`death_pos = null`，这些是 ECS 之外的
  状态，留在调用点；三个 `yaw` 写入进入 `spawn_unit` 的参数（`yaw` 一个形参，`leg_yaw` 与
  `sight_yaw` 跟随），因此 `spawn_mech` 不再在拿到 id 之后写列。
* `Waves._send`、`Raid` 的突袭队、`Modes/Range/Targets`、`BattleMode._setup`、
  `Modes/Range/{Bunkers,Interceptor}` 的 `spawn_unit` 之后的列写入，改为经 `extra` 或新增的
  形参传进 `init`；`_send` 的三个 `yaw` 用同一个 `yaw` 形参。
* `World.update` 的最后一条语句调用 `ecs.commit()`：模式 post-systems（波次）先跑完，它们的
  创建与本 tick 其余创建一起落地。
* `World.reset_match` 与模式建场结束时调用一次 `ecs.commit()`，因为建场不在 tick 内。

### 4.4 建场代码（`Harness/`、`Net/Server.cs`）

* `Harness/` 的 107 处 `spawn_*` 在拿到 id 之后普遍立即写列（`Check.aim_east`、直接
  `e.fv(...)`）。建场不在 tick 内，没有 tick 末尾可等，因此规则是：**建场块写完 spawn 之后、
  读取或调整任何列之前，调用一次 `world.commit()`**。
* 场景里"先 spawn、再 `aim_east`"的两段式，改写为"spawn 一批 → `world.commit()` →
  `aim_east` 各 id"。
* `Net/Server.cs` 的 `debug_spawn`、`debug_missile`、`joined` 与 `left` 分支在
  `_wlock` 内运行，命令入队后由下一个 tick 的 `commit` 落地；`PAUSE_WHEN_EMPTY` 在无人连接时
  不推进 tick，因此调试生成的实体在下一个 tick 出现。命令队列不需要自己的锁。

## 5. 语义变化清单

| 变化 | 幅度 | 处理 |
| --- | --- | --- |
| 新建实体在下一个 tick 的系统中可见 | 33 ms | 接受 |
| 玩家阵亡的机甲在本 tick 余下时间里仍是活实体 | 33 ms | `Mortality._plan_respawn` 已把 `Player.mech` 置 -1，所有玩家侧读取因此不再指向它 |
| 弹体引爆的爆炸晚一个 tick 起爆 | 33 ms | 接受 |
| 阵亡的残骸晚一个 tick 出现 | 33 ms | 接受（死亡爆炸本来就由下一 tick 的 `Blasts` 起爆） |
| 烟幕罐爆开处，罐体在本 tick 余下时间里仍然存在 | 33 ms | 罐体不是 `smoke` tag，`Smoke.blocks` 只查 `smoke`，因此遮蔽判定不变 |
| 已判死的单位在本 tick 余下时间里仍出现在 `query` 中 | 33 ms | 接受：重复结算无害，读者不必新增判断，见 §7 规则 3 |
| 靶场的替换目标与被销毁目标同 tick 共存 | 33 ms | `_occupied()` 把被标记者继续算作占用，行为保持 |
| `grid` 的内容 | 不变 | `grid.build` 在 tick 开头，预留实体不在其中，待销毁实体在其中但下一 tick 就被收走 |
| 快照的实体集合 | 不变 | 快照在 `commit` 之后构建 |
| `ecs.destroyed` | 写入点改变 | 名单改成"本 tick 判死的 id"，`Blasts` 的剔除继续成立 |
| 击杀播报、事件、钱与分数 | 不变 | 全部在 `mark_deleted` 之前发出，时点仍是死亡判定处 |

## 6. 迁移清单

按顺序执行；每项只改登记的文件。

| 编号 | 文件 | 改动 |
| --- | --- | --- |
| L01 | `Ecs/Ecs.cs` | 加 `_pending_create` / `_pending_delete` 队列、`should_be_deleted` 的追加、`create(comps, init)`、`mark_deleted`、`commit`、`validate` 的两条断言；删除 `destroy`。 |
| L02 | `Ecs/Components.cs` | 注册 `should_be_deleted`。 |
| L03 | `Core/World.cs` | `spawn_unit`／`spawn_round` 拆成前置计算＋`init`；`spawn_mech` 增加 `yaw` 形参；`update` 末尾 `commit`；`reset_match` 末尾 `commit`；`remove_player` 改 `mark_deleted`。 |
| L04 | `Systems/Mortality.cs` | `_kill`／`_kill_round` 改 `mark_deleted`，其余逻辑与守卫不动；`_leave_wreck` 经 `create(DEBRIS_COMPS, init)`。 |
| L05 | `Systems/Impact.cs` | `e.destroy(pid)` 改 `mark_deleted`；`Blasts.spawn` 的调用点保持在 `_detonate` 内。 |
| L06 | `Systems/Blasts.cs` | `spawn` 经 `create(BLAST_COMPS, init)`；到期的 `destroy` 改 `mark_deleted`；`_burst` 的 `destroyed` 剔除保留。 |
| L07 | `Systems/Debris.cs` | 到期的 `destroy` 改 `mark_deleted`；注释里"这是一份 id 快照，因为销毁会搬行"一段删除。 |
| L08 | `Systems/Smoke.cs` | `_launch` 与 `_pop` 改 `create(..., init)` 与 `mark_deleted`；`_fade` 的 `destroy` 改 `mark_deleted`。 |
| L09 | `Systems/Weapons.cs` | `spawn_round` 的调用点保持；确认 `fire` 之后没有再读该弹体的列。 |
| L10 | `Modes/Battle/Waves.cs`、`Systems/AI/Strategies/Raid.cs`、`Modes/Battle/BattleMode.cs`、`Modes/Range/{Targets,Bunkers,Interceptor}.cs` | spawn 之后的列写入改走 `extra`／新增形参。业务判定保持原样，不新增"已死"过滤。 |
| L11 | `Net/Server.cs` | `joined`／`debug_spawn`／`debug_missile`／`left` 分支按 §4.4 处理；断线销毁改 `mark_deleted`。 |
| L12 | `Harness/`（13 个文件：107 处 `spawn_*` 与 8 处直接 `create`） | 每个建场块在 spawn 之后、读列之前插入 `world.commit()`；`Puff`／`Canister` 一类 helper 的写入改走 `init`；`aim_east` 一类 helper 的调用位置随之调整。 |
| L13 | `docs/dev/ecs.md`、`AGENTS.md` | §3 的工厂描述、§8 的生命周期一节改写为"命令＋标记＋commit"；`AGENTS.md` 的 tick 清单加一行 `commit`（引擎收尾，不是系统）。 |

## 7. 必须成立的规则

1. **`init` 只写自己那一行**。不抽 RNG、不查 `query`／`groups`／`grid`、不建实体、不标记销毁、
   不写 ECS 之外的任何表。需要抽数的值由调用点先抽好、经参数传入。
2. **预留 id 可以持有，不能读**。它可以立刻存进组件、`Player.mech`、`TargetSlot`、
   `world.links`、`world.targets` 等按 id 键的表；任何对这些 id 的组件读取都必须在
   `commit` 之后。所有以 `is_alive` 为门控的读者自动满足这一条。
3. **待销毁实体是活的，读者照常处理它**。一 tick 内所有遍历看到它、结算它，重复结算属于
   接受的代价。不允许重复结算的地方各自带有自己的记录，不由标记位承担：弹体的命中由
   `first_hit_record` 定一次，死亡由 `Mortality` 每 tick 一次判定，`mark_deleted` 幂等。
   `should_be_deleted` 是一个可读的组件，给确实需要它的 pass 用，不是读者的义务。
4. **一 tick 一次提交**。`World.update` 末尾是一次；建场代码在场景结束时各一次。
   系统内部不调用 `commit`。
5. **提交顺序固定**：先扫删除，再落创建。同一个 id 既有标记又被重新创建的情况不存在——
   id 从不复用。
6. **`mark_deleted` 幂等**，`commit` 幂等。

## 8. 风险与对策

| 风险 | 表现 | 对策 |
| --- | --- | --- |
| 同一实体被两次判死 | 双份爆炸、双份赏金 | 死亡只由 `Mortality.run` 判定，每 tick 一次；`_kill` 的 `is_alive` 守卫与 `mark_deleted` 的幂等共同保证只结算一次 |
| 幽灵弹体被二次命中 | 同一发弹引爆两次 | `first_hit_record` 的首次记录规则已保证只有一段命中被采纳；`Impact` 每 tick 对每个弹体处理一次 |
| `init` 里漏抽的 RNG | 抽数顺序改变，`MECH_SEED` 下的读数漂移 | L03 拆分时逐行核对；RNG 调用一律留在工厂的前置段 |
| 闭包分配进入每 tick 路径 | 每发弹体一次委托分配 | 先用 `--check battle --minutes 12` 与 `MECH_PERF=1` 量；若可见，退化为 `struct` 负载＋静态 `init` 函数（弹体种类有限） |
| 建场漏 `commit` | `NullReferenceException` 或 `KeyNotFoundException`，位置离原因很远 | `View.set` 对预留实体抛出即可定位；所有 harness 在建场末尾 `commit` |
| `reset_match` 时队列残留 | 上一局的命令落到新 store | `reset_match` 换 store；新 store 的建场结束即 `commit`，旧队列随旧 store 丢弃 |
| 每实体多一字节 | archetype 缓冲增大 | 12 万实体量级下可忽略；`--check battle` 的实体普查用于确认 |

## 9. 落地顺序

每阶段结束都构建、跑 `--check`、跑 `./run_tests.sh cs`，可以独立回滚。

* **P0 标记与提交（L01、L02、L06、L07、L08 的销毁侧）**：只做 `mark_deleted`＋`commit` 的
  删除扫描，创建仍走今天的立即路径。此阶段一 tick 之内不再有行搬动。
* **P1 创建命令（L01 的创建侧、L03）**：`create(comps, init)` 与三个工厂的拆分。
* **P2 系统调用点（L04、L05、L06、L08、L09、L10）**。
* **P3 建场（L11、L12）**。
* **P4 文档（L13）与验收**。

## 10. 验证

1. `./dotnet.sh build` 零警告；`./npm.sh run build` 通过（前端未改动，只用于确认 `assets/` 仍是当前构建）。
2. `./run_tests.sh cs`、`./run_tests.sh compare`（`tests/cases/fcs.json`、`height.json` 不受影响）。
3. 靶场：`./dev.sh range`，`MECH_DEBUG=1`，用 `debug_spawn` 与 `debug_missile` 逐项确认
   生成、爆开、销毁、靶标重生的观感；烟幕罐爆开与遮蔽。
4. `Harness/`：`--check battle --minutes 12`、`range --minutes 2`、`hit`、`intercept`、`beam`、
   `drive`、`fcs`、`supply`、`stuck`、`diag --minutes 2`、`net --minutes 30 --from 8`。
   每项以 `ecs.validate()` 收尾，另加 §4.1 的两条断言。
5. `MECH_PERF=1 --check battle` 对照每 tick 开销与实体普查：实体数、峰值实体数、每 tick 毫秒数
   与本改动之前同量级；未提交命令在 tick 结束时必须为空。
6. 一段真实战斗：两分钟观察击杀播报、烟幕、爆炸与重生，确认观感与改动前一致。

## 11. 文档与版本

* 不新增 `docs/product/` 页面，不写 `docs/product/CHANGELOG.md` 条目。
* `MechServer.csproj` 的版本号按项目要求递增末位（1.49.3 → 1.49.4）。
* `docs/dev/ecs.md` §3（工厂）、§8（生命周期）与 `AGENTS.md` 的 tick 清单随代码更新。
* 计划文档留在 `docs/plans/`，落地后按惯例清空。

## 12. 非目标

* 把循环控制、archetype 调度、线程划分上提到引擎层。后移之后行集在一 tick 内稳定，
  `docs/plans/ecs_normalize.md` 的后续工作因此可以开始，但不属于本次范围。
* 组件的增删。组件集仍然一生不变，状态转换仍然是"销毁一个实体＋创建另一个实体"。
* id 复用、实体代数（generation）与句柄校验。id 继续单调铸造，一局一份 store。
* 空间索引 `Grid` 的时点与形状。
* 读者侧的"已判死"语义收紧。系统照旧遍历它们看到的一切；需要唯一结算的地方已经各有自己的
  记录，不借 `should_be_deleted` 重写业务判定。
