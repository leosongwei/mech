# 建模：Sculta 脚本 → GLB → 客户端

> **读者**：维护者（写模型、改模型、加新模型的人）
> **一句话**：一件模型怎么用 Sculta 写、怎么导出进仓库、怎么被客户端装成"每个可动组一次
> draw call"，以及这条路上每一步实际踩到过的坑。
> **代码**：`frontend/models/`（`.sculta` 与导出的 `.glb`）、`frontend/src/render/glb.js`、
> `render/rig.js`、`scene/models.js`、`frontend/webpack.config.js`
> **实例**：`frontend/models/apc.sculta`
> **核对**：1.55.4 / 2026-12-18

客户端装模型的机制（切组、合并、逐顶点色）写在 [client.md](client.md) §6.2；本页是**动手**
那一半：命令、约定、坑。

## 1. 工具与命令

`sculta-3d` 是 `frontend/package.json` 的**开发依赖**（WASM，零安装），CLI 在
`frontend/node_modules/.bin/sculta`。它自带语言说明，遇到不认识的语法先问它，不要猜：

```bash
cd frontend
./node_modules/.bin/sculta spec                 # 语言核心（约 485 token）
./node_modules/.bin/sculta spec --topic scene   # group / inst / pivot / decal
./node_modules/.bin/sculta spec --topic uv      # vcolor / unwrap / tangents
```

日常三条命令：

```bash
./npm.sh run models     # models/*.sculta -> models/*.glb（唯一进仓库的那条路）
# 预览：四视图 PNG + 矢量三视图 SVG + GLB，全部只读脚本、不碰仓库
./node_modules/.bin/sculta eval --strict --scene \
  --out /tmp/x.glb --render /tmp/x.png --draw /tmp/x.svg models/<name>.sculta
# 近景 / 单角度：--view iso|top|front|back|left|right，--size 700
./node_modules/.bin/sculta eval --strict --scene --render /tmp/t.png --size 700 --view iso models/<name>.sculta
```

* `.sculta` 与 `.glb` **都进仓库**：前者是事实来源，后者是它的产物（几十 KB，可由脚本重出，
  但浏览器与任何外部工具读的都是 `.glb`，所以不能只在构建时生成）。
* `--scene` 是**必须**的：不给它，`eval` 只导出**最后赋值的那一个部件**，一个多部件模型会默默
  变成一件。
* `--strict` 让每个部件必须水密（`WT=ok NM=0`）；`--draw` 的 SVG 是 1200×900 的矢量三视图，
  想在聊天/文档里贴图就先用 headless Chrome 栅格化：
  `google-chrome --headless=new --no-sandbox --disable-gpu --user-data-dir=/tmp/c --screenshot=/tmp/x.png --window-size=1200,900 file:///tmp/x.svg`。

## 2. 坐标系与单位

三套坐标只有一个换算：

| 场合 | 约定 | 备注 |
| --- | --- | --- |
| `.sculta` 脚本 | **Z 朝上**、X 朝前、**Y 朝左**（右手系）、米 | `units("m")` 写明单位 |
| `.glb`（glTF 2.0） | **Y 朝上**、X 朝前、Z 朝右 | 导出时由 sculta 换算：(x, y, z) → (x, z, −y) |
| 客户端 `compose` / `composeInto` | **+X 前、+Y 上、+Z 右** | 与 glTF 同向，所以 GLB 不用再转 |

* 左右**符号会翻**：一件在车上右手边的零件，在脚本里是**负的 y**；验收看的是客户端那一侧
  （+Z 右）。写脚本时按"脚本 Y 朝左"想，看结果时按"客户端 Z 朝右"核对。
* **原点定在实体自己的参考点上**（车体上通常是回转轴与地面的交点，与 `e.x/e.y/e.z` 对齐），
  不是包围盒中心——否则每辆车都要在发射器里补一个偏移。
* 米。`.glb` 里存的就是米，客户端按 1:1 画（`put` 的缩放三分量全是 1）。

## 3. 脚本写法与坑

按踩到的顺序：

1. **注释是 `#`**，不是 `//`。`//` 在 Sculta-Pipe 里是**整除**，写成 `// 车体` 会得到
   `ERR: line 1: '//' is floor division, not a comment`。
2. **`rot(rx, ry, rz)` 绕模型原点转**，不绕零件自己的中心。一个已经用 `move()` 放好的零件
   再 `rot` 会被甩出去。要绕一个点 `P` 转：`| move(-P) | rot(...) | move(P)`。
3. **`rot` 吃度数，`sin` / `cos` / `tan` 吃弧度**。`rot(0, 0, 35)` 是转 35°，写
   `rot(0, 0, 0.61)` 就是转 0.61°——摆姿态时最容易错的一项，症状是"转是转了，几乎看不出来"
   （包围盒只多出 0.01 m）。
4. **`loft` 沿 +Z 垒**，截面写在 XY 平面。要一件"沿 X 的长度方向、Y 是宽、Z 是高"的成形体
   就得摆轴向：`loft(截面 x=宽, y=高, z=长) | rot(90, 0, 90)`。轴向对不对不看图，看 `eval`
   打出的 `size=[...]` 与 `bbox`，一眼能判。
5. **实例原型名以 `_` 开头**。`inst(_part, at=[...])` 的 `_part` 不进 `scene.parts`；不加下划线
   的话原型自己也会被当成一个部件导出到原点上——复制出来的那一批全对，模型中心多出一件。
6. **组名与零件名不要撞**。`group("root/body/turret", ["turret", ...])` 会导出一个叫 `turret`
   的组节点和一个叫 `turret` 的网格节点，运行时按名字找会一次拿到两个（给关节施加旋转时
   两者一起转，整件被甩出去）。零件名取 `turret_box` 这样可区分的名字。
7. **相同形状会被去重成"单位网格 + 节点上的缩放"**（导出后节点的 `scale` 三分量不等）。
   静态没问题；**别让带非均匀缩放的节点成为旋转的祖先**，那会剪切变形。要一件一网格就在
   那个零件上写 `| pivot(...)`（引擎就绪模式会保留每件一份网格）。
8. **会动的部件靠 `group(path, [...], pivot=...)` 的 `pivot` 决定原点**，不是靠外加的平移。
   `pivot` 只把节点原点移到铰点上，**世界摆放不变**（导出前后逐部件比对世界包围盒一致），
   之后绕节点自身轴转才是关节。铰点取在那个部件真实转动的轴上——炮塔在回转轴、炮管在耳轴、
   观察头在自己的立柱轴——因为线上的角是**世界角**，发射器把它减去父节点就是本地角，
   原点错了就会绕错地方转。
9. **姿态渲染 ≠ 交付模型**。给可动件加 `rot` 是"拍一张姿态照"（包围盒会变成转过去后的轴对齐
   盒）；交付的是**静止姿势 + 层次**，姿态在引擎里由实体字段给。想做姿态图就单独写一份脚本
   副本，别把姿态写回模型源。
10. **一根长管/炮管要短到"从铰点到口部"**。铰点在壳体内部时，一件从壳体背面一直伸到口部的
    整管在抬起来时会在半途从壳体上表面穿出来。把铰点挪到靠前的位置（前板往后一段），
    长度就是铰点到口部这一段，抬到常用角度都从前板穿出。
11. **铰点的位置同时是模拟事实，两端各存一份**。模型脚本写的是几何，服务器写的是"弹从哪
    出来"（`Core/Defs.cs` 的常数 + `Systems/Weapons.cs::launch_geometry`），客户端写的是
    炮口闪光（发射器里的偏移）。三处必须一起改，否则弹与火球会悬在炮口前面或落在壳体内。
12. **`--strict` 只要求每个部件自身水密**，彼此可以相交（壳体与面板、座圈与顶盖本来就是叠着
    的）。`--critique` 的接触图会报 `INTERSECTING`，对游戏模型这是**预期**，不是缺陷。
13. **一个部件一个材质**：`glb.js` 只读每个网格的**第一个** primitive，多于一个直接抛错。
    要多种颜色就写多个部件，合并留给客户端（§4）。
14. **颜色**写脚本里的数（`(0.44, 0.46, 0.48)`），sculta 导出时会做 sRGB → 线性；
    `glb.js` 把线性解回 sRGB，所以客户端拿到的就是脚本里那几个数。`metallic` / `roughness`
    进 `.glb` 的 PBR 字段（给别人用），客户端不读。
15. **法线**是每面一份（一个盒子 24 个顶点，不是 8 个），正好是客户端着色要的平直着色；
    不要以为这是"没有法线"。

## 4. 从 GLB 到画面

* `render/glb.js`：拆 GLB 的 JSON / BIN 两个 chunk，读 accessor（含 `byteStride`），把节点树
  摊平成 `{ name, parent, mesh, t, r, s }` 的数组。**不读**贴图、动画、相机、蒙皮、材质扩展。
  读不了的（多 primitive 的网格、没有法线的网格、非 2.0 版本）**抛错**，不是跳过。
* `render/rig.js` 的 `cut()`：把节点树切成"会一起动的组"——`joints` 里点名的节点各自成一组，
  其余按最近的关节祖先归组（都归到根组）；`tint` 里点名的材质另起一组（颜色由调用方给，
  烘不进顶点色）。
* 组内零件在装载时**合并**：各自的静态祖先变换折进组的坐标系，材质色烘进逐顶点色 `aColor`。
  一次实例 = 一组，所以模型是**每组一条实例 / 一次 draw call**，与文件里有多少零件无关。
  文件按零件、按材质写，客户端的组由 `Rig` 的选项切——这是两件事。
* **关节角约定**：`pose` 里 `['<name>', 'y', a]` 是绕节点自身轴**右手**转。客户端的 yaw 把
  +X 转向 +Z，所以是**绕 +Y 的负角**；pitch 把 +X 抬向 +Y，是**绕 +Z 的正角**。线上送来的
  `turret_yaw` / `gaze` 是**世界角**，`pitch` 是仰角；发射器里先化成本地角（减去父节点那
  一级），关节名与轴由模型自己的节点名决定。
* **染色**：`tint` 组的顶点色是白的，`colors.<材质名>` 由发射器每帧写（阵营色之类）；
  不传就是文件里的颜色。
* **模型没装上就是空场地**：`models.<name> === null` 时发射器直接 `return`，不报错。
  `boot.js` 在第一帧之前 `await loadModels(renderer)`，所以正常情况不会看到这一帧空。
* **服务端要为 `.glb` 登记 MIME**：ASP.NET 的静态文件类型表里没有 `.glb`，未登记的扩展名
  直接 404（不是按 octet-stream 发）。`Net/Server.cs` 的 `FileExtensionContentTypeProvider`
  里那行 `{ ".glb", "model/gltf-binary" }` 就是这条。
* **webpack 拷 `.glb`**：`asset/resource` 规则 → `assets/models/<name>.glb`；`assets/` 是
  gitignore 的构建产物，所以 `.glb` 必须自己在 `frontend/models/` 里。`import url from
  '../../models/x.glb'` 拿到的就是 URL；`depgraph.mjs` 只看 `.js` 说明符，资源边不计。

## 5. 加一个新模型

1. `frontend/models/<name>.sculta`：原点放在实体原点，`units("m")`，每个可动部件一个
   `group(..., pivot=...)` 并给它一个**不会与零件重名**的组名，其余零件按"一起动"归组；
   `#` 注释，英文。
2. 先在命令行跑一次 `eval --strict --scene --out /tmp/x.glb --render /tmp/x.png`，看 `WT=ok`、
   看 `size`/`bbox`，再看 PNG/三视图。
3. `scene/models.js`：`models.<name> = new Rig(parseGlb(buf), (g) => renderer.addPrimitive(g, CAP),
   { joints: [...], tint: [...], cap })`；`joints` 里是节点名（也就是组的关节名），`tint` 里是
   材质名；把 `.sculta` 与 `.glb` 一起提交，并跑一次 `./npm.sh run models` 之外的重导确认一致。
4. 发射器（`scene/units/*.js`）：一条 `compose(POSE, e.x, e.y, e.z, e.yaw, 0, 1, 1, 1)` 的根矩阵、
   一组关节三元组、一张染色表，都是模块级复用缓冲（不按实体分配）。可动部件之外的东西**不要**
   在发射器里再画一遍。
5. 若换掉一个基本体搭的模型：把它的老代码与只被它用掉的 helper 一起删。共用的基本体表
   `primitives.js` 不动。
6. `cap` 是**同一组几何的实例数**（不是零件数），按场上同型号的件数定；多一种型号就多几条层，
   不要复用别的型号的层。
7. 若模型的某个尺寸同时是模拟事实（弹从哪出、眼在哪、命中球），把它写进 `Core/Defs.cs` 并让
   客户端在模型脚本里对齐（§3 第 11 条）。

## 6. 验收清单

按顺序，每条都能在命令行或浏览器里读到数：

1. `eval --strict --scene` 不报错，每个部件 `WT=ok NM=0`，`size`/`bbox` 与预期一致。
2. 看渲染：`--render` 四视图 + `--draw` 三视图；给可动件加姿态的副本再出一张，确认每个关节
   绕的是它自己的轴（铰点上的那两件中心要对上）。
3. Node 里跑一遍 `glb.js` + `rig.js`（无需浏览器）：用假的 `bodies`，打印每组的顶点数、世界
   包围盒与颜色，静止与摆好姿势各一次，确认组数、顶点数、染色、姿态四项都对。
4. 浏览器：`./dev.sh range` 起靶场，`g.show({ hull: '<unit key>' })` 摆一件（
   `showcase.units[0]` 的 `turret` / `gaze` / `pitch` 可以直接写）→ `g.freeCam({...})` 取景 →
   截图；再看 `g.renderer.stats.draws` 与 `bodies.opaque.filter(l => l.count > 0)`：模型应当
   是**每组一条实例**。
5. 战斗模式看一眼：阵营色与阵营相关的部件（`tint`）随玩家一侧变。

## 7. 已知限制

* 一个实例一个矩阵：整件模型不可能一次 draw call 画完，**每个可动组一次**是这条管线的下限；
  需要染色的那几件各自多一次。`WEBGL_multi_draw` / 间接绘制没接。
* 客户端只读位置、法线、索引、材质色：贴图、UV、蒙皮、动画、相机都不读，`.glb` 里的 PBR
  参数与 UV 只是给别人用的。
* 关节只有绕自身轴的转动（`x` / `y` / `z`），没有平移、约束或父子反解；`pivot` 就是铰点。
* 用基本体搭的模型（机甲、步兵、基地、残骸）还没有换成 GLB，两套并存。
