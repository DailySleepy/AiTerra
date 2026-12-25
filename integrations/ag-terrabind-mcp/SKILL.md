---
name: aiterra
description: 使用 tb_* MCP 工具在泰拉瑞亚（Terraria / tModLoader）中操控 AiTerra 模组角色。当用户要求连接游戏、查看局势、挖矿、建造、钓鱼、打 Boss、联机或按任务清单自主玩泰拉瑞亚时激活。
---

# AiTerra 入口指南（Antigravity APP）

按当前身份三选一进入，**不要多读无关文档**：

1. **执行子代理（Runner）**：**不要读 `DISPATCHER.md`**；先调 `tb_connect` 获取游玩目录，再读游玩目录下的 `MANUAL.md`、`RUNNER.md` 和角色文件执行本棒任务。
2. **主对话 · 单上下文直玩**（用户明确要求「单上下文 / 不用子代理 / 直接玩」）：**不要读 `DISPATCHER.md`**；先调 `tb_connect(relay=false)` 获取游玩目录，再读游玩目录下的 `MANUAL.md` 和角色文件直接游玩。
3. **主对话 · 默认接力棒模式**（其余情况）：读取本文件同级目录的 `DISPATCHER.md`，按其中的调度规范执行。

- 游玩文档（`MANUAL.md`、`RUNNER.md`、`CAPABILITIES.md`）与角色文件（`aitrra-任务清单-<角色名>.md`、`aitrra-日记-<角色名>.md`）均位于 `tb_connect` 返回的游玩目录中（连上世界后自动同步并初始化）。
- **严禁翻阅游玩目录以外的项目源码或日志文件**（本文件同级目录的 `DISPATCHER.md` 除外）。
