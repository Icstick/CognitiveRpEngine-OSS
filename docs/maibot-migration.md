# OneBot v11 陪伴接入与旧版 MaiBot 迁移指南

本文说明如何将 **CognitiveRpEngine** 接入 OneBot v11（如 NapCat / Lagrange / LLOneBot），以及如何安全迁移旧版 MaiBot 的 `worldbook.toml`、`ember.db`、`soul_ledger.json` 与 `soul_state.json`。

---

## 1. 安全切换原则：先影子观察，再正式接管

首次接入真实群聊或私聊时，强烈建议先开启 **Shadow Mode（外发抑制观察）**，并显式配置 `ONEBOT_OWNER_QQ` 与来源白名单：

```env
ONEBOT_SHADOW_MODE=1
ONEBOT_WS_URL=ws://127.0.0.1:3001
ONEBOT_ACCESS_TOKEN=your-onebot-token
ONEBOT_OWNER_QQ=100000001
ONEBOT_BOT_QQ=900000001
ONEBOT_BOT_ALIASES=千寻
ONEBOT_ALLOWED_GROUPS=700000001,700000002
ONEBOT_ALLOWED_PRIVATE_USERS=100000001
```

在 `ONEBOT_SHADOW_MODE=1` 下：
- 引擎正常接收 OneBot 事件、运行空气门控、Planner 与模型生成，但**不会向 QQ 发出任何真实消息**；
- 影子模式**只抑制 QQ 外发**，不是只读沙箱：Planner/模型调用、附件抓取、记忆提炼、时间线提交与 `onebot_audit_log` 写入仍会发生；`/soul` 与 `/ledger` 命令在影子模式下不会执行；
- 所有决策和影子草稿都会写入 SQLite 的 `onebot_audit_log` 表，可在 `/admin` 面板逐条核对回复频率、群聊介入时机和文风；
- 确认无误后，将 `ONEBOT_SHADOW_MODE=0` 并重启，或通过 `/admin` 后台即时关闭影子模式即可正式接管。

---

## 2. 防刷屏与多 Bot 共存配置

- **屏蔽群内其他 Bot**：设置 `ONEBOT_IGNORED_USERS`（或后台配置 `IgnoredBotQqIds`）。支持两种格式：
  - 全局屏蔽：`300000001`
  - 按群作用域屏蔽：`700000003:300000002`（仅在群 `700000003` 中视为 Bot，其他群按正常用户处理）
  - 被标记的 Bot 发言会以 `[昵称[Bot]]` 保留在上下文中，绝不会触发回复循环。
- **群聊节奏参数**：
  - `ONEBOT_DEBOUNCE_MS`（默认 `2500`）：合并连续刷屏消息；
  - `ONEBOT_UNMENTIONED_COOLDOWN_SEC`（默认 `30`）：未被点名时的最短冷却秒数；
  - `ONEBOT_UNMENTIONED_MIN_UNREAD`（默认 `4`）：未被点名时触发云端 Planner 评估所需的最少未读条数；
  - `ONEBOT_GROUP_FOLLOWUP_SEC`（默认 `0`，关闭）：角色刚发言后允许顺着接话的单次追问窗口秒数。

---

## 3. 旧版 MaiBot 数据无损迁移

引擎内置 `MaiBotLegacyMigrator` 与 REST 接口 `POST /api/maibot/migrate`（需携带管理员 Bearer Token）：

### 支持迁移的文件
| 旧文件 | 迁移目标 | 隔离与门禁保护 |
|---|---|---|
| `worldbook.toml` | 合并写入角色 `.cepack` 的 `Tier2LoreEntries` | 完整保留 `scope = "private"` 与 `scope = "both"`，私聊设定绝不泄漏到群聊 |
| `ember.db` | 导入为 `SensoryEskRow`（兼容 `fragment` 与 `ember_fragments` 表） | 自动过滤 `archived` 归档噪音，仅导入 `active` 碎片 |
| `soul_ledger.json` | 导入承诺（`promises`）、挂念（`nudges`）、避雷（`taboos`）、群聊经验（`air_lessons`） | 完整保留审批状态（`pending_approval` 不会自动生效，`rejected` 自动跳过） |
| `soul_state.json` | 恢复 6D 内稳态锚点（`closeness` / `barrier` / `warmth` / `energy` / `lingering` / `fluster`） | 自动钳位到合法边界 |

### 示例调用

```bash
curl -X POST "http://127.0.0.1:18001/api/maibot/migrate" \
  -H "Authorization: Bearer ${COGNITIVE_BEARER_TOKEN}" \
  -H "Content-Type: application/json" \
  -d '{
    "sessionId": "<your-companion-session-guid>",
    "characterId": "chihiro",
    "worldbookPath": "/data/legacy/worldbook.toml",
    "emberDbPath": "/data/legacy/ember.db",
    "soulLedgerPath": "/data/legacy/soul_ledger.json",
    "soulStatePath": "/data/legacy/soul_state.json"
  }'
```

---

## 4. 常用管理员指令（仅 `ONEBOT_OWNER_QQ` 可执行）

> 未配置非空 `ONEBOT_OWNER_QQ` 时，全部 `/soul`、`/ledger` 命令默认拒绝；只有与 `ONEBOT_OWNER_QQ` 完全一致的主人才可执行，且影子模式下不会执行命令。

在私聊或群聊中直接发送：
- `/soul status`：查看当前 6D 内稳态、生理节律与日常位置摘要
- `/ledger list`：查看当前生效的承诺、挂念、避雷与群聊经验
- `/sleep now`：手动触发一次受预算约束的 NREM/REM 睡眠整理
- `/shadow on` / `/shadow off`：动态切换影子模式

---

## 5. 本地 LoRA + 云端兜底（可选）

如果希望日常陪伴优先走本地微调模型（`llama.cpp`），在超时、服务不可用或输出违规（如纯括号旁白）时自动切换云端模型：

```env
COGNITIVE_GATEWAY=local-lora-fallback
COGNITIVE_LOCAL_LORA_URL=http://127.0.0.1:8089
COGNITIVE_LOCAL_LORA_ID=0
COGNITIVE_LOCAL_PLANNER_LORA_ID=-1
COGNITIVE_FALLBACK_URL=https://api.deepseek.com
COGNITIVE_FALLBACK_MODEL=deepseek-chat
DEEPSEEK_API_KEY=your-api-key-here
```

其中 `COGNITIVE_LOCAL_PLANNER_LORA_ID=-1` 表示群聊空气 Planner 直接使用云端模型，而角色正文优先使用本地 `lora_id=0`。
