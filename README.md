# CognitiveRpEngine

**CognitiveRpEngine** 是一套基于 **.NET 10 (C# 14) + SQLite WAL** 的开源双模认知角色扮演与长期陪伴引擎，将**剧情酒馆工作台（Narrative / Tavern Workbench）**与**常驻活人陪伴智能体（Living Companion / OneBot v11 Agent）**统一在同一套严格分层、低内存、KV-Cache 友好的认知内核之上。

> **设计目标**：不靠堆砌长 Prompt 硬撑人设，而是把记忆、时间、边界、生理节律、日常行程、群聊空气感与离线睡眠巩固做成确定性的本地状态机与可审计存储，让小尺寸模型或云端通用模型都能长期稳定地「活着」。

---

## 核心特性

### 双模式统一架构
| 模式 | 定位 | 专属子系统 |
|---|---|---|
| **Narrative / Tavern 模式** (`Drivers.Theatre`) | 本地酒馆工作台、长篇剧情演绎、多角色同台 | `Storylet` 剧情节拍导演、二阶认识论信念（`PretendUnaware` / 秘密隔离）、幕后进度钟（Progress Clocks）、POV 隔离与 `@角色:` 潜台词解析、SillyTavern CCv3 / PNG / CHARX / RisuM 导入 |
| **Companion 模式** (`Drivers.Companion`) | 长期常驻陪伴、QQ 群聊 / 私聊（OneBot v11） | 六维内稳态（亲近/心防/暖度/精力/余韵/局促）、Borbély 睡眠债与血糖/咖啡因生理节律、**零 LLM 成本日常行程引擎**（路线图移动 + 跨天读书进度）、群聊空气门控 + 云端轻量 Planner、承诺/挂念/避雷台账 |

### 统一认知内核 (`CognitiveRp.Kernel`)
- **分支时间线 DAG + 滑动热窗口**：原生支持树状分支回溯（Swipe / Branch / Rewind），并通过可配置的热节点窗口（Hot Window）限制常驻时间线占用，降低长期运行的内存压力（实际峰值取决于模型网关与负载，需按部署实测）。
- **KV-Prefix 锁定四层舞台拼装（`StageAssembler`）**：
  - `Tier-0a / 0b`：世界观与角色卡静态前缀（自动剥离 `{{time}}` 等动态宏，保护 KV Cache 命中率）；
  - `Tier-1a / 1b`：历史 Epoch 摘要块 + 热对话滑动窗；
  - `Tier-2`：按预算动态注入的临时尾部（检索记忆、世界书、内稳态/生理/日程微提示、当前发言）。
- **本地静态向量混合检索（`M2V1`）**：内置 `data/m2v_bge_zh_256.bin`（256 维 float16 静态向量，11,120 条词表条目均来自 `BAAI/bge-small-zh-v1.5` 的 MIT 公开词表，约 5.8 MB，零网络依赖的本地检索），与 BM25 词法召回融合，支持语义去重与无损重算回滚。
- **全局共享记忆层 + 严格隐私隔离**：跨会话共享人设规则与公开常识，同时硬性阻断私聊内容与私密世界书（`scope="private"`）泄漏至群聊。
- **离线睡眠导演（`SleepDirector`）**：NREM 阶段压缩旧轮次、提炼事实、合并重复记忆；REM 阶段支持风格边界检查（`VoiceCraftLinter`）与盲测探针，严格遵守每夜 Token 预算上限。
- **多网关推理抽象（`ModelGateway`）**：支持 DeepSeek（含 Prefix Cache 统计与 GIF 预拦截）、OpenAI 兼容 API、本地 `llama.cpp`、以及**本地 LoRA + 云端自动兜底**混合路由；内建 DPO 偏好数据加密采集。
- **内置 WebUI 控制台（`/admin` & Workbench）**：实时查看 6D 情绪状态、生理与日常行程、记忆/全球规则、热更新运行参数、导入导出 `.cepack`、手动覆盖地点/阅读进度。

---

## 系统架构

```mermaid
flowchart TB
    subgraph Channels["入口层 (Workbench / Channels)"]
        WB["WebUI 工作台与 /admin 控制台"]
        OB["OneBot v11 网关 (NapCat / Lagrange)"]
    end

    subgraph Drivers["双模驱动层 (仅依赖 Kernel.Abstractions)"]
        TD["TheatreDriver (剧情/酒馆模式)"]
        CD["CompanionDriver (陪伴/日常模式)"]
        LIFE["CompanionLifeEngine (零LLM路线/读书)"]
        PHYS["6D内稳态 + Borbély生理节律"]
        CD --- LIFE
        CD --- PHYS
    end

    subgraph Kernel["统一认知内核 (CognitiveRp.Kernel)"]
        DAG["TimelineDagStore (分支DAG + 热窗口)"]
        RET["HybridRetrievalPipeline (BM25 + 本地M2V1)"]
        STAGE["StageAssembler (Tier 0/1/2 KV前缀锁定)"]
        CEPACK["CepackStore (.cepack / CCv3 / CHARX)"]
        GLOBAL["GlobalSharedMemoryStore (跨会话共享层)"]
        SQLITE[("SQLite WAL 单写者存储")]
        DAG --- SQLITE
        CEPACK --- SQLITE
        GLOBAL --- SQLITE
    end

    subgraph Async["推理与离线巩固"]
        GW["ModelGateway (DeepSeek / OpenAI / llama.cpp / LoRA+Fallback)"]
        SLEEP["SleepDirector (NREM压缩 / REM质检 / 预算守卫)"]
    end

    WB --> TD
    WB --> CD
    OB --> CD
    TD --> Kernel
    CD --> Kernel
    STAGE --> GW
    DAG --> SLEEP
    SLEEP --> SQLITE
```

---

## 仓库结构

```text
CognitiveRpEngine/
├── src/
│   ├── Kernel.Abstractions/     # 核心契约、零实现依赖边界（受架构测试强约束）
│   ├── Kernel/                  # DAG 存储、混合检索、M2V1 静态向量、StageAssembler、.cepack 编译器
│   ├── Drivers/
│   │   ├── Theatre/             # 剧情/酒馆模式：Storylet 导演、二阶信念、幕后进度钟
│   │   └── Companion/           # 陪伴模式：6D 内稳态、生理节律、零LLM日常引擎、空气门控
│   ├── ModelGateway/            # DeepSeek / OpenAI / llama.cpp / Local-LoRA+Fallback / 多模态
│   ├── SleepDirector/           # NREM/REM 离线睡眠巩固、文风检查、盲测探针
│   ├── Channels/OneBot/         # OneBot v11 WS 接入、群聊防刷屏/戳一戳/指令路由、旧数据迁移
│   └── Workbench/               # ASP.NET Core 宿主、REST/SSE API、WebUI 工作台与 /admin 控制台
├── tests/
│   ├── CognitiveRp.UnitTests/   # 120 项单元测试（含架构边界、并发、记忆、生理、OneBot 回归）
│   └── CognitiveRp.EvalSandbox/ # 确定性管线评测：虚拟时钟、隔离/承诺锚点、检索装配与状态哈希
├── examples/
│   └── chihiro_sample.cepack    # 开箱即用的示例角色包「千寻」（含世界书/日程/路线图/书单）
├── data/
│   └── m2v_bge_zh_256.bin       # 中文 256 维静态词向量（公开 BGE 词表子集，11,120 条）
├── deploy/                      # Dockerfile 与 docker-compose.yml
├── training/                    # 可选 SimPO / LC-DPO 本地微调与探针门禁脚本（Python）
└── docs/                        # 迁移指南与运维文档
```

---

## 快速开始

### 前置要求
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（或 Docker）
- 任一支持 OpenAI Chat Completions 协议的模型端点（DeepSeek、OpenAI 兼容服务或本地 `llama.cpp`）；也可使用 `--gateway=mock` 零成本本地试跑。

### 方式一：本地启动酒馆工作台（最简体验）

```bash
# 1. 使用 Mock 网关免 Key 体验；--no-launch-profile 确保下面的 --port 生效
#    （原生进程不自动读取 .env；切到 --gateway=deepseek 前请在当前 shell 导出 DEEPSEEK_API_KEY）
dotnet run --no-launch-profile --project src/Workbench/CognitiveRp.Workbench.csproj -c Release -- \
  --gateway=mock \
  --port=18001 \
  --db=./cognitive_rp.db \
  --dpo-key=./dpo_staging.key
```

启动后访问：
- 角色扮演工作台：`http://127.0.0.1:18001/`
- 管理与诊断台：`http://127.0.0.1:18001/admin`（同源回环页面自动取得随进程生成的 Bearer Token；也可在启动前通过环境变量 `COGNITIVE_BEARER_TOKEN` 显式指定，日志不会打印它）
- 健康检查：`http://127.0.0.1:18001/health`

可在工作台直接导入自带示例角色包 [`examples/chihiro_sample.cepack`](examples/chihiro_sample.cepack)，或直接拖入 SillyTavern `.png` (CCv3) / `.charx` / `.risum` 角色卡，引擎会自动编译为 `.cepack`。

### 方式二：Docker Compose 部署（含 OneBot v11 陪伴接入）

```bash
cp .env.example deploy/.env
# 编辑 deploy/.env：填入 DEEPSEEK_API_KEY、ONEBOT_WS_URL、ONEBOT_OWNER_QQ、ONEBOT_BOT_QQ
# 首次接入建议保持 ONEBOT_SHADOW_MODE=1（仅抑制外发；模型调用、记忆落库与审计仍会发生）
# 注意：ONEBOT_ALLOWED_GROUPS / ONEBOT_ALLOWED_PRIVATE_USERS 留空表示不限制来源；生产请显式填写白名单
# /soul、/ledger 命令要求非空 ONEBOT_OWNER_QQ，主人未配置时全部拒绝；影子模式下不执行命令

cd deploy
docker compose up -d --build
```

查看运行状态：
```bash
curl http://127.0.0.1:18001/health
```

> 从旧版 MaiBot 迁移世界书、记忆碎片与状态台账的完整步骤见 [docs/maibot-migration.md](docs/maibot-migration.md)。

---

## `.cepack` 角色资产规范

`.cepack` 是确定性 ZIP 容器（`format: "cognitive_card_v1"`），将角色静态人设与动态驱动参数解耦打包：

| 包内路径 | 作用 |
|---|---|
| `manifest.json` | 协议版本、`character_id` 与角色名称 |
| `tier0_genesis.json` | 冻结静态前缀 `tier0a_world` 与 `tier0b_actor` |
| `dynamics.toml` | 6D 内稳态基线、半衰期与下限配置 |
| `routine_affordances.toml` | 按时段分布的生活残影素材 |
| `lore/entries.jsonl` | 按关键词触发的世界书（支持 `scope: "private" \| "both"`） |
| `storylets/pack.jsonl` | Narrative/Theatre 模式的剧情节拍与底线承诺锚点 |
| `epistemic_pov.json` | 初始二阶信念、幕后进度钟与台账种子（Companion 模式自动隔离 Theatre 种子） |
| `life/catalog.json` | 角色自定义地图地点、双向路线与跨天书单（未提供时回退至内置默认目录） |

---

## 测试与确定性评测沙盒

```bash
# 运行全部 120 项单元测试（包含架构边界隔离、并发安全、M2V1 检索、生理与日程引擎）
dotnet test tests/CognitiveRp.UnitTests/CognitiveRp.UnitTests.csproj -c Release

# 运行确定性管线评测沙盒（虚拟时钟前进、秘密隔离、承诺锚点、检索/装配与状态哈希不变量；
# 不等同于对真实 LLM 的生成质量评测）
dotnet test tests/CognitiveRp.EvalSandbox/CognitiveRp.EvalSandbox.csproj -c Release
```

---

## 开源协议与致谢

### 开源协议
- 本项目源代码采用 **[Apache License 2.0](LICENSE)** 开源。
- 随仓分发的静态中文词向量 [`data/m2v_bge_zh_256.bin`](data/m2v_bge_zh_256.bin) 的词表条目来自 [BAAI/bge-small-zh-v1.5](https://huggingface.co/BAAI/bge-small-zh-v1.5) 的公开词表（MIT License）；上游版权与许可全文见 [NOTICE](NOTICE)。

### 致谢与参考项目

> **来源与许可说明**：CognitiveRpEngine 的源代码采用 **.NET 10 / C# 14** 编写。本仓库中随源码分发的上游相关资产为 [`data/m2v_bge_zh_256.bin`](data/m2v_bge_zh_256.bin)：其 11,120 条词表条目来自 **MIT** 协议的 `BAAI/bge-small-zh-v1.5` 公开词表，上游版权与许可全文见 [NOTICE](NOTICE)。下方列出的其余项目（特别是 **GPL-3.0 / AGPL-3.0** 协议项目）仅在前期架构调研中用于问题诊断、思路对照或外部数据/通信格式互操作，**本仓库未复制、翻译、链接或打包任何 GPL/AGPL 源码与二进制依赖**。

#### 酒馆生态与角色卡协议
- [SillyTavern/SillyTavern](https://github.com/SillyTavern/SillyTavern) (`AGPL-3.0`) — 角色扮演工作台生态互操作与上下文前缀缓存（KV Cache）失效机理对照分析
- [kwaroran/character-card-spec-v3](https://github.com/kwaroran/character-card-spec-v3) (`MIT`) & [kwaroran/RisuAI](https://github.com/kwaroran/RisuAI) (`GPL-3.0`) — Character Card V3 (`ccv3`)、`CHARX` 与 `RisuM` (`RPack`) 外部角色资产格式互操作兼容
- [vegu-ai/talemate](https://github.com/vegu-ai/talemate) (`AGPL-3.0`) & [enclavum/otaku](https://github.com/enclavum/otaku) (`AGPL-3.0`) — 多角色场景导演、视角感知与上下文装配模式的对比研究
- [senjinthedragon/Smart-Memory](https://github.com/senjinthedragon/Smart-Memory) (`AGPL-3.0`)、[EvaL3n4/SillyTavern-STARmem](https://github.com/EvaL3n4/SillyTavern-STARmem) (`Apache-2.0`)、[Myrkr146/chronicle-sillytavern](https://github.com/Myrkr146/chronicle-sillytavern) (`AGPL-3.0`) — 长程角色记忆、认识论秘密隔离与分支回溯（Swipe）状态一致性的对比分析

#### 分支时间线与互动戏剧导演
- [felixchaos/rpg-roleplay-platform](https://github.com/felixchaos/rpg-roleplay-platform) (`AGPL-3.0-or-later`) — 行级 Append-Only Copy-on-Write（`born` / `retired` 墓碑标记）分支状态存储思路对照
- [inkle/ink](https://github.com/inkle/ink) (`MIT`) & [YarnSpinnerTool/YarnSpinner](https://github.com/YarnSpinnerTool/YarnSpinner) (`MIT`) — 轻量状态叠加补丁（StatePatch）与基于显著性/特指度的 Storylet 确定性筛选机制启发
- [johnnie193/Open-Theatre](https://github.com/johnnie193/Open-Theatre) (`MIT`) & [Speeditidious/CoDi](https://github.com/Speeditidious/CoDi) (`MIT`) — Director-Actor 互动戏剧分层控制架构参照

#### 常驻陪伴、麦麦生态与通信协议
- [MaiM-with-u/MaiBot](https://github.com/MaiM-with-u/MaiBot) (`GPL-3.0`) 及社区生态 [ShuangziG/maibot-body-emulator](https://github.com/ShuangziG/maibot-body-emulator) (`MIT`)、[ilworkcn/maiweave](https://github.com/ilworkcn/maiweave) (`GPL-3.0`) — 常驻群聊陪伴交互、读空气门控、生理与日常行程理念对照及旧版数据平滑迁移互操作
- [botuniverse/onebot-11](https://github.com/botuniverse/onebot-11) (`公开通信协议规范`) — OneBot v11 事件与 WebSocket 通信接口标准

#### 静态词向量蒸馏
- [MinishLab/model2vec](https://github.com/MinishLab/model2vec) (`MIT`) & [BAAI/bge-small-zh-v1.5](https://huggingface.co/BAAI/bge-small-zh-v1.5) (`MIT`) — 本地零依赖静态词向量蒸馏方法与中文语义模型底座（详见 [NOTICE](NOTICE)）
