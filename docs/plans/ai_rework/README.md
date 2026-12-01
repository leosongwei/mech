# AI 重构执行看板

> 依据：`docs/plans/mech_AI_rework.md`（设计稿）。本文件只记录**执行状态**，
> 压缩上下文后先读这里，再读设计稿对应章节与 `notes.md`。
> 分支：`dev/1.49.0-ai_tasks`（从 main 切出，起点 1.48.0，终点 1.49.0）。

## 状态总览

| 阶段 | 内容 | 状态 |
| --- | --- | --- |
| A | 所有权与可观测性（到达结果、路线代次、`WorkGate`、总弹量读数） | 完成 |
| B | 机甲任务组件 + 队列 + 执行；Front/Raid 迁为策略 | 完成 |
| C | 补给（`AiSupplyPolicy` + `AiSupply`）与队列恢复；`--check supply` | 完成 |
| D | 并行行为槽（`AiFire` / `AiDisperse` / `AiObserve` / `AiManeuver` / `CrewDrive`） | 完成 |
| E | 产品文档、CHANGELOG、版本 1.49.0、`docs/dev/` | 完成 |

## 验收读数（2026-12-01，本分支）

| 命令 | 读数 |
| --- | --- |
| `dotnet.sh build` | 0 警告 |
| `--check supply` | 41 ok / 0 failed |
| `--check battle --minutes 12` | 507 死 / 23053 发 / 6.43 ms·tick；补给漏斗 锁定 49 / 服务 10 / 完成 9（1.48.0 同参数 537 / 19565 / 5.95） |
| `--check stuck --minutes 6` | 末尾判词 "no crewed hull was ever ordered somewhere and still for 120 s…" |
| `--check nav` | 三台 APC 各 240 s 走 6.4 km，低于 10 % 极速 1.4 s；绕行 1374/1373 |
| `--check range --minutes 2` / `beam` / `drone` | 与 1.48.0 同形，无异常 |
| `run_tests.sh cs` / `js` / `compare` | 13 passed / 0 failed；42 cases compared, 0 differ |
| `npm.sh run build` | webpack compiled successfully（版本号已盖为 1.49.0） |

## 与设计稿的偏差

见 `notes.md` §3（三处：`Paths` 仍直接落地但带代次校验；`Shop` 未抽出 helper；
`RELEASE_LOITER_ALL` 有执行者与读数但当前没有策略发布它）。
