# 观瞄头合并：一个头、一次发现、两套意图

这一页记下把机组视线（`gaze_yaw`）、巡飞弹的自搜索、攻顶弹的导引头凝视合并成一套组件与
系统的来由、拆法、需要守住的等价性与落地顺序。覆盖 1.47 开发期。本页只做设计，代码不动。

## 1. 动机

"往哪看、看见谁"在代码里有四处实现、两条排序、三份"眼睛在哪"的定义。四处实现各自正确，
合起来的时候无法回答"这台机器的观瞄是哪一种"，因为答案分散在三个文件里：
`Systems/AI/Watch.cs`（机组）、`Systems/AI/Sense.cs`（机组）、`Core/Seeker.cs`（弹）、
`Systems/Flights/Drone.cs`（弹的搜索轴，写在一个制导律的函数体里）。

### 1.1 今天谁在"看"

| 谁 | 意图（往哪看） | 限速 | 窗口 | 识别距离 | 发现 | 记忆 |
| --- | --- | --- | --- | --- | --- | --- |
| 机组 | `Watch.run` 的五支 | `Watch.turn`，150 °/s | 方位带 ±40° | `UnitDef.sight`（800 / 3000 / 3500） | `Sense._acquire`：网格盒、威胁排序、6 次视线投射 | `ai_tgt`，`Crew.MEMORY` 2 s |
| 巡飞弹（无锁） | `Drone.cs` 内联：航向 + 三角波，−30° 俯角 | 无 | 三维锥 4° | `drone_rcg`（147 / 436 / 517） | `Seeker.scan`：全表枚举、最近优先 | `tgt_mem` / `tgt_vel`，无上限 |
| 攻顶弹（重捕） | 无：凝视点就是记忆点 | 无 | 三维锥 3° | 无上限 | `Seeker.acquire`：全表枚举、到凝视点的距离 | `tgt_mem` / `tgt_vel`，无上限 |
| 驾束弹 | 无：跟着发射者的通道 | — | — | — | — | `beam_mem`（在发射者身上） |

### 1.2 五处不一致

1. **枚举**：机组走网格盒（一个盒子几十个 id）；弹走 `ecs.query("lockable")` 全表，每 tick、
   每发弹各一次 `int[]` 加一个 `List<(float, int, Vec3)>` 的分配。
2. **排序**：机组按 `ThreatScore`，换目标要过 1.25 倍门槛；弹按到凝视点的距离，第一个通过
   视线投射的赢。两者各有各的正确理由（§3.4），本页不合并。
3. **眼睛**：`CrewRow.eye`（机甲 `MathUtil.sight_eye`，其余 0.75 车高）、`Weapons.aim_of`
   （机甲同上，装甲车 0.85 车高 + 炮塔角，人 0.8 车高）、弹的 `p0`（`pos`）。三份定义，两份
   在同一个概念上取不同的高度。
4. **窗口**：机组只挡方位（`|Δyaw| ≤ 40°`），弹挡三维锥角（`dot ≥ cos 4°`）。同一条规则，
   两种写法，两种单位。
5. **限速**：机组有一具 150 °/s 的头，弹的头就是它的速度方向——扫描轴与凝视轴都是现算的
   函数，没有"头"这个状态。

### 1.3 结构代价

搜索方向住在制导律里：`Drone.run` 先算 `look = dir_from(heading + swing(age), −LOOK_DOWN)`，
再调 `Seeker.scan`，而 `scan` 顺手写 `target` / `tgt_mem` / `tgt_vel`。于是一个制导 stage
在做发现、写目标、做视线投射，`_swing`、`_tri`、`_heading` 这三个与气动无关的函数挂在气动
文件的搜索分支旁边。"巡飞弹的扫描"这件事因此没有可以指向的模块：窗口与锥在 `Seeker`，扫描轴
在 `Flights`，状态在 `proj_age`。

`AGENTS.md` 的规则给出了判据：组件的集合即实体的类型，路由到不同系统上。机组与弹在这一件事
上是同一种实体——**有一具观瞄头**——只是意图不同。今天这个共性没有组件承载，于是每个新平台
都要再抄一遍窗口、识别、限速与投射。

### 1.4 本次不动

| 不动的东西 | 为什么 |
| --- | --- |
| 信念与记忆机制 | `ai_tgt`（8 浮点，基准点 + 型号，`Crew.MEMORY` 2 s）与 `tgt_mem` / `tgt_vel`（甲板点 + 速度，随弹存续）两套格式、两套寿命、两套行走代码原样保留；组件名不改。§3.3 只挪动 `Seeker.track` 的调用位置。 |
| 驾束弹（SACLOS） | 它的观瞄在发射者身上（`Beams` 的四条通道 + `beam_mem`），弹体只看线不看目标。给它加头会造出第二套"激光在哪"。 |
| 轮盘的内部规则 | 18 × 20°、三张表、`Wheel.mark` 的强证据占格、三条寿命曲线都不动。 |
| 快照与线路 | 线上仍只有方位这一格（`Netcode.cs` 的机甲行与装甲车行读 `gaze` 的第一格），俯仰不上线；弹只按 `pos` / `vel` 画。 |
| `eye`（扫视新鲜度）这个名字 | 它和新的 `gaze_eye`（光学窗位置）是两个概念，改名属于本页范围之外的清理。 |

### 1.5 本次唯一的显性变动

巡飞弹与攻顶弹**看到的目标上报到阵营数据链**：一架弹在自己 4°/3° 的锥里认出一台敌车，那台车
就进入本方的当前观察并集（`Datalink.run` 的 `link_seen`），于是带着攻顶弹的机组（`Crew.fires_on_link`）
能把它当作链路接触来打。这是本页唯一玩家可见的机制变动，因此版本走第二位（1.46.0 → 1.47.0）。

反过来的方向不做：数据链不给弹 cue。目标分配、散开侦察另有规划，那时才决定弹要不要读链路。

## 2. 目标形状

一句话：**一具头（组件集合）、一次发现（几何，共享）、两套排序（威胁 / 齐射锚点）、两套
意图（机组轮盘 / 弹的搜索与凝视）、一个限速（两轴，per-head）。**

### 2.1 组件：一具观瞄头

`Components.OPTIC_COMPS`，出生即有、终生不变，由 `World.spawn_unit`（有观瞄的机型）与弹的
工厂（`Weapons.fire` → `World.spawn_round`）追加：

| 组件 | 类型 | 谁写 | 是什么 |
| --- | --- | --- | --- |
| `gaze_eye` | F3 | 业主：`Gunnery`（机器）、`Flights.Integrate`（弹） | 光学窗在世界里的位置 |
| `gaze` | F2 | `Sight.Slew` | 现在指向的方向 `[yaw, pitch]`（`gaze_yaw` 由 F 改为 F2） |
| `gaze_cmd` | F2 | 意图系统 | 意图方向 `[yaw, pitch]`（由 F 改为 F2） |
| `gaze_rate` | F2 | 出生时 | 转速上限 `[yaw, pitch]`，rad/s |
| `gaze_fov` | F | 出生时 | 视锥半角 |
| `gaze_reach` | F | 出生时 | 识别距离上限，m |
| `gaze_resolve` | F | 出生时 | 车体须占视场面积的分数，0 = 不用（§3.2） |
| `gaze_state` | U8 | 意图系统 | 诊断字（§3.6 的名字表） |

信念组件一概不动：机组继续用 `ai_tgt` / `ai_src` / `ai_tacc`，弹继续用 `target` /
`tgt_mem` / `tgt_vel`。两套信念由各自的排序系统写，头只负责"看哪儿"，不拥有"记住了什么"。

#### 2.1.1 一个方向是一个 F2，结构体出现在行上

方位与俯仰是**一个指向**的两个坐标：一具头朝天上的一个点，它们总是一起写、一起读、一起受
同一条限速律约束。读者要么两格都要（`Sight.Slew` 的转向、`Sight.Scan` 的锥、
`Flights.SeekerStare` 的压点），要么只要方位（`Wheel.slot_of`、`Datalink` 的锥、快照的
`gaze_yaw` 字段）。分成两个组件的代价是两条注册、两个绑定字段，以及一个**写一半的中间态**
——`Sight.Slew` 写了 yaw 还没写 pitch 的时候，同一 tick 里排后面的系统读到的是一新一旧的两轴。

所以照 `pos` / `vel`（F3）、`ai_tgt`（F8）、`smoke_r`（F3）的惯例，存成 `F2`；结构体出现在
**行**上，不新增存储种类（`Kind` 只有 F / I / U8 / U16 …）：

```csharp
public sealed class SightRow                     // 由 schema 构造，16 字节，无分配
{
    public Vec3 axis => MathUtil.dir_from(gaze[0], gaze[1]);       // 锥与投射用单位向量
    public (float yaw, float pitch) gaze => (c[gaze][i * 2], c[gaze][i * 2 + 1]);
    public (float yaw, float pitch) cmd  => ...;
    public float yaw => c.gaze[i * 2];                              // 只要方位的人用这一格
}
```

三个好处：`Sight.Slew` 一次写两格（`FView` 照 `get3` / `set3` 的样子加 `get_pair` /
`set_pair`，三行），不存在中间态；`Sight.Scan` 每行把角度对转成轴一次（`axis`），候选只做
点积，不是每个候选一次三角函数；`MathUtil` 加一个两轴重载
`turn_toward((yaw, pitch), (yaw, pitch), yaw_step, pitch_step)`，与现有一维版本同一个形状
（`dir_from` 与 `angles_to` 已经在了）。

分开的三样东西各是一个人写的独立事实，不并进来：`gaze_eye`（F3，业主写、先于视觉块、
频率与转向无关）、`gaze_rate`（F2，出生即定、终生不变）、`gaze_fov` / `gaze_reach` /
`gaze_resolve`（各一个数）。一个事实一个归属。

代价只有读点：`Netcode` 的 `_f(a, r, "gaze_yaw")` 改成 `_f(a, r, "gaze", 0)`（线上仍只有
方位），`Datalink` 与 `Wheel.slot_of` 读第一格，`Harness/GazeCheck.cs`、`Harness/Check.cs`
里那几个 `fv("gaze_yaw")` 一并改。

弹侧另加一列 `stare_ok`（U8），由 `Seeker.run` 写：本 tick 这发弹有没有凝视点。制导律因此
不用再从 `target < 0 && tgt_mem == 0` 反推 `Seeker.track` 今天那个 `null`，一句话就是
"没有凝视点的弹是一块石头"。

眼睛由业主写：`Gunnery` 在自己的 pass 里为每台机器写 `gaze_eye`（机甲 =
`MathUtil.sight_eye`，装甲车 = 0.85 车高，人 = 0.8 车高——即今天 `aim_of` 的三个高度），
`Weapons.fire` 在出膛时写、`Flights.Integrate` 每 tick 更新弹的。AI 块在 `Gunnery` 之前跑，
所以机组发现读到的眼睛是上一 tick 的；这与今天 `CrewRow.eye` 读 `pos` / `yaw` 的时效相同，
不是新的延迟。

### 2.2 窗口是一个锥

统一判据就是今天弹的写法，机组从方位带改过来：

```csharp
if (MathF.Acos(dot(axis, (cand - eye).unit)) > gaze_fov) continue;
```

| 头 | `gaze_fov` | 说明 |
| --- | --- | --- |
| 机组 | 40°（`Defs.BEAM_CONE`，全角 80°） | 与激光设计ator 能握住一条线的窗口同一个常数 |
| 巡飞弹 | 4°（`DRONE_HALF_FOV`） | 今天就是这个锥 |
| 攻顶弹 | 3°（`Defs.SEEKER_CONE`） | 今天就是这个锥 |

机组因此第一次有了"仰角窗口"：40° 以上的目标不再被看见。平地上不存在这样的目标（800 m 上
抬高 100 m 是 7°，3500 m 上是 2°），而在山上与观瞄头相距 200 m、高差 300 m 的车从此要转头上
仰才看得见。一个规则，没有特例。

### 2.3 修改后的系统清单

系统与它绑定的列集合，一个系统一行。列的绑定走 `Columns<TRow>` 机制：每个系统在自己的文件里
声明 schema（`bind` 把组件名换成缓冲，`Names` 声明它查询的组件列表），行循环只读 schema 的
字段，不写 `ecs.fv("名字")[id]`。`SightColumns` 是所有头的基类：

```
SightColumns     : Columns<SightRow>   gaze_eye / gaze / gaze_cmd / gaze_rate / fov / reach / resolve / state，Names = OPTIC_COMPS
  HullSightColumns  : SightColumns     Names 追加 unit        —— 机器的头
  RoundSightColumns : SightColumns     Names 追加 proj_kind   —— 弹的头
CrewColumns      : Columns<CrewRow>    已有；Names 追加 OPTIC_COMPS（SenseColumns / WatchColumns 都派生自它）
RoundColumns     : Columns<RoundRow>   已有
  LoiterColumns     : RoundColumns     + OPTIC_COMPS, proj_age, target, tgt_mem, orbit
  SeekerColumns     : RoundColumns     + OPTIC_COMPS, target, tgt_mem, tgt_vel
```

`Sight.Slew` 与 `Sight.Scan` 各有两个入口（`hull` / `round`），是同一个函数在两处被调用：
两处分别在 tick 的不同阶段，各自只查自己那一半的头（§2.4）。

| 系统 | 文件 | 查询（列集合） | 读 | 写 |
| --- | --- | --- | --- | --- |
| `Sight.Link.run` | `Systems/Sight/Link.cs` | `LinkColumns`：`OPTIC_COMPS` + `tgt`（轮盘）+ `faction` + `etype` | 本 tick 的 `link_seen`、`Visibility`、网格 | `tgt` 轮盘（弱证据权重） |
| `AI.Watch.run` | `Systems/AI/Watch.cs` | `WatchColumns`：机组 + 轮盘 + `leg_yaw` + `OPTIC_COMPS` | `alarm` / `laser` / `tgt` / `eye` 四张表、`ai_tgt`、`gaze`（方位一格） | `gaze_cmd` / `gaze_state` |
| `Flights.LoiterSearch.run` | `Systems/Flights/Look.cs` | `LoiterColumns` | `proj_age`、`vel`、`target` | `gaze_cmd` / `gaze_state` |
| `Flights.SeekerStare.run` | `Systems/Flights/Look.cs` | `SeekerColumns` | `target`、`tgt_mem` | `gaze_cmd` / `gaze_state` |
| `Sight.Slew.hull` / `.round` | `Systems/Sight/Slew.cs` | `HullSightColumns` / `RoundSightColumns` | `gaze_cmd`、`gaze_rate` | `gaze`（唯一写者） |
| `Sight.Scan.hull` / `.round` | `Systems/Sight/Scan.cs` | `HullSightColumns` / `RoundSightColumns` + 自己的 `faction` 与型别列 | 网格、`gaze_eye`、`gaze_fov`、`gaze_reach`、`gaze_resolve` | 本 tick 的候选表（world 级 scratch），不写实体 |
| `AI.Sense.run` | `Systems/AI/Sense.cs` | `SenseColumns`：机组 + `OPTIC_COMPS` + `tgt` 轮盘 | 候选表、`ThreatScore`、`Visibility` | `target`、`ai_tgt`、`ai_src`、`ai_tacc`、`tgt` 轮盘 |
| `Seeker.run` | `Systems/Seeker.cs` | `SeekerColumns`（同上，弹） | 候选表、`Sight.why` | `target`、`tgt_mem`、`tgt_vel` |

它们各自干什么：

* **`Sight.Link`** 把本 tick 仅数据链可见的接触写成轮盘方位，好让孔径去那个方向看一眼。它问
  的条件是"有轮盘"，因为有轮盘才有"值得看的方向"这个概念。
* **`AI.Watch.run`** 是机组的意图：五支不变——手里有目标的那一支（`crew_target`）把光轴压在
  信念点上，写方位与仰角；其余四支读轮盘（最高格、`SWITCH` 门槛、前半球最久没看过的格），
  只写方位，仰角恒 0（§3.6）。
* **`Flights.LoiterSearch.run`** 是巡飞弹的意图：没有锁时，光轴 = 航向 + `age` 的三角波，
  俯角 `DRONE_LOOK_DOWN`。
* **`Flights.SeekerStare.run`** 是弹有锁时的意图：光轴压在凝视点（甲板）上。巡飞弹与攻顶弹
  共用这一个系统——攻顶弹装上它之后就没有别的意图法了（§3.6）。
* **`Sight.Slew.hull` / `Sight.Slew.round`** 是唯一写 `gaze` 的系统：两格
  各自按 `gaze_rate` 的对应格向意图转，`turn_toward` 一条律。两个入口调同一个函数，区别只在查哪一半。
* **`Sight.Scan.hull` / `Sight.Scan.round`** 是唯一的发现几何：网格盒枚举、锥、识别距离、
  敌我。它把候选写进 world 级的 scratch（按实体 id 索引的 `start` / `count`，同 `_sph_tick`
  的守卫写法），由排序系统消费。视线投射（`Sight.clear`，最贵的一步）留给排序系统，因为给谁
  做投射是排序决定的。
* **`AI.Sense.run`** 是机组排序：`ThreatScore`、1.25 倍门槛、6 次投射、轮盘目击、加速度测量、
  信念行走与遗忘（`Crew.MEMORY` 不变）。
* **`Seeker.run`** 是弹排序：先保锁（`Sight.why` + 记忆行走，`Core/Seeker.cs` 的 `track`
  原样搬进来），锁断了才从候选表里取"离锚点最近、且看得见"的那台写 `tgt_mem` / `tgt_vel`。
  锚点 = 有信念时的凝视点，没有信念时是自己的眼睛。

缩小或消失的旧东西：

| 旧 | 新 |
| --- | --- |
| `Watch.turn` | `Sight.Slew.hull`（多一个俯仰轴、速率来自组件） |
| `Sense.link_wheel` | `Sight.Link.run` |
| `Sense._acquire` 的网格盒 + 锥 + 距离三问 | `Sight.Scan.hull`（机组只留排序） |
| `Drone.run` 的 `look` 计算与 `Seeker.scan` 调用 | `Flights.LoiterSearch` + `Sight.Scan.round` + `Seeker.run` |
| `Drone.cs` 的 `_swing` / `_tri` / `_heading` | `Systems/Flights/Look.cs` |
| `Core/Seeker.cs` 的 `track` / `acquire` / `scan` 与 `world.lockable_units()` | `Systems/Seeker.cs`（系统）+ 候选表；`roof` 留作共享的派生函数 |
| `CrewRow.eye` 的 `etype == MECH` 分支 | `Gunnery` 写 `gaze_eye` |

### 2.4 tick 顺序

机组链条在模式给出的 AI 块里（`Systems/AI/Support/Pipeline.cs::sense`），弹链条在共享流水线的
飞行块之前。两条链用的是同一份实现的两个入口：机组是 `HullSightColumns`（`ai_crew` + `unit`），
弹是 `RoundSightColumns`（`proj_kind`）。

```
Rearm, PlayerInput, Datalink
[mode pre_systems]
    Threats, Intercept
    Sight.Link            数据链方位 → 轮盘
    AI.Watch              机组意图
    Sight.Slew.hull       机组头限速
    Sight.Scan.hull       机组候选
    AI.Sense              机组排序 → target / ai_tgt
    Front / Raid / Paths / Engage* / Wander
Gunnery, Locking, Smoke, Weapons, Unstick
Movement...
Sweep, Beams, Expire, Arm, Ballistic
    Flights.LoiterSearch  巡飞弹意图（无锁：搜索）
    Flights.SeekerStare   弹意图（有锁：凝视）
    Sight.Slew.round      弹头限速
    Sight.Scan.round      弹候选
    Seeker                弹排序 → target / tgt_mem / tgt_vel
Flights.Guidance.Top / Saclos / Loiter        （只读 target / tgt_mem）
Airframe 七段, Integrate
FirstHit × 4, Impact
Suppress, Blasts, Mortality, Economy, Debris
[mode post_systems]
```

三条不变式：

* `Sight.Slew` 是 `gaze` 的唯一写者（今天 `Watch.turn` 就是这个角色）。
* 每具头一 tick 恰好被填一次、读一次：机器头带 `unit`、弹头带 `proj_kind`，两个 schema 的
  列集合不相交；`world.gaze_tick` 守卫漏填，`ecs.validate()` 兜底。
* 弹的链条排在自己的制导 stage 之前同一个 tick 里，所以弹的搜索轴与锁定用的是本 tick 的
  `proj_age`（`Expire` 已经加过一秒，取 `proj_age - dt`，与今天 `Drone.run` 同一个数），而
  制导律只读结果。

### 2.5 文件布局

```
Systems/Sight/Columns.cs    SightColumns / SightRow，头的列定义
Systems/Sight/Scan.cs       候选几何（唯一的发现）
Systems/Sight/Slew.cs       两轴限速
Systems/Sight/Link.cs       数据链方位
Systems/Sight/Tags.cs       GazeState 的名字表
Systems/Sight/Head.cs       gaze_eye 的写入助手、栈顶/甲板点的派生
Systems/Flights/Look.cs     LoiterSearch / SeekerStare（从 Drone.cs 迁出 _swing/_tri/_heading）
Systems/Seeker.cs           弹的排序 stage（由 Core/Seeker.cs 迁出）
Systems/AI/Watch.cs         只剩轮盘决策（`turn` 搬走）
Systems/AI/Sense.cs         只剩机组排序（`link_wheel` 搬走、几何搬走）
```

`Core/Seeker.cs` 的位置与意思一起搬家：它今天在 `Core/` 却不是数学，是一个系统。

## 3. 逐条

### 3.1 头是组件集合，不是类型

查询是列的合取：`Components.OPTIC_COMPS` 就是一具头，机组在它之上多带 `crew_engage` 与
轮盘，弹在它之上多带 `proj_kind` / `a_dir` / `a_want`。于是"机组"与"巡飞弹"之间没有一条按
`etype` 或 `proj_kind` 的分支，只有列的差。

### 3.2 窗口、识别距离、眼睛

窗口是 §2.2 的一个锥。识别距离是一条式子，两种模型：

```
range(etype) = gaze_resolve > 0 ? min(gaze_reach, Defs.resolve_range(etype, gaze_fov, gaze_resolve))
                               : gaze_reach
```

`Defs.resolve_range` 是今天 `_drone_rcg` 的泛化：车体表观面积除以（视场立体角 ×
`gaze_resolve`）再开方。今天只有一个组合在用它（巡飞弹的 4° + 0.007），表在启动时按
`(gaze_fov, gaze_resolve)` 建一次；机组的 `gaze_resolve = 0`，走 `gaze_reach = UnitDef.sight`，
与今天逐字节相同。

三种头的三个数：

| 头 | `gaze_reach` | `gaze_resolve` |
| --- | --- | --- |
| 机组 | `UnitDef.sight`（800 / 3000 / 3500） | 0 |
| 巡飞弹 | `DRONE_REACH` 3000 m | 0.007（`DRONE_SIGHT_AREA`） |
| 攻顶弹 | `Defs.lock_range(wd)` 4000 m | 0 |

`UnitDef.ai_range` 与 `UnitDef.sight` 在有武装的机型上处处同值（人 800/800，装甲车
3000/3000，机甲 3500/3500），所以 `_sees` 的 `ai_range` 门与 `_acquire` 的 `sight` 门合并成
一个 `gaze_reach` 门不改行为。

眼睛是 `gaze_eye` 一列，由业主写（§2.1），三种高度从三份定义收拢到两处写入点。

### 3.3 信念与记忆：不动

`ai_tgt` / `ai_src` / `ai_tacc` 与 `tgt_mem` / `tgt_vel` 的格式、寿命、行走代码全不改。本页只
做两件事：

* `Seeker.track` 从"制导律里被调用"变成"一个 stage"（`Systems/Seeker.cs`），函数体照搬，
  只是 `p0` 改读 `pos`（同一个数：制导 stage 里 `r.pos` 就是它）。
* `Seeker.acquire` / `Seeker.scan` 的候选来源从 `world.lockable_units()` 全表换成
  `Sight.Scan` 的候选表；排序、投射、写入三段照搬。
* `track` 的返回值落到 `stare_ok`：制导律不再有"这一次调用有没有拿到点"这个局部量。

于是"机组记得 2 s、弹记得一辈子"这条差别仍然明摆着：它写在两个组件里，不是一个开关的两档。

### 3.4 排序两套，枚举一套

`Sight.Scan` 交出几何候选（在锥内、在识别距离内、敌对），不含视线投射、不含排序、不含白名单
（机组的 `UnitDef.targets` 白名单留在 `AI.Sense` 里，弹没有白名单）。两套排序各有各的道理，
都保留：

* **机组按威胁**（`AI/Sense.cs`）：机甲 > 装甲车 > 步兵，距离只在同型内破平；换目标要过
  `ThreatScore.SWITCH` 1.25 倍，否则两台同分的车会把机组来回拉。投射交给威胁最高的 6 个
  （`Sense.SIGHT_CASTS`）。
* **弹按锚点距离**（`Systems/Seeker.cs`）：锚点 = 有信念时的凝视点，没有信念时是自己的
  眼睛。有信念就按到凝视点的距离排，这是齐射属性——四发弹各盯自己那个推定点，按角度排会把
  它们全引到最靠近那条线的同一台车上；没有信念时锚点是眼睛，就是今天的"最近的一台"。投射
  交给排在最前、看得见的那一个；这一支在信念新鲜时不跑（**新鲜的锁从不交易**）。

`world.lockable_units()` 的全表枚举在两处都换成网格盒，弹的每 tick 分配随之消失；这是本页
唯一的可测性能改动，用 `MECH_PERF=1 --check battle` 读。

### 3.5 数据链：一条规则，一支仪表

* `Datalink.run` 与 `Datalink.known` 不改：观测者仍是带 `datalink` 的车辆，一张单 bit 的
  当前观察并集。
* `Sight.Link` 是原 `Sense.link_wheel` 的搬家，规则逐条保留：只写**仅数据链可见**的接触、
  权重 `ThreatScore × DATALINK_THREAT`、4 km 硬上限、只对能打链路目标的头（`Crew.fires_on_link`）。
* **弹没有轮盘**，这是设计与机组的根本差别：一架巡飞弹与一发攻顶弹不发告警接收机、不记激光
  照射、也没有"哪边热"这张表。它们的观瞄只有自己的眼睛，所以 `Sight.Link` 不碰它们，
  `Sight.Scan` 对它们也没有第二来源——出膛后的发现只有物理视线（`seekers.md` §1.4 的规则）。
* **但弹的目击要写进链路**（§1.5）：`Seeker.run` 每刷新一次凝视点，就把那台写进本阵营的
  `link_seen`（`Datalink.report`，与车辆的观察同一条并集）。于是"这发弹看见了"对本方机组是
  可用情报，而弹自己仍然不读链路——单向，一条线。

### 3.6 意图：两套平台法，名字写全

`gaze_state` 一个字，词表按平台分段、名字写全（`Systems/Sight/Tags.cs`）：

| 头 | 词 | 含义 |
| --- | --- | --- |
| 机组 | `crew_target` | 手里有目标：压上去，每 tick 重写 |
| 机组 | `crew_alarm` | 轮盘最高格值得转，且头已到位 |
| 机组 | `crew_alarm_turn` | 值得转，但上一次摆头没走完 |
| 机组 | `crew_alarm_stay` | 那格就是当前这格，或高得不够 `SWITCH` |
| 机组 | `crew_sweep` | 轮盘全空：前半球最久没看过的那格 |
| 巡飞弹 | `loitering_munition_search` | 无锁：航向 + 三角波，−30° 俯角 |
| 巡飞弹 / 攻顶弹 | `seeker_stare` | 有锁：光轴压在凝视点上 |

三个意图系统的分工：

* `AI.Watch.run` 是机组的意图法，五支都在它手里：`crew_target` 读 `ai_tgt` 写方位 + 仰角，
  其余四支读轮盘写方位、`gaze_cmd` 的俯仰格恒 0。机组抬头的唯一原因是它在打一台站在山上的车。
* `Flights.LoiterSearch.run` 只回答巡飞弹的搜索；`Flights.SeekerStare.run` 只回答"有锁时
  压在凝视点上"，两发弹共用。攻顶弹除了 `seeker_stare` 之外没有别的意图法——一件不会搜索的
  武器不需要搜索律，"没有搜索律"在文件列表里看得出来。

顺序上 `SeekerStare` 排在两个搜索法之后：有锁就覆盖搜索，这是今天 `Seeker.track` 的"先保锁"
在意图侧的同一句话。

### 3.7 限速

一个系统，两个轴，速率在头上：

```csharp
var (yaw, pitch) = MathUtil.turn_toward(r.gaze, r.cmd, rate[0] * dt, rate[1] * dt);
c.gaze.set_pair(r.index, yaw, MathUtil.clamp(pitch, PITCH_MIN, PITCH_MAX));
```

一次写两格：两轴要么一起到，要么一起在途中（§2.1.1）。

| 头 | 速率 | 依据 |
| --- | --- | --- |
| 机组 | 150 °/s（`Watch.RATE`） | 今天就是这个数，唯一一个平台分支都没有的常数 |
| 巡飞弹 | 90 °/s | 扫描律斜率 60 °/s 加盘旋段航向转动 9.6 °/s（250 m 圈、38 s 一圈），1.5 倍裕量 |
| 攻顶弹 | 90 °/s | 只跟凝视点，速度不参与命中几何 |

意图的斜率一旦超过 `gaze_rate`，头会滞后、实际扫过的扇面变窄。这是**性质**而不是缺陷：一架头
能扫多快从此写在组件里，可以用 `--check drone` 的相位表验。

## 4. 等价性

| 项 | 结论 |
| --- | --- |
| 机组发现（锥 40°、`sight`、6 次投射、威胁序、1.25 倍门槛、白名单） | 同解 |
| 机组保持与遗忘（`Direct` 或链路 + `fires_on_link`，`Crew.MEMORY` 2 s） | 同解 |
| 机组轮盘（18 × 20°、三张表、目击 8 s × 0.5 × 威胁、`DATALINK_THREAT` 0.5） | 同解 |
| 巡飞弹识别距离 517 / 436 / 147 m，步兵永远认不出 | 同解（`resolve_range` 泛化自同一式子） |
| 巡飞弹扫描几何（±30°、60 °/s、−30° 俯角、`age` 的三角波） | 意图同解；实际光轴多一层 90 °/s 限速，滞后 < 0.5° |
| 攻顶弹重捕（3° 锥、到凝视点距离、`Sight.clear`、数据链不参与、先保锁） | 同解 |
| `Weapons.fire` 的三级信念播种（直接 / 数据链 / 记忆）写 `tgt_mem` / `tgt_vel` | 同解 |
| 机组窗口的俯仰 | **变**：40° 锥，40° 以上的目标不再被看见（平地无此目标） |
| 弹的候选枚举 | **变**：网格盒取代全表，每 tick 分配消失 |
| 攻顶弹重捕的距离上限 | **变**：`lock_range`（4 km），此前无上限；射程之外本来也打不到 |
| 弹的发现时机 | **变**：从制导 stage 内挪到同一个 tick 的前一个 stage，输入是同一份位置与同一个 `proj_age` |
| 两轴存成 `gaze` / `gaze_cmd` 两个 F2 | 同解：只是存储与读写的形状，律与数值都不动 |
| 弹的目击进入数据链 | **新机制**：攻顶弹机组可以把弹看见的车当链路接触来打（§1.5） |
| 快照与线路 | 不变（仍只写方位一格） |

## 5. 落地顺序

每一步都能构建、能跑检查，行为差异只在第 3 步之后出现。

1. **组件与原型**：注册 `OPTIC_COMPS`，`gaze_yaw` / `gaze_cmd` 由 F 改为 F2（第二格填 0），
   `Gunnery` 写 `gaze_eye`，顺手改掉六个读点（`Netcode` 两处、`Datalink` 两处、两个 harness）；
   机组仍跑旧的 `Watch` / `Sense`。`./dotnet.sh build` 零警告，`--check gaze` 与
   `--check battle` 同读数。
2. **`Sight.Slew`**：`Watch.turn` 变成两轴限速（俯仰恒 0）。`--check gaze` 同读数。
3. **`Sight.Scan` + `AI.Sense` 排序**：机组发现搬到共享几何上、窗口从方位带改成 40° 锥，
   `CrewRow.eye` 分支消失。`--check gaze` 同读数，新增一条"仰角 45° 的目标不进窗口"；
   `--check fcs` 同读数。
4. **弹上头**：`Core/Seeker.cs` → `Systems/Seeker.cs` 成 stage，候选改读候选表；
   `Flights/Look.cs` 里两个意图系统落地；`Drone.run` / `Top.run` 只读 `target` / `tgt_mem` /
   `stare_ok`。
   `--check drone` 六相位表逐格复现、`--check beam`（攻顶播种那一段）、`--check battle` 同读数。
5. **数据链搬家**：`Sense.link_wheel` → `Sight.Link`。`--check datalink`、`--check fcs` 同读数。

之后改文档与版本（§6）。

## 6. 文档与版本

* `docs/product/systems/ai.md` §1.3 / §1.4：窗口改成 40° 锥、头是两轴的、`gaze_state` 的名字表
  改成全名；§1.4 的"四根角"表里 `gaze_yaw` 变成两轴的 `gaze`，并写明它由 `Sight.Slew` 一次写两格。
* `docs/product/systems/seekers.md` §1.3 / §1.6：搜索的光轴与扫描角归"头的意图"，扫描速率归
  头；`tgt_mem` / `tgt_vel` 与 `Seeker.track` 的行为一字不改。
* `docs/product/systems/flight.md`：制导块里不再有搜索，弹的搜索指向 §1.6。
* `docs/plans/drone.md` §4.5 / §4.6 不再是权威；`docs/plans/flight_ecs.md` §8 补一句指向本页。
* `docs/dev/pipeline.md` 的 stage 表（多出两处调用点）、`docs/dev/ecs.md` 的原型表按新名更新；
  `Components.cs` 的 `gaze_yaw` 注释改成"头指向的方向（yaw, pitch）"。
* 上线的东西不变：`Netcode` 仍只写方位（`gaze` 的第一格），快照布局与带宽都不动。
* `MechServer.csproj` 版本：弹的目击进入数据链是一条新机制（§1.5），按**第二位**递增
  （1.46.0 → 1.47.0），第三位归 0。`docs/product/CHANGELOG.md` 顶部一条，写明这条机制与
  "机组窗口成为一个 40° 锥"这条边界变化。
* `docs/product/systems/seekers.md` 与 `sight.md` §1.7 各加一句：弹的观察进入并集；数据链
  不向弹回灌。

## 7. 验收

| 命令 | 判定 |
| --- | --- |
| `--check gaze` | 四支的状态字、150 °/s、轮盘目击寿命、记忆 2 s 与遗忘；新增"仰角 45° 的目标不进窗口" |
| `--check drone` | 六相位的首捕格数与斜距复现；新增"光轴相对意图的滞后"读数 |
| `--check beam` | 攻顶播种三段（无信念 / 有信念 / 断视线行走）与复锁 |
| `--check fcs` | 机组信念与链路目标的火控对照 |
| `--check datalink` | 链路方位的轮盘写入与 `DATALINK_THREAT` |
| `--check battle --minutes 12` | 实体普查与每 tick 开销不上升；`MECH_PERF=1` 逐分钟对照 |
| `./run_tests.sh` | `tests/cases/fcs.json`、`height.json` 不变 |

读数只用于判断量级（`AGENTS.md`），不作为基线做差分。

## 8. 风险

* **两个排序 stage 是唯一按平台分开的地方。** 它们各自成立的理由写在各文件头部，不能让"机组
  也按锚点排"或"弹也按威胁排"变成顺手的一行改动：前者丢掉威胁顺序，后者丢掉齐射属性。
* **scratch 的耦合**：`Sight.Scan` 填、排序 stage 读，一具头必须恰好被填一次、读一次。
  `world.gaze_tick` 守卫加 `ecs.validate()` 能抓住漏填，抓不住多填；每具头属于哪个排序系统由
  列集合决定，两者不相交。
* **两处调用点**：`Sight.Slew` 与 `Sight.Scan` 在 tick 里出现两次，各扫自己的原型。这是它们
  唯一需要解释的地方，两道链条的头部注释要说明"另一半在哪个块里"。
* **机组第一次有仰角自由度**：`AI.Watch` 的 `crew_target` 一支写仰角，其余四支写 0。这件事
  要在 `Watch.cs` 头部写清楚，免得后来有人把它当成"还没实现"。
* **`Seeker` 从被调用变成 stage**：它现在每 tick 一定跑一次，而今天只在制导 stage 跑——对
  正在飞的弹是同一件事，但"未出膛的弹不该被寻的"这条要由 `flying(hit_t)` 守住（今天在
  `Guidance` 里守了一次，搬过去之后只守一次）。

## 9. 范围外

* 弹被数据链cue、目标分配、散开侦察：一起做，本页只保证组件的形状不挡（弹的目击已经进链路，
  反向读取是下一个机制）。
* 巡飞弹的轮盘：不做，巡飞弹与攻顶弹都没有。
* 驾束弹戴头：不做，它的观瞄在发射者身上。
* `gaze_rate` 随平台分化：这次三处速率都是常数（机组 150 °/s、两种弹 90 °/s），分化是平衡
  改动。

## 10. 落地记录：与设计的偏差

实现完成于 1.47.0，下面四条与上面的设计不同，其余照原样：

* **候选枚举是共享函数，不是第四个 stage。** `Sight.Scan.candidates(...)` 由两个排序 stage 在
  需要时调用（机组在 AI 块、弹在飞行块），而不是一个把结果写进 world 级 scratch 的 pass。理由：
  每具头一 tick 只被一个排序 stage 消费一次，world 级的候选板只会多一个 tick 守卫和一份可能
  过期的数据；函数版没有这两样。scratch 只有网格盒的两条缓冲，由 `Scan` 自己复用。
* **报表里的"人"是三个分数的具名常量**（`Head.CAST_FRAC` 0.6 / `Head.CENTRE_FRAC` 0.5 /
  `Defs.AIM_ROOF` 0.78），而锥与识别距离统一按**甲板点**度量：弹量的那两个数（4° 锥、436 m
  环带）是敏感的，机组不是（40° 锥、3500 m 上差两米）。换过来就能让 `--check drone` 的首捕
  表逐格复现。
* **`stare_ok` 的含义收窄成"导引头有一个凝视点"**（锁着，或记忆在走），由 `Systems/Seeker.cs`
  写。意图系统不再碰它：`SeekerStare` 按它决定压点，`LoiterSearch` 按"没有锁"决定搜索；哪一
  种弹怎么用这个点由各自的制导律决定（`Drone` 无锁时不飞记忆，`Top` 照飞）。
* **顺手修了一处既有缺陷**：`Wheel.slot_of` 在方位恰为 ±π 时把"正后方"算成两格（`(π+π)/STEP`
  浮点上给 17.999998），于是正后方持续照射的激光永远武装不了 0.5 s。加半个 epsilon 修好，
  由 `--check gaze` 的 `laser` 一行守。

* **锁的判据比设计时宽了一条**：`Systems/Seeker.cs` 的"保持"除了弹自己的视线，也接受本方
  数据链对**发射车点名那台车**的当前观察（两者等价，见 `seekers.md` §1.3）。设计里写的是
  "出膛后只有弹体物理视线"，实测结果是齐射会退化：一发弹自己的视线一断就丢 id，退化成
  "看见谁打谁"，两台挨着的车在三度锥里几乎同向，几发弹全扑到同一台上（`--check datalink:
  link-volley`）。换车（acquire）仍然只要弹自己的视线，这一半没变。
