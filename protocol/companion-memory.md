# 共同生活日记与可追溯记忆

游戏内原话、选择、工程修订及原生回执以 `saveId,eventId` 唯一写入本地 SQLite，保留游戏日、伙伴、分支和可用的要求、工程、命令 ID。公开聊天属于农场，私有解释随原伙伴身份隔离。成功、失败、零产出和未知数量各自保留；原始回执可按 ID 回查。

玩家可编辑的约定和伙伴笔记继续保存在 `companion-memory.json`。更正追加版本并以 `superseded_by`、`derivedFrom` 连接前后条目；无出处的旧记录标为 `unlocated`。带 `intent` 的长期约定须有玩家原话，活动工程读取有界的 `effectivePlayerConstraints`。历史解释不能证明当前物品、地形或工程完成。

F8 在已有 `life.memory.list/edit/state` 上使用可选 `journal`。游戏内通过 `consult.recall_memory` 查询 `notes`、`diary`、`season`、`growth` 或按 ID 读取 `evidence`。列表用 `nextOffset` 续页，大段证据按 `nextEvidenceOffset` 取连续 JSON 片段。已放弃的分支需要显式请求历史。撤下经历保留原始游戏记录和撤销标记。

后台每批至多处理 32 件新事件，每个有效游戏日默认限 128 件，由 `STARDEW_AI_MEMORY_DAILY_LIMIT` 调整。选定事件、可溯源的日记引用、当日已用额度和游标在同一 SQLite 事务提交，日摘要及季节回顾按仍可见的来源生成。维护使用本地规则。保存游戏时一并保存分支和序号，载入旧档按水位重新界定世界事实；未含水位的旧档按游戏日保守处理。

### 离线复现

- `python tools/benchmark_memory_recall.py --k 1` 与 `--k 3` 用相同的 18 个中文问题比较命中与原文定位。两个档位的 14 个正例全部命中并定位来源，4 个负例均留空。四个仅有近义表达的正例在关闭概念归一时命中 0 个，开启后命中 4 个。
- `python tools/evaluate-memory-archive.py --repeats 5` 回放 1、28、224 天，每组新增 12 条都只整理 12 条。固定的四个问题在旧笔记、原文与规则、加入每日整理、再加入季节回顾四种模式下分别答齐 1、3、4、4 项。季节回顾在这组任务上增加了可阅读的上下文，评分持平。
- `pytest runtime/tests/test_memory_project_trajectory.py` 重放春季立约、夏季修订、秋季重开原工程。确定性决策替身从实际送达的提示读取约束，两个场景分别检查原生铺装材料和采集位置；游戏内视觉与伙伴自主决策另行验收。
