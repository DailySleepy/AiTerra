# AiTerra `tb_*` 工具与 HTTP 实现参考手册

> 本手册面向开发者与人类玩家，完整收录 AiTerra MCP/插件暴露的全部 **55 个 `tb_*` 工具**、参数说明，以及每个工具在底层调用的 **HTTP 接口** 与 **C# 模组源码实现位置**。

## 调用链路与通用机制

```text
Agent (Antigravity / Python SDK / DSH)
  └─▶ MCP Server: integrations/ag-terrabind-mcp/server.mjs
        └─▶ 工具实现层: integrations/dsh-terrabind-tools/lib/index.js (54 个 tb_* 工具)
              └─▶ HTTP (默认 http://127.0.0.1:17878)
                    └─▶ AiTerra 模组内嵌服务: Infra/HttpServerSystem*.cs & Infra/*Http.cs
```

- **HTTP 方法规则**：工具层统一通过 `tb(path, payload, timeout)` 发起请求——`payload` 为空时发 `GET`，非空时发 `POST`（`Content-Type: application/json`）。若刚进世界快照尚未生成（HTTP 503 `snapshot_pending`），只读请求会自动重试。
- **同步等待与 `noWait`**：耗时动作（导航、挖矿、砍树、建造、钓鱼等）默认阻塞 20~30 秒轮询对应 `*_status` 接口；传 `noWait=true` 会立即返回，由模组后台执行并在结束时通过 `/events` 推送 `task_done` / `nav_done`。
- **期间事件附加**：绝大多数 `tb_*` 工具返回时，插件会自动调用 `GET /events` 拉取游标后的增量事件，并以摘要形式附在结果末尾。
- **防空转护栏**：只读/等待类工具（`tb_wait`、`tb_observe`、`tb_grid`、`tb_events`、`tb_nav_status`、`tb_situation`、`tb_loadout`、`tb_combat_log`、`tb_watch`）连续调用 3 次后，第 4 次会被插件拦截。
- **完整原始 HTTP 文档**：未封装为独立 `tb_*` 的其余底层端点（如 `/arena_build`、`/hellevator`、`/hunt`、`/reforge` 等）见 [`CAPABILITIES.md`](CAPABILITIES.md)，均可通过 `tb_call` 直接调用。

---

## 速查总表（共 54 个工具）

### 一、事件、等待与连接管理

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_wait`](#tb_wait) | 等游戏里下一件值得处理的事：任务结束、导航到达或失败、死亡、Boss 出现或消失、血低、背包满、天黑、NPC 入住、游戏停了一分钟以上又… | `GET /events`、`GET /state`、`GET /team` 等 4 个 |
| [`tb_events`](#tb_events) | 看自上次以来游戏里发生了什么（不等、不动人） | `GET /events` |
| [`tb_watch`](#tb_watch) | 开关事件自动推送（默认关，on=true 打开；也可以在插件配置里写 push: true） | （纯插件本地状态 + 后台 GET /events） |
| [`tb_connect`](#tb_connect) | 看或换现在连的游戏 | `GET /team`、`GET /events` |
| [`tb_call`](#tb_call) | 直接调用 AiTerra 的任意 HTTP 原语（高级） | `GET / POST <args.path>` |

### 二、感知、地图与局势分析

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_observe`](#tb_observe) | 读取当前玩家状态 | `GET /state` |
| [`tb_grid`](#tb_grid) | 看周围 | `GET /perception_grid`、`GET /state` |
| [`tb_map`](#tb_map) | 读取任意矩形区域的地形（ASCII），不依赖玩家位置 | `GET /map_rect` |
| [`tb_find`](#tb_find) | 搜索宝箱、生命水晶和墓碑，默认以玩家为中心 200 格 | `GET /find` |
| [`tb_situation`](#tb_situation) | 手上没事、想决定下一步时调用：列出现在能做的事（前置够不够、大概多久、危险、能得到什么）、差一步的事和缺什么、下几个 boss 的召唤条… | `GET /situation` |
| [`tb_loadout`](#tb_loadout) | 开局盘点（进游戏第一件事、上下文压缩后用 full=true；30 分钟内再调只回和上次比变了的那几项）：更好的体验的规则（几瓶算无尽、… | `GET /loadout` |
| [`tb_combat_log`](#tb_combat_log) | 看自动战斗有没有出手、有没有把人带走 | `GET /combat_log` |

### 三、导航与兴趣点（POI）

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_nav`](#tb_nav) | 让角色走到世界格 (gx, gy)，gy 是脚所在行 | `POST /nav_recede`、`GET /nav_recede_done`、`GET /nav_recede_stop` |
| [`tb_nav_status`](#tb_nav_status) | 查导航走到哪了，不动角色 | `GET /nav_recede_done`、`GET /state`、`GET /nav2/status` |
| [`tb_poi`](#tb_poi) | 兴趣点：把世界里的地方记下来，以后按名字直接去，不用记坐标 | `GET /poi`、`POST /poi_add`、`POST /poi_remove` 等 7 个 |

### 四、采集、挖掘与探索

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_mine`](#tb_mine) | 挖掉世界格 (x, y) 这一格，矿、生命水晶都行，给到树上就砍树根 | `POST /mine_tile`、`GET /harvest_status`、`POST /harvest_stop` |
| [`tb_chop`](#tb_chop) | 自动砍附近的树：找树、走过去、用背包里最好的斧子砍树根、捡掉落的木材，一棵接一棵 | `POST /chop`、`GET /harvest_status`、`POST /harvest_stop` |
| [`tb_mine_vein`](#tb_mine_vein) | 把一坨矿全部挖完：同种矿连在一起的都算，够得着的站着挖，够不着自己走过去或挖过去，掉落的矿石也捡起来 | `POST /mine_vein`、`GET /harvest_status`、`POST /harvest_stop` |
| [`tb_mine_lookup`](#tb_mine_lookup) | 挖掘查询表：用名字（中文名或英文名，比如 明胶水晶、阿比盖尔的花、蛛网、水晶碎块）查物品 id，同时告诉你它从哪种方块挖出来、身边有几处… | `GET /mine_lookup` |
| [`tb_mine_item`](#tb_mine_item) | 按物品 id 挖:一条一条矿脉挖，先挑走得到的、近的，整条挖完再换下一条;一条 30 秒没进展就拉黑换下一条，不会再几百秒不动 | `POST /mine_item`、`GET /harvest_status`、`POST /harvest_stop` |
| [`tb_dive`](#tb_dive) | 下水拿东西：潜到 (x, y) 挖掉这一格，矿连着的一坨一起挖，掉落捡回来，再回到出发的地方 | `POST /dive`、`GET /harvest_status`、`POST /harvest_stop` |
| [`tb_smash_orb`](#tb_smash_orb) | 用锤子砸暗影珠或猩红之心：自己走到够得着的地方，换背包里最好的锤子砸，掉落捡回来 | `POST /smash_orb`、`GET /harvest_status`、`POST /harvest_stop` |
| [`tb_bomb_orb`](#tb_bomb_orb) | 用粘性炸弹给暗影珠或猩红之心开墙，镐挖不动黑檀石、猩红石时用：走到离珠子最近能站的地方，把粘性炸弹贴到珠子那边，扔完跑开，炸开一层就走近… | `POST /bomb_orb`、`GET /bomb_orb_status`、`POST /bomb_orb_stop` |
| [`tb_loot`](#tb_loot) | 去捡地上怪物掉的东西（打完 boss 捡战利品就用这个）：boss 掉落、稀有的先捡，再按远近，一件件走过去等原版吸进包；没吸过来贴近再… | `POST /loot_go`、`GET /loot_go_status`、`POST /loot_go_stop` |
| [`tb_clean`](#tb_clean) | 用环境改造枪净化一片（治腐化/猩红）：自己按住枪、光标对准射程内最近的腐化格喷，喷干净这一片再走到下一片，路上一进射程就停下接着喷；有怪… | `POST /clentaminate`、`GET /clentaminate_status`、`POST /clentaminate_stop` |

### 五、战斗、Boss 与事件

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_fight`](#tb_fight) | 攻击附近的敌人 | `POST /fight` |
| [`tb_weapon`](#tb_weapon) | 查看或设置自动战斗职业绑定、角色独立武器推荐/拉黑、单武器锁定与实测扣防 DPS | `POST /weapon_class`、`POST /weapon_priority`、`POST /weapon_only` |
| [`tb_halt`](#tb_halt) | 立即停止正在进行的动作（导航、挖掘、建造） | `POST /halt`、`POST /manual` |
| [`tb_recall`](#tb_recall) | 回城：用魔镜传回出生点或床（冰雪镜、手机、贝壳电话也行，最后才用回忆药水） | `POST /recall`、`GET /recall_status`、`POST /recall_stop` |
| [`tb_summon`](#tb_summon) | 用召唤物召 boss（机械魔眼、机械蠕虫、机械骷髅头、可疑眼球、明胶水晶……按名字或物品 id） | `POST /summon`、`GET /summon_status`、`POST /summon_stop` |
| [`tb_mimic_summon`](#tb_mimic_summon) | 召宝箱怪：自己在身边放一个空箱子 → 原版开箱 → 把一把夜光钥匙(腐化/猩红宝箱怪)或光明钥匙(神圣宝箱怪)放进第 1 格 → 关箱，… | `POST /mimic_summon`、`GET /mimic_summon_status`、`POST /mimic_summon_stop` |
| [`tb_dd2`](#tb_dd2) | 撒旦军队（旧日军团）一条龙，**打撒旦军队只用这个** | `GET /dd2_check`、`POST /dd2_start`、`GET /dd2_status` 等 4 个 |

### 六、交易、合成与物品操作

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_buy`](#tb_buy) | 找 NPC 买东西：自己走到 NPC 身边（NPC 会走动；开店失败会重读它的位置再走，最多 4 轮，失败时写最后一次原因），打开商店，… | `GET /state`、`POST /shop_open`、`GET /shop_state` 等 6 个 |
| [`tb_sell`](#tb_sell) | 卖东西给 NPC：自己挑价钱最好的开店 NPC（心情越好卖得越贵，差不多的挑近的），走过去开店，一格一格卖，卖完关店，报卖了什么、得了多… | `POST /sell`、`GET /sell_status`、`POST /sell_stop` 等 6 个 |
| [`tb_craft`](#tb_craft) | 合成物品（内部名或中文名，如 IronAnvil、工作台） | `POST /craft` |
| [`tb_hold`](#tb_hold) | 把一件东西拿到手上，背包 10 号以后的也行，会自动换到热键栏 | `POST /hold` |

### 七、储物与箱子管理

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_stash`](#tb_stash) | 背包快满时用：把用不上的东西存进箱子，一个箱子满了换下一个 | `POST /stash` |
| [`tb_stash_take`](#tb_stash_take) | 从附近的箱子取东西：按名字找到放着它的箱子，走过去取回背包 | `POST /stash_take` |
| [`tb_stash_list`](#tb_stash_list) | 看附近箱子里都有什么、每个箱子还剩几格 | `GET /stash_list` |
| [`tb_stash_chests`](#tb_stash_chests) | 查以前存过东西的箱子里现在有什么，不限距离，不走路 | `GET /stash_chests` |
| [`tb_storage_room`](#tb_storage_room) | 就地盖储物室：两层地板、工作台、火把和最多 6 个箱子，放在脚下这一片 | `POST /storage_room`、`GET /storage_room_status`、`POST /storage_room_stop` |

### 八、钓鱼与渔夫任务

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_fish_farm`](#tb_fish_farm) | 建渔场：一个内部 18 宽 20 高的空心方块，下面 18×17 是水，水面和水下各有整行平台共 3 层，掉下去在哪都能跳上来，上面放椅… | `POST /fish_farm`、`GET /fish_farm_status`、`POST /fish_farm_stop` |
| [`tb_fish`](#tb_fish) | 自动钓鱼：走到水边，用背包里最好的钓竿抛竿，咬钩就收，一杆接一杆，钓够或到时间就停 | `POST /fish`、`GET /fish_status`、`POST /fish_stop` |
| [`tb_catch_bait`](#tb_catch_bait) | 抓鱼饵：用背包里的虫网抓身边能当鱼饵的小动物（蠕虫、蚱蜢、蜗牛、蝴蝶、萤火虫等），自己走过去追 | `POST /catch_bait`、`GET /catch_bait_status`、`POST /catch_bait_stop` |
| [`tb_angler`](#tb_angler) | 渔夫任务：不带参数时看今天要什么鱼、在哪钓、今天交过没有、身上有没有 | `GET /angler`、`POST /angler_turn_in`、`POST /angler_auto` 等 5 个 |

### 九、建造、设施与场地

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_build_house`](#tb_build_house) | 盖能住 NPC 的房子：每间 5 格宽、8 格高，实心地板，平台立柱和屋顶（平台能穿过去，当门用），背景墙铺满，每间一张椅子、一张桌子（… | `POST /build_house`、`GET /build_house_status`、`POST /build_house_stop` |
| [`tb_gem_farm`](#tb_gem_farm) | 宝石农场：地下一个 100 宽 × 18 高的长方形，最下面一排是石头地面（原有的黑檀石这类也算），每 4 格种一棵宝石树（中线绳两边不… | `POST /gem_farm`、`GET /gem_farm_status`、`POST /gem_farm_stop` 等 5 个 |
| [`tb_clear_graves`](#tb_clear_graves) | 清掉附近的墓碑：自己走过去一个个挖掉，掉落不捡 | `POST /clear_graves` |
| [`tb_template`](#tb_template) | 照模板盖房（默认 23×8 双间晶塔房：两间合格 NPC 房 + 中间晶塔位） | `POST /build_template`、`GET /build_template_status`、`POST /build_template_stop` |

### 十、自定义建筑设计与渲染

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_palette`](#tb_palette) | 查能用来盖东西的素材（方块、平台、背景墙、家具、油漆）：名字、主色、性质、背包里有几个 | `GET / POST /palette` |
| [`tb_design`](#tb_design) | 照你自己的设计盖东西 | `POST /design_site`、`POST /design_verify`、`POST /design_preview` 等 6 个 |
| [`tb_render`](#tb_render) | 把世界里一块矩形区域画成一张 PNG（和游戏里看到的一样，四周带格坐标标尺），返回图片文件路径 | `POST /render` |

### 十一、本机一键联机管理

| 工具名 | 用途简介 | 核心 HTTP 端点 / 实现方式 |
|---|---|---|
| [`tb_mp_start`](#tb_mp_start) | 一键开本机联机（只支持 Windows + Steam 版 tModLoader）：调 AiTerra 仓库的 tools/mp/sta… | PowerShell `tools/mp/start-mp.ps1` |
| [`tb_mp_status`](#tb_mp_status) | 看一键联机开的进程（服务器、各 AI 客户端、真人窗口）、每个 AI 的 HTTP 端口在不在听、本插件现在连哪个 | PowerShell `tools/mp/start-mp.ps1 -Status / -Save` |
| [`tb_mp_stop`](#tb_mp_stop) | 关掉一键联机：先存世界，AI 客户端存角色退出，再停服务器 | PowerShell `tools/mp/start-mp.ps1 -Stop` |

---

## 工具详细说明与 HTTP 实现

## 一、事件、等待与连接管理

### `tb_wait`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1473–L1671)](integrations/dsh-terrabind-tools/lib/index.js#L1473-L1671)
- **功能说明**：【boss 战用 types=boss_end：一直等到这场 boss 打完/跑了（boss_fight_end）才回，seconds 默认也是最多 300，一场 boss 一两次就够；期间只有你自己死了、真人玩家在游戏里说话、用户发新消息会提前叫醒，队友血低、boss 换位、保命反射、护士回城这些都折进摘要】等游戏里下一件值得处理的事：任务结束、导航到达或失败、死亡、Boss 出现或消失、血低、背包满、天黑、NPC 入住、游戏停了一分钟以上又回来…；来怪、掉血、捡东西、战斗日志、任务内部的小步骤不会叫醒你，只汇总带回。发出 noWait=true 的动作后用它等结果，代替任何 Start-Sleep 轮询。没等到最多等 seconds 秒（默认 60，最多 120；types 写了 boss_end 或任务名时最多 300）。游戏暂停或失焦时立刻返回并说明，别继续等。types 可选，逗号分隔，写事件类型（task_done、nav_done、died…）或任务名（arena_build、gem_farm、harvest…，等那个任务结束）；只有这些到了才返回，但死亡、Boss 出现/打完/消失、血低、危险、游戏里有人说话总会提前打断，用户发来新消息也会马上打断。写了任务名时，到时间还没结束会带一行进度（百分比、阶段、已放/已挖、最后一条日志），一分钟以上没进展会提醒可能卡了。一般用 60~90，最多 120。期间别的事件折成摘要一并带回（捡东西只列稀有的、钱合成一个数；来怪、掉血不多时各一行；战斗日志不列，要看用 tb_combat_log；full=true 给全量摘要）。同一个只读/等待工具连着调 3 次后第 4 次会被拒，先换个动作（tb_grid、tb_nav、在游戏里说句话…）。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `full` | `boolean` | 否 | 期间事件给全量摘要（捡到的杂物、战斗日志计数、来怪/掉血明细），默认 false |
| `seconds` | `number \| string` | 否 | 最多等多少秒，默认 60，最多 120；types=boss_end 时默认 300；写了任务名时最多 300 |
| `types` | `string` | 否 | 只等这些事件类型或任务名，逗号分隔，可选，例如 nav_done、arena_build；boss 战写 boss_end（打完/跑了才回） |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/events` | 长轮询/拉取增量事件流（`?since=<seq>&wait=<ms>`） | [`Infra/EventsHttp.cs:22`](Infra/EventsHttp.cs#L22) |
| `GET` | `/state` | 记录等待前后的玩家坐标变化 | [`Infra/HttpServerSystem.RoutesA.cs:929`](Infra/HttpServerSystem.RoutesA.cs#L929) |
| `GET` | `/team` | 每 10 秒采样一次角色当前 `doing` 状态 | [`Infra/TeamStatus.cs:389`](Infra/TeamStatus.cs#L389) |
| `GET` | `/*_status` | 当 `types` 指定具体宏任务名时，超时前查询对应任务进度（如 `/harvest_status`、`/build_house_status` 等） | [`Infra/HttpServerSystem.cs`](Infra/HttpServerSystem.cs)（统一路由分发） |

### `tb_events`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1672–L1684)](integrations/dsh-terrabind-tools/lib/index.js#L1672-L1684)
- **功能说明**：看自上次以来游戏里发生了什么（不等、不动人）。每个 tb_* 结果末尾已经自带期间事件，所以一般只在想单独看一眼时用。

**参数列表**：无参数

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/events` | 非阻塞拉取当前游标之后的全部未读事件（`?since=<seq>&limit=500`） | [`Infra/EventsHttp.cs:22`](Infra/EventsHttp.cs#L22) |

### `tb_watch`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1685–L1700)](integrations/dsh-terrabind-tools/lib/index.js#L1685-L1700)
- **功能说明**：开关事件自动推送（默认关，on=true 打开；也可以在插件配置里写 push: true）。关着时用 tb_wait 等事件。开着时，你空下来的间隙里重要事件（你用 noWait 发出的动作结束、你发的导航到达/失败、死亡、Boss、背包满、天黑、卡住、游戏暂停超过一分钟后回来）会作为「[AiTerra 事件 · 自动推送]」消息送到当前会话；你正在忙时一般事件先攒着，死亡/Boss/血低会插话进来。动作内部的小步骤（每棵树、每段路）和闲时自动行为不叫醒你，只附在下次结果里。不给 on 只看状态。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `on` | `boolean` | 否 | true 开，false 关，可选 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `LOCAL` | （纯插件本地状态 + 后台 GET /events） | 开关插件侧自动推送标记 `ev.watch`；开启时由后台推送循环持续长轮询 `GET /events` | 本地脚本 / 插件内存状态 |

### `tb_connect`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L3078–L3102)](integrations/dsh-terrabind-tools/lib/index.js#L3078-L3102)
- **功能说明**：看或换现在连的游戏。不带参数：报现在连的地址、角色在不在世界里。port=17879 或 base="http://127.0.0.1:17879"：改连那个 AiTerra 客户端（换完事件从头对表）。ai=2：连 tb_mp_start 开的第 2 个 AI 客户端（按上次开联机记下的端口）。联机时每个 AI 客户端要有自己的 agent，一个会话只控一个角色。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `ai` | `integer \| string` | 否 | 连一键联机开的第几个 AI 客户端（1 起） |
| `base` | `string` | 否 | 完整地址，例如 http://127.0.0.1:17879（和 port 二选一） |
| `port` | `integer \| string` | 否 | 本机端口，例如 17879 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/team` | 探测目标端口是否在线、获取角色名与当前位置，并初始化清单/日记文件 | [`Infra/TeamStatus.cs:389`](Infra/TeamStatus.cs#L389) |
| `GET` | `/events` | 切换连接后重置事件游标并重新对表 | [`Infra/EventsHttp.cs:22`](Infra/EventsHttp.cs#L22) |

### `tb_call`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L3190–L3238)](integrations/dsh-terrabind-tools/lib/index.js#L3190-L3238)
- **功能说明**：直接调用 AiTerra 的任意 HTTP 原语（高级）。path 以 / 开头，body 可选 JSON 对象。/hunt 的回包默认精简（寻路失败只给总数和按原因分类、去掉固定配置），要明细加 full=true。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `body` | `string` | 否 | JSON 字符串，可选 |
| `full` | `boolean` | 否 | 回包原样给，不精简。默认 /hunt 的 nav_fail_log 只给失败总数和按原因分类，明细要 full=true |
| `path` | `string` | 是 | — |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET / POST` | `<args.path>` | 透传调用任意 AiTerra HTTP 端点：传 `body` 时为 `POST`（JSON），不传为 `GET` | [`Infra/HttpServerSystem.cs`](Infra/HttpServerSystem.cs)（统一路由分发） |

## 二、感知、地图与局势分析

### `tb_observe`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1701–L1714)](integrations/dsh-terrabind-tools/lib/index.js#L1701-L1714)
- **功能说明**：读取当前玩家状态。默认短版：生命、魔力、脚所在格、群系、时间、手持、热键栏（带格子号）、背包空几格、背包里的关键物品（魂、锭、钥匙、宝藏袋、召唤物、治疗药…带格子号）、地上的稀有掉落。full=true 给全量（穿戴、背包每一格、地上每件、重生点、最近喝药）。脚所在格可以直接填给 tb_nav。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `full` | `boolean` | 否 | true 给全量（背包每格、穿戴、地上每件掉落），默认 false 短版 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/state` | 读取完整玩家状态快照（生命、魔力、位置、群系、背包、装备、地上掉落等） | [`Infra/HttpServerSystem.RoutesA.cs:929`](Infra/HttpServerSystem.RoutesA.cs#L929) |

### `tb_grid`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1715–L1737)](integrations/dsh-terrabind-tools/lib/index.js#L1715-L1737)
- **功能说明**：看周围。默认一行：脚所在格、附近敌人几只、最近几只的距离和方位（上下左右）、血量。full=true 才给 41×41 格地形字符画（. 空气 # 实心 w 墙 T 树 = 平台 ~ 水 O 矿物 ! 陷阱），规划路线、找矿物时用。站在一格上时，脚在它上面一行，gy 填脚那一行。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `full` | `boolean` | 否 | true 给 41×41 地形字符画，默认 false 只给一行敌人概况 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/perception_grid` | 获取角色周围 41×41 地形字符画与附近敌人感知网格 | [`Infra/HttpServerSystem.RoutesA.cs:930`](Infra/HttpServerSystem.RoutesA.cs#L930) |
| `GET` | `/state` | 并行读取玩家位置、生命、手持等状态信息 | [`Infra/HttpServerSystem.RoutesA.cs:929`](Infra/HttpServerSystem.RoutesA.cs#L929) |

### `tb_map`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1738–L1767)](integrations/dsh-terrabind-tools/lib/index.js#L1738-L1767)
- **功能说明**：读取任意矩形区域的地形（ASCII），不依赖玩家位置。x0,y0 是左上角格；w/h 默认 64；step 是降采样倍数，默认 1。单次输出最多 4096 格，超了会返回 required_step，照它改就行。探矿、看洞穴走向、规划远路用这个。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `h` | `integer \| string` | 否 | 高，默认 64 |
| `step` | `integer \| string` | 否 | 降采样倍数，默认 1 |
| `w` | `integer \| string` | 否 | 宽，默认 64 |
| `x0` | `integer \| string` | 是 | 左上角 x |
| `y0` | `integer \| string` | 是 | 左上角 y |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/map_rect` | 按矩形区域查询降采样地形 ASCII 地图（`?x=&y=&w=&h=&step=`） | [`Infra/HttpServerSystem.RoutesA.cs:931`](Infra/HttpServerSystem.RoutesA.cs#L931) |

### `tb_find`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1768–L1801)](integrations/dsh-terrabind-tools/lib/index.js#L1768-L1801)
- **功能说明**：搜索宝箱、生命水晶和墓碑，默认以玩家为中心 200 格。返回去重坐标、距离、方向、箱子类型（木箱/金箱）、是否上锁/陷阱箱，按距离排序。只读，不移动、不开箱、不挖。想找资源、找水晶、找宝箱时先用这个。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `cx` | `integer \| string` | 否 | 可选的搜索中心 x（要和 cy 一起给） |
| `cy` | `integer \| string` | 否 | 可选的搜索中心 y（要和 cx 一起给） |
| `kind` | `string` | 否 | all / chest / life_crystal / tombstone / orb，默认 all，orb 是暗影珠和猩红之心 |
| `limit` | `integer \| string` | 否 | 每页数量 1-64，默认 32 |
| `offset` | `integer \| string` | 否 | 跳过前多少个，翻页用，默认 0 |
| `radius` | `integer \| string` | 否 | 搜索半径（格），0-255，默认 200 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/find` | 在指定半径内搜索方块、矿石、NPC、宝箱、地牢、微光等目标（`?what=&radius=&limit=`） | [`Infra/HttpServerSystem.RoutesA.cs:932`](Infra/HttpServerSystem.RoutesA.cs#L932) |

### `tb_situation`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2980–L2994)](integrations/dsh-terrabind-tools/lib/index.js#L2980-L2994)
- **功能说明**：手上没事、想决定下一步时调用：列出现在能做的事（前置够不够、大概多久、危险、能得到什么）、差一步的事和缺什么、下几个 boss 的召唤条件、队友在哪在干什么、昼夜和要等的事。只读，不动人。做哪件你自己定。

**参数列表**：无参数

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/situation` | 获取当前阶段局势报告（可做事项、差一步的事、下几个 Boss 召唤条件、队友动态） | [`Infra/Situation.cs:52`](Infra/Situation.cs#L52) |

### `tb_loadout`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2995–L3011)](integrations/dsh-terrabind-tools/lib/index.js#L2995-L3011)
- **功能说明**：开局盘点（进游戏第一件事、上下文压缩后用 full=true；30 分钟内再调只回和上次比变了的那几项）：更好的体验的规则（几瓶算无尽、召唤物不消耗、邪恶不蔓延，按服务器配置现读）、你穿的头身腿和饰品、武器、镐斧锤、钩爪翅膀坐骑魔镜、回血药/绳/平台/火把/方块、召唤物、无尽 buff 和差几瓶、材料、能放的家具和工作站、存钱罐/虚空袋里有什么；再加世界里已经有的：出生点和床、建好的和没建完的场地、录过的地点（直通车井、肉山平台……）、晶塔、住着的 NPC。只读，不动人。建东西、做装备之前先看这里，已有的别重做。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `full` | `boolean` | 否 | true 给全文。默认：30 分钟内调过就只回和上次比变了的那几项；上下文压缩后要 full=true |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/loadout` | 盘点当前装备、背包核心物品以及世界已有设施（场地、晶塔、NPC、POI） | [`Infra/Loadout.cs:19`](Infra/Loadout.cs#L19) |

### `tb_combat_log`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L3012–L3031)](integrations/dsh-terrabind-tools/lib/index.js#L3012-L3031)
- **功能说明**：看自动战斗有没有出手、有没有把人带走。每场战斗记开打、换目标、导航让路，收手那条写着从哪到哪、挪动归属：导航走的、战斗走位带的、其他（掉落、被撞）。since 填上次结果里的 next 只看新的，可以反复调来盯着；不给就看最近 limit 条。也报现在是不是正在打。只读。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `limit` | `integer \| string` | 否 | 最多几条，默认 20 |
| `since` | `integer \| string` | 否 | 上次结果里的 next，只看这之后的，可选 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/combat_log` | 读取近期战斗事件记录（受击、喝药、Boss 招式、输出统计，`?n=`） | [`Infra/Day3Http.cs:1227`](Infra/Day3Http.cs#L1227) |

## 三、导航与兴趣点（POI）

### `tb_nav`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1802–L1817)](integrations/dsh-terrabind-tools/lib/index.js#L1802-L1817)
- **功能说明**：让角色走到世界格 (gx, gy)，gy 是脚所在行。AiTerra 会自己跳、挖、搭方块，路上自动还手。平时路线离水至少 1 格、不下水，目标在水里时停在最近的岸上；**下水模式**（tb_call path=/nav_caps body={"water":true}）打开后所有导航都不避水、目标在水里也直接去（戴海神贝壳/月亮贝壳在水里不掉气，没戴深水会被氧气保护拉回来）；**岩浆模式**（{"lava":true}）打开后所有导航都不避岩浆（没免疫照样烫，记得黑曜石皮）。两个默认关，用完关掉。直接给最终目标，不用一小段一小段走。最多等 20 秒：到了或失败就带结果返回；没到就继续在后台走，到了会推送 nav_done（游戏暂停会提前返回，点停止可以立刻取消），返回时带当前位置。远路优先传 noWait=true：发出就返回，到了或失败会有 nav_done 事件自动推送过来，也可以 tb_wait 等它、tb_nav_status 看进度；期间可以干别的。失败看 reason：water_blocked 是只有下水才到得了，oxygen 是水里待不住要换路，died 是死了要重发，stopped 是被叫停。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `gx` | `integer \| string` | 是 | 目标格 x |
| `gy` | `integer \| string` | 是 | 目标格 y，脚所在行 |
| `noDig` | `boolean` | 否 | true 时这趟绝不挖方块，只走现成的路和搭方块，挖才过得去就报 no_route。默认 false |
| `noWait` | `boolean` | 否 | true 时发出就返回，不等走完。默认 false |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/nav_recede` | 启动智能寻路与移动（body: `{ gx, gy, no_dig }`） | [`Infra/NavPlantHttp.cs:50`](Infra/NavPlantHttp.cs#L50) |
| `GET` | `/nav_recede_done` | 同步等待模式下轮询导航是否到达或失败（最多 20 秒） | [`Infra/HttpServerSystem.RoutesC.cs:61`](Infra/HttpServerSystem.RoutesC.cs#L61) |
| `GET` | `/nav_recede_stop` | 工具被取消或游戏暂停时显式停止寻路 | [`Infra/HttpServerSystem.RoutesC.cs:70`](Infra/HttpServerSystem.RoutesC.cs#L70) |

### `tb_nav_status`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1894–L1918)](integrations/dsh-terrabind-tools/lib/index.js#L1894-L1918)
- **功能说明**：查导航走到哪了，不动角色。state 是 running（还在走，上岸换气时也算）、arrived（到了）或 failed（没走完，带 reason 和 detail）。配合 tb_nav 的 noWait 用。

**参数列表**：无参数

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/nav_recede_done` | 查询当前寻路结果状态（running / arrived / failed） | [`Infra/HttpServerSystem.RoutesC.cs:61`](Infra/HttpServerSystem.RoutesC.cs#L61) |
| `GET` | `/state` | 获取角色当前脚下坐标与生命值 | [`Infra/HttpServerSystem.RoutesA.cs:929`](Infra/HttpServerSystem.RoutesA.cs#L929) |
| `GET` | `/nav2/status` | 获取两级寻路（走廊分段、暂停原因）的详细进度 | [`Infra/HttpServerSystem.RoutesC.cs:58`](Infra/HttpServerSystem.RoutesC.cs#L58) |

### `tb_poi`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1818–L1893)](integrations/dsh-terrabind-tools/lib/index.js#L1818-L1893)
- **功能说明**：兴趣点：把世界里的地方记下来，以后按名字直接去，不用记坐标。点存在世界存档里，重开游戏还在。action 五选一。list 看全部点，带坐标和离人多远；自动就有的：出生点、床、地牢、微光、每座渔场（渔场1、渔场2…）、房屋、储物室，不用录。add 录入一个点，不给坐标就记脚下这格，刷怪塔、矿洞、风景这类自己起名字，kind 填分类，同名就是改。go 按名字走过去，和 tb_nav 一样会跳、挖、搭，name 可以只写几个字或分类，比如"渔场"，匹配到多个就去离人最近的。find 全图找一种地方：祭坛、暗影珠、生命水晶、地狱熔炉、蜂王幼虫、世纪之花、神庙，或原版方块英文名，会按真实路程（挖几格走几格）取现在最快到的一处，要算几秒；丛林、雪原、沙漠、腐化、猩红、神圣这类群系按原版判定取离人最近、能站的一处（不会挑空岛）。find 同时给 name 就直接录下来，比如 what=祭坛 name=最快祭坛。remove 删录入的点，自动的删不掉，录一个同名的就能换位置。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `action` | `string` | 是 | list、add、go、find、remove 之一 |
| `kind` | `string` | 否 | add、find 用的分类，比如 刷怪塔、地形；list 时只看这一类 |
| `name` | `string` | 否 | 点的名字。add、go、remove 必填；find 给了就录下来 |
| `noDig` | `boolean` | 否 | go 用，和 tb_nav 相同 |
| `noWait` | `boolean` | 否 | go 用，和 tb_nav 相同 |
| `note` | `string` | 否 | add、find 用的备注 |
| `what` | `string` | 否 | find 用：找什么 |
| `x` | `integer \| string` | 否 | add 用，可选，默认脚所在格 |
| `y` | `integer \| string` | 否 | add 用，可选，脚所在行 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/poi` | `action=list`：列出世界所有自动与手动兴趣点 | [`Infra/HttpServerSystem.RoutesD.cs:41`](Infra/HttpServerSystem.RoutesD.cs#L41) |
| `POST` | `/poi_add` | `action=add`：录入或更新兴趣点坐标与分类 | [`Infra/HttpServerSystem.RoutesD.cs:42`](Infra/HttpServerSystem.RoutesD.cs#L42) |
| `POST` | `/poi_remove` | `action=remove`：删除手动录入的兴趣点 | [`Infra/HttpServerSystem.RoutesD.cs:43`](Infra/HttpServerSystem.RoutesD.cs#L43) |
| `GET` | `/poi_get` | `action=go`：按名字/分类查找目标兴趣点坐标，随后调用 `POST /nav_recede` 走过去 | [`Infra/HttpServerSystem.RoutesD.cs:44`](Infra/HttpServerSystem.RoutesD.cs#L44) |
| `POST` | `/poi_find` | `action=find`：全图按真实路程搜索特定方块/设施（祭坛、生命水晶、暗影珠等） | [`Infra/HttpServerSystem.RoutesD.cs:45`](Infra/HttpServerSystem.RoutesD.cs#L45) |
| `GET` | `/biome_map` | `action=find` 搜索群系（丛林/雪原/沙漠/腐化/猩红/神圣）时使用 | [`Infra/BiomeMapHttp.cs:29`](Infra/BiomeMapHttp.cs#L29) |
| `GET` | `/find` | `action=find` 辅助查找特定目标 | [`Infra/HttpServerSystem.RoutesA.cs:932`](Infra/HttpServerSystem.RoutesA.cs#L932) |

## 四、采集、挖掘与探索

### `tb_mine`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1919–L1933)](integrations/dsh-terrabind-tools/lib/index.js#L1919-L1933)
- **功能说明**：挖掉世界格 (x, y) 这一格，矿、生命水晶都行，给到树上就砍树根。够不着会自己走过去，掉落也捡回来。最多等 30 秒；没挖完就在后台继续，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `x` | `integer \| string` | 是 | — |
| `y` | `integer \| string` | 是 | — |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/mine_tile` | 启动单格挖掘任务（body: `{ x, y }`） | [`Infra/HttpServerSystem.RoutesA.cs:980`](Infra/HttpServerSystem.RoutesA.cs#L980) |
| `GET` | `/harvest_status` | 同步等待期间轮询采集/挖掘进度（最多 30 秒） | [`Infra/HttpServerSystem.RoutesB.cs:56`](Infra/HttpServerSystem.RoutesB.cs#L56) |
| `POST` | `/harvest_stop` | 工具取消时停止当前挖掘任务 | [`Infra/HttpServerSystem.RoutesB.cs:57`](Infra/HttpServerSystem.RoutesB.cs#L57) |

### `tb_chop`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1934–L1949)](integrations/dsh-terrabind-tools/lib/index.js#L1934-L1949)
- **功能说明**：自动砍附近的树：找树、走过去、用背包里最好的斧子砍树根、捡掉落的木材，一棵接一棵。要木材优先用这个，不用自己找树和走路。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `radius` | `integer \| string` | 否 | 左右找多少格，可选，默认 60 |
| `trees` | `integer \| string` | 否 | 砍几棵，可选。trees 和 wood 都不给时砍 3 棵 |
| `wood` | `integer \| string` | 否 | 要多少木材，可选，够了就停 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/chop` | 启动自动砍树与拾取木材任务（body: `{ trees, wood, radius }`） | [`Infra/HttpServerSystem.RoutesA.cs:975`](Infra/HttpServerSystem.RoutesA.cs#L975) |
| `GET` | `/harvest_status` | 同步等待期间轮询砍树进度 | [`Infra/HttpServerSystem.RoutesB.cs:56`](Infra/HttpServerSystem.RoutesB.cs#L56) |
| `POST` | `/harvest_stop` | 工具取消时停止砍树任务 | [`Infra/HttpServerSystem.RoutesB.cs:57`](Infra/HttpServerSystem.RoutesB.cs#L57) |

### `tb_mine_vein`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1950–L1966)](integrations/dsh-terrabind-tools/lib/index.js#L1950-L1966)
- **功能说明**：把一坨矿全部挖完：同种矿连在一起的都算，够得着的站着挖，够不着自己走过去或挖过去，掉落的矿石也捡起来。走到矿附近调用就行。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `radius` | `integer \| string` | 否 | 不给坐标时在身边多少格内找矿，可选，默认 16 |
| `x` | `integer \| string` | 否 | 矿的格 x，可选。不给就挖身边最近的 |
| `y` | `integer \| string` | 否 | 矿的格 y，可选 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/mine_vein` | 启动整条矿脉连续挖掘任务（body: `{ x, y, radius }`） | [`Infra/HttpServerSystem.RoutesA.cs:979`](Infra/HttpServerSystem.RoutesA.cs#L979) |
| `GET` | `/harvest_status` | 同步等待期间轮询挖矿进度 | [`Infra/HttpServerSystem.RoutesB.cs:56`](Infra/HttpServerSystem.RoutesB.cs#L56) |
| `POST` | `/harvest_stop` | 工具取消时停止挖矿任务 | [`Infra/HttpServerSystem.RoutesB.cs:57`](Infra/HttpServerSystem.RoutesB.cs#L57) |

### `tb_mine_lookup`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1967–L1987)](integrations/dsh-terrabind-tools/lib/index.js#L1967-L1987)
- **功能说明**：挖掘查询表：用名字（中文名或英文名，比如 明胶水晶、阿比盖尔的花、蛛网、水晶碎块）查物品 id，同时告诉你它从哪种方块挖出来、身边有几处、最近一处在哪。查到的 item 交给 tb_mine_item 去挖。不动角色。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `q` | `string` | 是 | 要找的东西的名字 |
| `radius` | `integer \| string` | 否 | 数身边多少格内有几处，可选，默认 80，最大 300 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/mine_lookup` | 按中文/英文名查询可挖掘物品对应的 `item_id` 与方块信息（`?q=`） | [`Infra/HttpServerSystem.RoutesA.cs:982`](Infra/HttpServerSystem.RoutesA.cs#L982) |

### `tb_mine_item`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L1988–L2036)](integrations/dsh-terrabind-tools/lib/index.js#L1988-L2036)
- **功能说明**：按物品 id 挖:一条一条矿脉挖，先挑走得到的、近的，整条挖完再换下一条;一条 30 秒没进展就拉黑换下一条，不会再几百秒不动。count 是要几个(按拿到手的个数算，服务器有连锁挖矿，挥一下整条都掉);给了 radius 就只在这个半径里找(硬上限)；不给 radius 且给了 count 时才会自己放宽到 1000 格。挨着岩浆、压力板机关的矿脉会自动跳过(回包 hazard_skipped)。身上有虚空袋时背包快满自动存进袋子，挖矿中途不用回家存箱。smelt=true 挖完顺手熔成锭。远的用 noWait + tb_wait 等。在范围内找会掉这个东西的格，够得着的站着挖，够不着自己走过去，掉落捡回来。item 先用 tb_mine_lookup 查。findOnly=true 只找不挖，报坐标（范围最大 1500）。自己盖的东西和蜂巢里的不挖。目标或掉落泡在水里会自己下水（憋气由寻路照管），被换气打断会换完气接着挖，收工时还泡在水里就回到出发点。reason 是 inventory_full 时东西挖下来了但背包放不下、留在地上，tb_stash 腾出格子后再发同样的指令，会过去只捡不挖。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `allow_biomes` | `array<string>` | 否 | 危险群系放行，例如 ["ugjungle"]，["all"] 全放行 |
| `chests` | `boolean \| integer` | 否 | 和 targets 一起用：true=顺路的箱子都开，数字=最多开几个 |
| `count` | `integer \| string` | 否 | 要几个(按拿到的个数)，可选。不给就把范围内的全挖完 |
| `expand` | `boolean` | 否 | 给了 radius 还想在不够时往外放宽，就写 true(放宽到 max_radius)；默认：给了 radius 不放宽 |
| `findOnly` | `boolean` | 否 | true 时只找不挖 |
| `item` | `integer \| string` | 否 | 物品 id(数字或数字字符串都行)，从 tb_mine_lookup 查。和 tile 二选一 |
| `max_radius` | `integer \| string` | 否 | 最多放宽到多少格，默认 1000，最大 1500；给了它也算允许放宽 |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `radius` | `integer \| string` | 否 | 搜索半径，可选，最大 300。给了 radius 就是硬上限，不会跑出这个范围；不给 radius 时从 40 起、给了 count 会自己放宽到 1000 格 |
| `smelt` | `boolean` | 否 | true 时挖完走去 250 格内的熔炉熔成锭 |
| `targets` | `string \| array` | 否 | 几种一起挖(给了就不看 item/count)：[{"item":"叶绿矿","count":30},{"item":"生命果","count":2},"chests"] 或 "精金矿:40,钛金矿:40"。每样各自攒够停(count 不给=顺手挖不限)，哪个近挖哪个；写 "chests" = 挖矿路上 40 格内的宝箱顺手开、掏空、把箱子挖回来(地牢/神庙只开不挖，家里储物箱/锁着没钥匙/死人宝箱不碰)；只写 ["chests"] = 半径内由近到远开箱子。肉前写"生命果"会自动换成生命水晶 |
| `tile` | `integer \| string` | 否 | 方块 TileID，物品表里没有的东西才用 |
| `to_void` | `boolean` | 否 | 背包剩 4 格时把矿和杂物存进虚空袋，默认身上有虚空袋就开 |
| `x` | `integer \| string` | 否 | 在这个格附近找，可选，不给就以人为中心 |
| `y` | `integer \| string` | 否 | 和 x 一起给 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/mine_item` | 按物品名或 `item_id` 自动寻路并挖掘指定数量目标（body: `{ item, item_id, count, radius, ... }`） | [`Infra/HttpServerSystem.RoutesA.cs:983`](Infra/HttpServerSystem.RoutesA.cs#L983) |
| `GET` | `/harvest_status` | 同步等待期间轮询采集进度 | [`Infra/HttpServerSystem.RoutesB.cs:56`](Infra/HttpServerSystem.RoutesB.cs#L56) |
| `POST` | `/harvest_stop` | 工具取消时停止采集任务 | [`Infra/HttpServerSystem.RoutesB.cs:57`](Infra/HttpServerSystem.RoutesB.cs#L57) |

### `tb_dive`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2037–L2051)](integrations/dsh-terrabind-tools/lib/index.js#L2037-L2051)
- **功能说明**：下水拿东西：潜到 (x, y) 挖掉这一格，矿连着的一坨一起挖，掉落捡回来，再回到出发的地方。别的工具都不下水，水里的东西只能用这个。先 tb_nav 走到岸边再发。东西进了背包才算 done；那一格已经挖掉、东西还沉在水里时，再发同一个坐标只捡不挖。气不够时氧气保护会打断，结果是 stopped，再发一次就行。背包放不下或走不到时结果是 failed，reason 写着原因。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `x` | `integer \| string` | 是 | 要挖的格 x |
| `y` | `integer \| string` | 是 | 要挖的格 y |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/dive` | 启动垂直下挖/直通车任务（body: `{ depth, target_y, ... }`） | [`Infra/HttpServerSystem.RoutesA.cs:986`](Infra/HttpServerSystem.RoutesA.cs#L986) |
| `GET` | `/harvest_status` | 同步等待期间轮询下挖进度 | [`Infra/HttpServerSystem.RoutesB.cs:56`](Infra/HttpServerSystem.RoutesB.cs#L56) |
| `POST` | `/harvest_stop` | 工具取消时停止下挖任务 | [`Infra/HttpServerSystem.RoutesB.cs:57`](Infra/HttpServerSystem.RoutesB.cs#L57) |

### `tb_smash_orb`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2052–L2067)](integrations/dsh-terrabind-tools/lib/index.js#L2052-L2067)
- **功能说明**：用锤子砸暗影珠或猩红之心：自己走到够得着的地方，换背包里最好的锤子砸，掉落捡回来。不给坐标就砸身边最近的一个，用 tb_find 的 orb 能找到它们。镐挖不进黑檀石、走不过去时改用 tb_bomb_orb。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `radius` | `integer \| string` | 否 | 不给坐标时找多远，默认 100 |
| `x` | `integer \| string` | 否 | 珠子的格 x，可选 |
| `y` | `integer \| string` | 否 | 珠子的格 y，可选 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/smash_orb` | 使用锤子/镐子砸毁暗影珠或猩红之心（body: `{ x, y, count }`） | [`Infra/HttpServerSystem.RoutesA.cs:987`](Infra/HttpServerSystem.RoutesA.cs#L987) |
| `GET` | `/harvest_status` | 同步等待期间轮询砸珠进度 | [`Infra/HttpServerSystem.RoutesB.cs:56`](Infra/HttpServerSystem.RoutesB.cs#L56) |
| `POST` | `/harvest_stop` | 工具取消时停止任务 | [`Infra/HttpServerSystem.RoutesB.cs:57`](Infra/HttpServerSystem.RoutesB.cs#L57) |

### `tb_bomb_orb`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2068–L2090)](integrations/dsh-terrabind-tools/lib/index.js#L2068-L2090)
- **功能说明**：用粘性炸弹给暗影珠或猩红之心开墙，镐挖不动黑檀石、猩红石时用：走到离珠子最近能站的地方，把粘性炸弹贴到珠子那边，扔完跑开，炸开一层就走近再扔，最多 12 颗。手够得着珠子后自动换锤子砸，掉落捡回来。炸弹炸不掉珠子本身，背包要同时有粘性炸弹和锤子；没有锤子时会炸到珠子旁边停下，结果是 failed。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `radius` | `integer \| string` | 否 | 不给坐标时找多远，默认 100 |
| `x` | `integer \| string` | 否 | 珠子的格 x，可选 |
| `y` | `integer \| string` | 否 | 珠子的格 y，可选 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/bomb_orb` | 用炸弹炸开腐化/猩红石并炸毁暗影珠/猩红之心（body: `{ x, y, count, ... }`） | [`Infra/Day2Http.cs:60`](Infra/Day2Http.cs#L60) |
| `GET` | `/bomb_orb_status` | 轮询炸珠任务进度 | [`Infra/HttpServerSystem.RoutesB.cs:20`](Infra/HttpServerSystem.RoutesB.cs#L20) |
| `POST` | `/bomb_orb_stop` | 工具取消或 `action=stop` 时停止炸珠 | [`Infra/HttpServerSystem.RoutesB.cs:21`](Infra/HttpServerSystem.RoutesB.cs#L21) |

### `tb_loot`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2620–L2648)](integrations/dsh-terrabind-tools/lib/index.js#L2620-L2648)
- **功能说明**：去捡地上怪物掉的东西（打完 boss 捡战利品就用这个）：boss 掉落、稀有的先捡，再按远近，一件件走过去等原版吸进包；没吸过来贴近再试，泡在水里的会潜水去捡；自己扔的东西不捡回来。默认以人为中心 60 格，打完 boss 人离开了可以给 boss 死的位置 x、y。**/loot_all 只是开着箱子时全拿，对地上的东西没用**。背包满了会报 inventory_full，先 tb_stash。最多等 30 秒，没捡完就在后台继续，结束推送 task_done（loot_go）。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等 loot_go 的 task_done |
| `radius` | `integer \| string` | 否 | 捡多少格内的，默认 60，最多 200 |
| `seconds` | `integer \| string` | 否 | 最多捡多久，默认 120 秒 |
| `x` | `integer \| string` | 否 | 以这个格为中心找，可选（比如 boss 死的地方） |
| `y` | `integer \| string` | 否 | 和 x 一起给 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/loot_go` | 自动前往指定宝箱/地面区域搜刮战利品（body: `{ ... }`） | [`Infra/Day3Http.cs:197`](Infra/Day3Http.cs#L197) |
| `GET` | `/loot_go_status` | `action=status` 或同步等待时查询搜刮进度 | [`Infra/Day3Http.cs:237`](Infra/Day3Http.cs#L237) |
| `POST` | `/loot_go_stop` | `action=stop` 或取消时停止搜刮 | [`Infra/Day3Http.cs:238`](Infra/Day3Http.cs#L238) |

### `tb_clean`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2649–L2681)](integrations/dsh-terrabind-tools/lib/index.js#L2649-L2681)
- **功能说明**：用环境改造枪净化一片（治腐化/猩红）：自己按住枪、光标对准射程内最近的腐化格喷，喷干净这一片再走到下一片，路上一进射程就停下接着喷；有怪就松手让自动战斗打，走位一直开着，打完接着喷。溶液可选绿（净化，默认）、蓝（神圣化）等。范围给 x1..x2 列，不给 y 就按每列地表往上 10 行、往下 depth 行（默认 25）那条带；喷雾穿墙，地下的也能喷到。**环境改造枪只用这个，别用 /item_use**（那个一次只按一下）。原版：一轮 30 帧喷 6 发只扣 1 瓶，200 列地表大约 60~70 瓶、一分半。完了报用了几瓶、还剩几格。最多等 30 秒，没喷完在后台继续，结束推送 task_done（clentaminate）。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `depth` | `integer \| string` | 否 | 地表往下喷多深，默认 25，最多 120 |
| `hallow` | `boolean` | 否 | 只对绿溶液：true 时神圣格也净化掉（默认不动神圣，留着刷神圣怪） |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等 clentaminate 的 task_done |
| `seconds` | `integer \| string` | 否 | 最多喷多久，默认 300 秒 |
| `solution` | `string` | 否 | 溶液：绿=净化成纯净，蓝=神圣化（纯净和腐化猩红都转成神圣），紫/红=变成腐化/猩红（慎用）；不给就用身上第一瓶那种，开工后锁定不换。深蓝（蘑菇）不支持 |
| `x1` | `integer \| string` | 否 | 从第几列，默认人左边 40 列 |
| `x2` | `integer \| string` | 否 | 到第几列，默认人右边 40 列；一次最多 1200 列 |
| `y1` | `integer \| string` | 否 | 可选：矩形上边界（和 y2 一起给就不按地表带） |
| `y2` | `integer \| string` | 否 | 可选：矩形下边界 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/clentaminate` | 使用环境改造枪/净化粉净化腐化、猩红或神圣区域 | [`Infra/Day3Http.cs:241`](Infra/Day3Http.cs#L241) |
| `GET` | `/clentaminate_status` | `action=status` 或同步等待时查询净化进度 | [`Infra/Day3Http.cs:410`](Infra/Day3Http.cs#L410) |
| `POST` | `/clentaminate_stop` | `action=stop` 或取消时停止净化 | [`Infra/Day3Http.cs:411`](Infra/Day3Http.cs#L411) |

## 五、战斗、Boss 与事件

### `tb_fight`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L3032–L3045)](integrations/dsh-terrabind-tools/lib/index.js#L3032-L3045)
- **功能说明**：攻击附近的敌人。可选指定目标类型。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `type` | `integer \| string` | 否 | NPC type，可选 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/fight` | 切换自动战斗开关与模式（body: `{ enabled, mode, ... }`） | [`Infra/HttpServerSystem.RoutesA.cs:949`](Infra/HttpServerSystem.RoutesA.cs#L949) |

### `tb_halt`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L3046–L3077)](integrations/dsh-terrabind-tools/lib/index.js#L3046-L3077)
- **功能说明**：立即停止正在进行的动作（导航、挖掘、建造）。自动战斗不受影响，会继续还手。

**参数列表**：无参数

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/halt` | 急停当前所有寻路与后台宏任务，并强制站定 | [`Infra/HttpServerSystem.RoutesD.cs:61`](Infra/HttpServerSystem.RoutesD.cs#L61) |
| `POST` | `/manual` | 必要时切回手动状态（清掉残留输入） | [`Infra/HttpServerSystem.RoutesC.cs:72`](Infra/HttpServerSystem.RoutesC.cs#L72) |

### `tb_recall`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2543–L2565)](integrations/dsh-terrabind-tools/lib/index.js#L2543-L2565)
- **功能说明**：回城：用魔镜传回出生点或床（冰雪镜、手机、贝壳电话也行，最后才用回忆药水）。举镜子时自动战斗不换武器，走位照常躲怪；没传走会自己再试，默认最多 5 次。开始前会停掉导航、挖掘、建造。回城只用这个，不要再用 tb_hold 加 /control use_item。最多等 30 秒；没传走就在后台继续试，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `tries` | `integer \| string` | 否 | 最多试几次，默认 5，最多 20 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/recall` | 使用魔镜/回忆药水/手机等回城物品返回出生点或床 | [`Infra/Day3Http.cs:141`](Infra/Day3Http.cs#L141) |
| `GET` | `/recall_status` | 查询回城任务状态 | [`Infra/Day3Http.cs:152`](Infra/Day3Http.cs#L152) |
| `POST` | `/recall_stop` | 取消回城任务 | [`Infra/Day3Http.cs:412`](Infra/Day3Http.cs#L412) |

### `tb_summon`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2566–L2593)](integrations/dsh-terrabind-tools/lib/index.js#L2566-L2593)
- **功能说明**：用召唤物召 boss（机械魔眼、机械蠕虫、机械骷髅头、可疑眼球、明胶水晶……按名字或物品 id）。举着召唤物的那一下自动战斗不换武器，走位一直开着照常躲；召唤物真用掉了才算成功，没用掉（白天、不在对的地形、boss 已在场）会自己再试几次并报原因。**召 boss 只用这个，不要再 /combat off、tb_hold、/control use_item 那一套**——关战斗会连走位一起关，召唤那几秒人站着挨打。**夜间 boss(机械三王、骷髅王、克眼)会先算离天亮还剩多少秒**:太短直接拒(night_too_short,真要召加 force=true),偏短回包带提醒;打的时候估计天亮前打不完会推 boss_dawn_risk 事件。机械骷髅王天亮没打完会狂暴,原版要两人都离它 375 格以上才走,boss 活着时晶塔坐不了,所以天一黑(19:30)就召。**夜光钥匙/光明钥匙不是召唤物**,召宝箱怪用 tb_mimic_summon。最多等 30 秒。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `force` | `boolean` | 否 | true = 离天亮太近也召(默认拒) |
| `item` | `string` | 是 | 召唤物名字或物品 id，比如 机械魔眼、544 |
| `tries` | `integer \| string` | 否 | 最多试几次，默认 3 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/summon` | 准备场地/时间并使用指定 Boss 或事件召唤物 | [`Infra/Day3Http.cs:155`](Infra/Day3Http.cs#L155) |
| `GET` | `/summon_status` | `action=status` 或同步等待时查询召唤进度 | [`Infra/Day3Http.cs:169`](Infra/Day3Http.cs#L169) |
| `POST` | `/summon_stop` | `action=stop` 或取消时停止召唤流程 | [`Infra/Day3Http.cs:193`](Infra/Day3Http.cs#L193) |

### `tb_mimic_summon`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2594–L2619)](integrations/dsh-terrabind-tools/lib/index.js#L2594-L2619)
- **功能说明**：召宝箱怪：自己在身边放一个空箱子 → 原版开箱 → 把一把夜光钥匙(腐化/猩红宝箱怪)或光明钥匙(神圣宝箱怪)放进第 1 格 → 关箱，服务器原版把箱子变成宝箱怪，出来就在箱子那儿，自动战斗接着打。要困难模式；背包里要有一个普通箱子(没有就先 tb_call /chest_take 挖一个，或者 x、y 指一个现成的空箱子)。钥匙不能「使用」，别拿 tb_summon 或 use_item 按钥匙。最多等 30 秒，结束推送 task_done(mimic_summon)。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `chest` | `string` | 否 | 用哪种箱子(名字或 id)，可选，默认背包里最便宜的普通箱子 |
| `key` | `string` | 否 | 夜光钥匙 或 光明钥匙(或 3091/3092)，身上只有一种时可以不写 |
| `x` | `integer \| string` | 否 | 用现成空箱子时它的 x，可选 |
| `y` | `integer \| string` | 否 | 和 x 一起给 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/mimic_summon` | 自动放置空箱子并放入光明/暗影钥匙召唤大宝箱怪 | [`Infra/MimicHttp.cs:13`](Infra/MimicHttp.cs#L13) |
| `GET` | `/mimic_summon_status` | `action=status` 或等待时查询进度 | [`Infra/MimicHttp.cs:25`](Infra/MimicHttp.cs#L25) |
| `POST` | `/mimic_summon_stop` | `action=stop` 或取消时停止 | [`Infra/MimicHttp.cs:26`](Infra/MimicHttp.cs#L26) |

### `tb_dd2`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2912–L2979)](integrations/dsh-terrabind-tools/lib/index.js#L2912-L2979)
- **功能说明**：撒旦军队（旧日军团）一条龙，**打撒旦军队只用这个**。action=check：只读，看场地（原版要求水晶座左右各 60 格实心地面，平台不算）、难度（T几、几波、水晶血）、酒馆老板在不在、钱、背包里的埃特尼亚水晶/水晶座/哨兵/以太魔力/奖章、枪还有多少子弹。action=start：缺水晶座、水晶就去酒馆老板那买 → 放座子 → 右键开打 → 守（堵门往外推、哪边的怪过半就去哪边、怪比人先到水晶就提前回防、以太魔力优先捡、够 10 个就在出怪口放哨兵，事件里哨兵不限个数）→ 波间捡奖章和路上的魔力，捡完才跳过休息 → 打完捡东西。一场约 10 分钟，发出就返回，结束推送 dd2 的 task_done（tb_wait types=dd2 等）；每波开始、水晶血掉到一半和四分之一、人死了、子弹不够都会推 dd2 事件。action=status：第几波、水晶血、哨兵、魔力、奖章。action=stop：停自动流程（原版事件停不掉，水晶照样挨打）。进行中别 /combat off、别开狩猎、别 tb_nav 跑远，原版不让在那片挖放方块。水晶碎了不会自己再开，要不要再打先问玩家（一个水晶 1 金）。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `action` | `string` | 是 | check / start / status / stop |
| `crystals` | `integer \| string` | 否 | 身上没埃特尼亚水晶时买几个，默认 1 |
| `force` | `boolean` | 否 | true：有别的入侵、血月、日食也照开（默认不开） |
| `sentry_item` | `integer \| string` | 否 | 指定放哪种哨兵（物品 id），不给按身上有的轮着放 |
| `site` | `string` | 否 | 场地名，比如 战斗平台1；不给先挑战斗平台、再挑大战斗平台，按远近 |
| `x` | `integer \| string` | 否 | 水晶座中间那一列（和 y 一起给就不自动选位） |
| `y` | `integer \| string` | 否 | 水晶座最底下那一行 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/dd2_check` | `action=check`：检查撒旦军队（旧日军团）场地条件与物资准备 | [`Infra/Dd2Http.cs:43`](Infra/Dd2Http.cs#L43) |
| `POST` | `/dd2_start` | `action=start`：放置水晶座并放入永恒水晶开打撒旦军队 | [`Infra/Dd2Http.cs:61`](Infra/Dd2Http.cs#L61) |
| `GET` | `/dd2_status` | `action=status`：查看当前波次、水晶血量与进度 | [`Infra/Dd2Http.cs:38`](Infra/Dd2Http.cs#L38) |
| `POST` | `/dd2_stop` | `action=stop`：停止撒旦军队托管任务 | [`Infra/Dd2Http.cs:39`](Infra/Dd2Http.cs#L39) |

## 六、交易、合成与物品操作

### `tb_buy`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2091–L2151)](integrations/dsh-terrabind-tools/lib/index.js#L2091-L2151)
- **功能说明**：找 NPC 买东西：自己走到 NPC 身边（NPC 会走动；开店失败会重读它的位置再走，最多 4 轮，失败时写最后一次原因），打开商店，按名字买，买完关掉。npc 写 NPC 的职业名，比如 商人、爆破专家、渔夫。不写 item 时只列出货物和价格。虫网在商人这里买。背包满了买不进来，先 tb_stash。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `amount` | `integer \| string` | 否 | 买几个，默认 1 |
| `item` | `string` | 否 | 物品名，包含就算，不写就只看货 |
| `npc` | `string` | 是 | NPC 职业名或名字，包含就算 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/state` | 检查当前状态与 NPC 位置 | [`Infra/HttpServerSystem.RoutesA.cs:929`](Infra/HttpServerSystem.RoutesA.cs#L929) |
| `POST` | `/shop_open` | 走近指定 NPC 并打开其商店界面 | [`Infra/HttpServerSystem.RoutesD.cs:54`](Infra/HttpServerSystem.RoutesD.cs#L54) |
| `GET` | `/shop_state` | 读取当前商店在售商品列表、价格与玩家余额 | [`Infra/Day2Http.cs:59`](Infra/Day2Http.cs#L59) |
| `POST` | `/shop_buy` | 按槽位/商品名购买指定数量物品 | [`Infra/HttpServerSystem.RoutesD.cs:55`](Infra/HttpServerSystem.RoutesD.cs#L55) |
| `POST` | `/shop_settle` | 等待交易结算完成 | [`Infra/HttpServerSystem.RoutesD.cs:56`](Infra/HttpServerSystem.RoutesD.cs#L56) |
| `POST` | `/shop_close` | 购买完毕或查看后关闭商店 | [`Infra/HttpServerSystem.RoutesD.cs:57`](Infra/HttpServerSystem.RoutesD.cs#L57) |

### `tb_sell`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2187–L2248)](integrations/dsh-terrabind-tools/lib/index.js#L2187-L2248)
- **功能说明**：卖东西给 NPC：自己挑价钱最好的开店 NPC（心情越好卖得越贵，差不多的挑近的），走过去开店，一格一格卖，卖完关店，报卖了什么、得了多少钱。两种挑货：items 点名卖（可以留几个）；minPrice 扫货，单价不低于这个数的杂物都卖，但热键栏、工具武器装备、弹药鱼饵、药水食物、召唤 Boss 的材料（晶状体、腐肉、椎骨、机械魂）、生命水晶生命果、建材不扫，要卖得点名。收藏的、钱币、身上最好的镐永远不卖。policy=true 按内置的清理规则卖：更好的体验的魔杖、宠物、矿车、不能飞的坐骑（史莱姆鞍留一个）、时装、纪念章、比最好那件差的镐斧锤钓竿、比身上穿的防御低的护甲(20 分钟内刚捡到/开袋出来的、稀有度更高的、凑得成一整套新套装的护甲不算淘汰)。魔镜、冰雪镜、手机、贝壳电话、魔法/恶魔海螺这类回城物品点名也不卖;魂、钥匙、boss 召唤物出售规则也不卖。keep 认类别名 souls/keys/summons/ammo。先用 preview=true 看会卖什么、能得多少、各 NPC 的价格系数，再正式卖。最多等 30 秒；没完就在后台继续，结束时推送 sell 的 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `chests` | `boolean` | 否 | true 时清仓：把附近箱子里按清理规则该卖的取出来卖掉，背包满了分几轮，别的参数不用给 |
| `items` | `string` | 否 | 点名卖，用顿号或逗号分开。名字后面加 :数字 表示留几个，比如 "水晶碎块:30、蛛网、金色平台"。中文名、英文名、物品 id 都行 |
| `keep` | `string` | 否 | 这些不卖，用顿号分开，可选 |
| `minPrice` | `string` | 否 | 扫货：单价不低于这个的都卖，比如 "1金"、"50银"。和 items 可以一起用 |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等 sell 的 task_done。默认 false |
| `npc` | `string` | 否 | 指定卖给谁（职业名或名字，包含就算），可选。不写就挑价钱最好的 |
| `policy` | `boolean` | 否 | true 时按清理规则卖（魔杖/宠物/矿车/不能飞的坐骑/时装/纪念章/淘汰的工具和护甲），可以和 items、minPrice 一起用 |
| `preview` | `boolean` | 否 | true 时只算不走：列出会卖什么、单价、总价、哪些不卖和为什么、各 NPC 价格系数 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/sell` | 找附近商人 NPC 批量出售背包杂物/指定物品 | [`Infra/Day3Http.cs:1016`](Infra/Day3Http.cs#L1016) |
| `GET` | `/sell_status` | 轮询出售任务状态与进账金额 | [`Infra/Day3Http.cs:1037`](Infra/Day3Http.cs#L1037) |
| `POST` | `/sell_stop` | 停止出售任务 | [`Infra/Day3Http.cs:1038`](Infra/Day3Http.cs#L1038) |
| `POST` | `/chest_purge` | 清理模式（`mode=purge`）：从储物箱取出多余杂物批量变卖 | [`Infra/HttpServerSystem.RoutesB.cs:41`](Infra/HttpServerSystem.RoutesB.cs#L41) |
| `GET` | `/chest_purge_status` | 轮询清箱变卖进度 | [`Infra/HttpServerSystem.RoutesB.cs:42`](Infra/HttpServerSystem.RoutesB.cs#L42) |
| `POST` | `/chest_purge_stop` | 停止清箱变卖 | [`Infra/HttpServerSystem.RoutesB.cs:43`](Infra/HttpServerSystem.RoutesB.cs#L43) |

### `tb_craft`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2507–L2527)](integrations/dsh-terrabind-tools/lib/index.js#L2507-L2527)
- **功能说明**：合成物品（内部名或中文名，如 IronAnvil、工作台）。需要站在对应工作台旁。要多件直接传 amount（比如 30 个魔粉传 amount=30），不要连调多次。失败时返回 missing（缺的工作站/材料）和 available_names（当前能合成的）。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `amount` | `integer \| string` | 否 | 要几件，默认 1 |
| `item` | `string` | 是 | 物品内部名或显示名 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/craft` | 自动走向所需制作站（工作台/熔炉/砧等）并合成指定物品与数量 | [`Infra/HttpServerSystem.RoutesB.cs:62`](Infra/HttpServerSystem.RoutesB.cs#L62) |

### `tb_hold`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2528–L2542)](integrations/dsh-terrabind-tools/lib/index.js#L2528-L2542)
- **功能说明**：把一件东西拿到手上，背包 10 号以后的也行，会自动换到热键栏。item 和 slot 给一个就够。武器不用手动拿，背包里有更强的自动战斗会自己换上；这个工具用来拿火把、工具、药水、炸弹这些。拿上的不是武器时，15 秒内自动战斗和自动照明不会把它换走（走位照常躲），接着用 tb_call /control 按 use_item 扔或喝，每按一次再续 15 秒；东西用完或换了别的就不再锁。**只想用一下某件东西（日耀碑牌、药水、荧光棒…）并知道用没用出去，直接 tb_call path=/use_item body={"item":"名字或id"}**：它自己拿上手、按一下、回包 used:true/false，没用出去会说原版为什么不让用（要白天/晚上、事件已在进行…）。/control 的写法是 {"use_item":true} 或 {"key":"use_item"}。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `item` | `string` | 否 | 物品内部名或显示名，如 SilverBroadsword |
| `slot` | `integer \| string` | 否 | tb_observe 里的格子号，0–49 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/hold` | 切换手持热键栏槽位或按物品名拿到手上 | [`Infra/HttpServerSystem.RoutesB.cs:58`](Infra/HttpServerSystem.RoutesB.cs#L58) |

## 七、储物与箱子管理

### `tb_stash`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2367–L2386)](integrations/dsh-terrabind-tools/lib/index.js#L2367-L2386)
- **功能说明**：背包快满时用：把用不上的东西存进箱子，一个箱子满了换下一个。热键栏和收藏的不动，留在身上的有最好的镐斧锤和钓竿、虫网、鱼饵、最强的武器、穿墙武器、弹药、药水和吃的、火把、绳、平台、各种木材、炸弹、魔镜、土块、石块、Boss 召唤物、魂、钥匙(夜光/光明/金/暗影/各群系钥匙)；其余都存，包括矿、锭、材料、家具、多余的工具和装备。buff 药水和吃的不用存也不用手动喝：buff 没了模组会自己用掉一个（黑曜石皮药水除外，留着下地狱）。旗子不存，会自动挂到身边。这次还想留别的就写在 keep 里。到了箱子旁会先按原版的「快速堆叠至附近的宝箱」，再打开箱子一格一格存（2~8 秒），存完关上。all=true 时不按上面的留身上规则，除了热键栏、收藏的、虚空袋和钱，背包里的全存（没用的饰品、多余武器、药水都会存）;但魂、钥匙、boss 召唤物、在用的武器和它的弹药 all 也留着。**only=只存点名的**(比如放宝箱怪的箱子只放钥匙):别的一概不动、不先卖,快捷栏里点名的也存(想把快捷栏里的武器放回家就用 only)。keep 也认类别名 souls/keys/summons/ammo。**默认回家存**：先用魔镜回城（不跑回去），存进家里（出生点附近）的箱子，顺便把宠物里的东西也清进去；存完人在家，要回去干活自己 tb_nav 走回去。**不要存进野外的箱子**（洞里、地牢、神庙那些天然箱子不是自己的）。只有人已经站在家里或自己盖的储物室旁边时才用 here=true 存身边的箱子。出生点设在别处的床（比如世纪之花场地）时魔镜回的是那张床，那里没箱子会报 no_chest_nearby。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `all` | `boolean` | 否 | true = 背包（热键栏以外）全存，收藏的、虚空袋、钱、魂、钥匙、召唤物、在用的武器弹药除外。默认 false 按留身上规则 |
| `here` | `boolean` | 否 | true = 不回城，存进身边的箱子（只在家里或自己的储物室旁边用）。默认 false 回家存 |
| `keep` | `string` | 否 | 这次要留在身上的东西，名字包含就算，逗号分开，可选，比如 铁锭,凝胶 |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束（回家存是 types=home_stash，here 是 types=stash）。默认 false |
| `only` | `string` | 否 | 只存这几样(名字或 id,逗号分开),别的都不动;快捷栏里点名的也存。和 here 一起用就是只往身边箱子放这几样 |
| `radius` | `integer \| string` | 否 | here=true 时上下左右找多远的箱子，默认 80；回家存时是回城点周围多远，默认 40 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/stash` | 自动回家走向储物箱，将背包多余物品分类存入箱子 | [`Infra/HttpServerSystem.RoutesB.cs:39`](Infra/HttpServerSystem.RoutesB.cs#L39) |

### `tb_stash_take`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2387–L2402)](integrations/dsh-terrabind-tools/lib/index.js#L2387-L2402)
- **功能说明**：从附近的箱子取东西：按名字找到放着它的箱子，走过去取回背包。名字包含就算，比如 铁锭。不知道存在哪就先用 tb_stash_chests（以前存过的，不限距离）或 tb_stash_list（附近的）。附近没有但远处存过时，结果会说在哪个箱子、radius 给多少。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `count` | `integer \| string` | 否 | 取多少，不填全取 |
| `name` | `string` | 是 | 物品名，包含就算 |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `radius` | `integer \| string` | 否 | 上下左右找多远的箱子，默认 80 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/stash_take` | 从储物箱中按名称/数量自动取出所需物品 | [`Infra/HttpServerSystem.RoutesB.cs:39`](Infra/HttpServerSystem.RoutesB.cs#L39) |

### `tb_stash_list`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2403–L2417)](integrations/dsh-terrabind-tools/lib/index.js#L2403-L2417)
- **功能说明**：看附近箱子里都有什么、每个箱子还剩几格。只读，不走路。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `radius` | `integer \| string` | 否 | 上下左右找多远的箱子，默认 80 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/stash_list` | 查询所有已登记储物箱中的物品汇总清单（支持关键词筛选） | [`Infra/HttpServerSystem.RoutesB.cs:45`](Infra/HttpServerSystem.RoutesB.cs#L45) |

### `tb_stash_chests`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2418–L2438)](integrations/dsh-terrabind-tools/lib/index.js#L2418-L2438)
- **功能说明**：查以前存过东西的箱子里现在有什么，不限距离，不走路。tb_stash、tb_stash_take 用过的箱子都记在世界存档里，重开游戏还在。name 可选：给了只列装着它的箱子，比如 乌木，带每个箱子离人多远。要取就用 tb_stash_take，radius 给到比距离大一点。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `name` | `string` | 否 | 物品名，包含就算，可选 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/stash_chests` | 列出储物室/附近所有储物箱的坐标、空位数与分类标签 | [`Infra/Day3Http.cs:414`](Infra/Day3Http.cs#L414) |

### `tb_storage_room`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2469–L2492)](integrations/dsh-terrabind-tools/lib/index.js#L2469-L2492)
- **功能说明**：就地盖储物室：两层地板、工作台、火把和最多 6 个箱子，放在脚下这一片。箱子要提前合好带在身上（木材 8 + 铁锭或铅锭 2，要工作台），木材或石块铺地板，工作台和火把缺了会自己合。12 宽放 4 箱，16 宽放 6 箱。位置定下来就存成蓝图，怪来了自动停工，打完按蓝图核对；没盖完时什么参数都不给再发一次就接着盖。寻路不会挖蓝图范围。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `chest_count` | `integer \| string` | 否 | 箱子数，最多 6，默认 6 |
| `forget` | `boolean` | 否 | true 时放弃没盖完的蓝图 |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `w` | `integer \| string` | 否 | 宽度，默认 12 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/storage_room` | 自动选址并建造标准化储物室（含多排宝箱与照明） | [`Infra/HttpServerSystem.RoutesD.cs:63`](Infra/HttpServerSystem.RoutesD.cs#L63) |
| `GET` | `/storage_room_status` | `action=status` 或等待时查询建造进度 | [`Infra/HttpServerSystem.RoutesD.cs:64`](Infra/HttpServerSystem.RoutesD.cs#L64) |
| `POST` | `/storage_room_stop` | `action=stop` 或取消时停止建造 | [`Infra/HttpServerSystem.RoutesD.cs:65`](Infra/HttpServerSystem.RoutesD.cs#L65) |

## 八、钓鱼与渔夫任务

### `tb_fish_farm`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2249–L2277)](integrations/dsh-terrabind-tools/lib/index.js#L2249-L2277)
- **功能说明**：建渔场：一个内部 18 宽 20 高的空心方块，下面 18×17 是水，水面和水下各有整行平台共 3 层，掉下去在哪都能跳上来，上面放椅子，左右两边各一扇门，都在地面高度。建好后走进去用 tb_fish 坐着钓。站在平地上调用，不给坐标就建在脚边右侧，人留在坑外隔空施工。开工前要带齐：镐、平台 54 个、椅子、门 2 扇、方块若干（外壳缺多少补多少，什么方块都行，沙子这类会塌的外壳会自动换掉）、水桶，背包至少空 5 格，不够先 tb_stash。水桶先备好，建议 20 个空桶，桶全打满后从门走进渔场，站在平台上往下倒，倒完走到最近的水边再打，不限距离，空岛上也能建，来回到 304 格水；有无底水桶就直接倒。缺东西时结果会列全。位置定下来就存成蓝图，死了、被打断、5 分钟没做完、重开游戏都还在：什么参数都不给再发一次，人会走回原位，按蓝图核对后接着做，已做的不会重做。给旧渔场里的坐标就按现在的蓝图补齐。寻路不会挖蓝图范围。蓝图选错了地方用 forget=true 放弃。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `forget` | `boolean` | 否 | true 时放弃没做完的蓝图 |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `x` | `integer \| string` | 否 | 左墙列，新开时用，可选，默认脚边右侧。接着做时不用给 |
| `y` | `integer \| string` | 否 | 平台那一行，就是地面行，新开时用，可选，默认脚下那行 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/fish_farm` | 自动修建带安全遮蔽与达标水体的渔场 | [`Infra/HttpServerSystem.RoutesB.cs:22`](Infra/HttpServerSystem.RoutesB.cs#L22) |
| `GET` | `/fish_farm_status` | `action=status` 或等待时查询修建进度 | [`Infra/HttpServerSystem.RoutesB.cs:24`](Infra/HttpServerSystem.RoutesB.cs#L24) |
| `POST` | `/fish_farm_stop` | `action=stop` 或取消时停止 | [`Infra/HttpServerSystem.RoutesB.cs:25`](Infra/HttpServerSystem.RoutesB.cs#L25) |

### `tb_fish`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2278–L2307)](integrations/dsh-terrabind-tools/lib/index.js#L2278-L2307)
- **功能说明**：自动钓鱼：走到水边，用背包里最好的钓竿抛竿，咬钩就收，一杆接一杆，钓够或到时间就停。要钓竿和鱼饵，水池至少 75 格，300 格以上才不打折。不给坐标就找最近的水，不限距离，不钓岩浆和蜂蜜。怪贴身时会先打，打完接着钓。渔夫任务的鱼要在任务写的地方钓。结果带收获、咬钩次数和渔力。默认最多钓 4 分钟。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `count` | `integer \| string` | 否 | 钓多少条停，默认 20 |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `seconds` | `integer \| string` | 否 | 最多钓多少秒，默认 240，不超过 280 |
| `x` | `integer \| string` | 否 | 水面格 x，可选 |
| `y` | `integer \| string` | 否 | 水面格 y，可选 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/fish` | 自动前往渔场/水体抛竿钓鱼、自动提竿与喝药 | [`Infra/HttpServerSystem.RoutesB.cs:26`](Infra/HttpServerSystem.RoutesB.cs#L26) |
| `GET` | `/fish_status` | `action=status` 或等待时查询钓鱼收获与进度 | [`Infra/HttpServerSystem.RoutesB.cs:27`](Infra/HttpServerSystem.RoutesB.cs#L27) |
| `POST` | `/fish_stop` | `action=stop` 或取消时停止钓鱼 | [`Infra/HttpServerSystem.RoutesB.cs:28`](Infra/HttpServerSystem.RoutesB.cs#L28) |

### `tb_catch_bait`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2308–L2327)](integrations/dsh-terrabind-tools/lib/index.js#L2308-L2327)
- **功能说明**：抓鱼饵：用背包里的虫网抓身边能当鱼饵的小动物（蠕虫、蚱蜢、蜗牛、蝴蝶、萤火虫等），自己走过去追。要虫网，虫网向商人买。小动物白天地表多，下雨时蠕虫多，夜里有萤火虫。附近没有时结果是 no_bait_critter_nearby，换个地方或换个时间。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。平时不用发：模组默认就在闲着和赶路时顺手抓，身上鱼饵满 30 就停；只有急缺、要一次抓很多时才用这个。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `count` | `integer \| string` | 否 | 抓多少只，默认 10 |
| `radius` | `integer \| string` | 否 | 找多远，默认 60 |
| `seconds` | `integer \| string` | 否 | 最多抓多少秒，默认 120 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/catch_bait` | 自动用虫网抓附近小动物/萤火虫/蠕虫收集鱼饵 | [`Infra/HttpServerSystem.RoutesB.cs:30`](Infra/HttpServerSystem.RoutesB.cs#L30) |
| `GET` | `/catch_bait_status` | `action=status` 或等待时查询抓饵进度 | [`Infra/HttpServerSystem.RoutesB.cs:31`](Infra/HttpServerSystem.RoutesB.cs#L31) |
| `POST` | `/catch_bait_stop` | `action=stop` 或取消时停止 | [`Infra/HttpServerSystem.RoutesB.cs:32`](Infra/HttpServerSystem.RoutesB.cs#L32) |

### `tb_angler`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2328–L2366)](integrations/dsh-terrabind-tools/lib/index.js#L2328-L2366)
- **功能说明**：渔夫任务：不带参数时看今天要什么鱼、在哪钓、今天交过没有、身上有没有。**auto=true 一条龙（推荐）**：没救过渔夫先去海边等他刷出来叫醒 → 服务器按原版规则找能钓今天任务鱼的水（地形+高度都对）→ 走过去钓到任务鱼 → 回去交。联机默认两人一起（duo）：把水池发给队友一起钓，两人都钓到再一起交，各领一份奖励；队友叫你一起时你闲着会自动跟着做（有 angler_invite 事件）。要鱼竿、鱼饵、6 个空格。很久（几分钟到十几分钟），后台跑，结束推 angler_auto 的 task_done。turn_in=true 时只走到渔夫那里交鱼领奖。一天只能交一次，黎明换任务。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `auto` | `boolean` | 否 | true = 渔夫任务一条龙（找渔夫、找水、钓、交） |
| `duo` | `boolean` | 否 | auto 时两人一起做，联机默认 true；false 只做自己的 |
| `stop` | `boolean` | 否 | true = 停掉正在跑的 auto |
| `turn_in` | `boolean` | 否 | true 时去交任务，默认只看 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET` | `/angler` | `action=info`：查看今日渔夫任务鱼、目标群系与提交状态 | [`Infra/HttpServerSystem.RoutesB.cs:33`](Infra/HttpServerSystem.RoutesB.cs#L33) |
| `POST` | `/angler_turn_in` | `action=turn_in`：带着任务鱼去找渔夫交任务领奖 | [`Infra/HttpServerSystem.RoutesB.cs:34`](Infra/HttpServerSystem.RoutesB.cs#L34) |
| `POST` | `/angler_auto` | `action=auto`：全自动接任务、去对应群系钓任务鱼并交差 | [`Infra/HttpServerSystem.RoutesB.cs:35`](Infra/HttpServerSystem.RoutesB.cs#L35) |
| `GET` | `/angler_auto_status` | `action=status`：查询全自动渔夫任务进度 | [`Infra/HttpServerSystem.RoutesB.cs:36`](Infra/HttpServerSystem.RoutesB.cs#L36) |
| `POST` | `/angler_auto_stop` | `action=stop`：停止全自动渔夫任务 | [`Infra/HttpServerSystem.RoutesB.cs:37`](Infra/HttpServerSystem.RoutesB.cs#L37) |

## 九、建造、设施与场地

### `tb_build_house`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2439–L2468)](integrations/dsh-terrabind-tools/lib/index.js#L2439-L2468)
- **功能说明**：盖能住 NPC 的房子：每间 5 格宽、8 格高，实心地板，平台立柱和屋顶（平台能穿过去，当门用），背景墙铺满，每间一张椅子、一张桌子（最后一间是工作台）、一个火把，盖完问原版每间合不合格。站在平地上调用，不给坐标就盖在脚边右侧，人留在房子外面隔空施工。开工前要带齐：镐、火把每间 1 个、木材（哪种木头都行，乌木、红木、针叶木照样用；够合平台、工作台、椅子、桌子和墙，缺多少结果会列），背包至少空 5 格，不够先 tb_stash。地基下的沙子会换成方块。位置定下来就存成蓝图，怪来了自动停工，打完回原位按蓝图核对；死了、5 分钟没盖完、重开游戏都还在：什么参数都不给再发一次就接着盖，已盖的不重做。寻路不会挖蓝图范围。蓝图选错了地方用 forget=true 放弃。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `dir` | `integer \| string` | 否 | 1 盖在右边，-1 盖在左边，默认 1 |
| `forget` | `boolean` | 否 | true 时放弃没盖完的蓝图 |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `rooms` | `integer \| string` | 否 | 几间，1 到 4，默认 1，接着盖时不用给 |
| `x` | `integer \| string` | 否 | 靠人这一头的地板角，新开时用，可选 |
| `y` | `integer \| string` | 否 | 地板行，就是地面行，新开时用，可选 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/build_house` | 自动建造符合 NPC 入住标准的房屋（墙、门、桌椅、火把） | [`Infra/HttpServerSystem.RoutesD.cs:27`](Infra/HttpServerSystem.RoutesD.cs#L27) |
| `GET` | `/build_house_status` | `action=status` 或等待时查询建房进度 | [`Infra/HttpServerSystem.RoutesD.cs:66`](Infra/HttpServerSystem.RoutesD.cs#L66) |
| `POST` | `/build_house_stop` | `action=stop` 或取消时停止建房 | [`Infra/HttpServerSystem.RoutesD.cs:67`](Infra/HttpServerSystem.RoutesD.cs#L67) |

### `tb_gem_farm`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2152–L2186)](integrations/dsh-terrabind-tools/lib/index.js#L2152-L2186)
- **功能说明**：宝石农场：地下一个 100 宽 × 18 高的长方形，最下面一排是石头地面（原有的黑檀石这类也算），每 4 格种一棵宝石树（中线绳两边不种，共 23 个位置），顶行和中线两边插火把（顶行的要有背景墙才插得上）。action=build 建：站在要当地面的那一行上，人站的列是中间；必须在地表层以下；要镐、石块约 100、平台 150 以上（脚手架用）、绳 20；被打断再发 build 接着建，要好几分钟，用 noWait。status：每个位置是空、苗还是长成，身上有多少宝石果、宝石、橡实。plant：把空位种满，gem 指定种哪种（钻石/琥珀/红玉/翡翠/蓝玉/黄玉/紫晶），不写就挑身上最值钱的；没有宝石果会拿宝石 + 橡实现合（橡实砍树掉，宝石用 tb_mine_item 挖矿或砍天然宝石树）。harvest：砍长成的树，捡宝石、宝石果和石块，再自动补种。宝石树平均半小时长成一棵，一棵平均掉 1.5 颗宝石、2 个宝石果。卖宝石用 tb_sell 点名，扫货不卖宝石。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `action` | `string` | 是 | build / status / plant / harvest |
| `gem` | `string` | 否 | plant/harvest 时种哪种宝石，可选 |
| `name` | `string` | 否 | 哪座农场，比如 宝石农场1，可选，不写就是最近的 |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束事件（build 是 arena_build，种和收是 gem_farm）。默认 false |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/gem_farm` | 在地下层自动建造宝石果树农场（清理空间、铺石块、种宝石橡果） | [`Infra/ArenaHttp.cs:214`](Infra/ArenaHttp.cs#L214) |
| `GET` | `/gem_farm_status` | 查询宝石农场建造进度 | [`Infra/ArenaHttp.cs:248`](Infra/ArenaHttp.cs#L248) |
| `POST` | `/gem_farm_stop` | 停止宝石农场任务 | [`Infra/ArenaHttp.cs:249`](Infra/ArenaHttp.cs#L249) |
| `GET` | `/arena_build_status` | 底层复用场地建造器时查询状态 | [`Infra/ArenaHttp.cs:251`](Infra/ArenaHttp.cs#L251) |
| `POST` | `/arena_build_stop` | 底层复用场地建造器时停止任务 | [`Infra/ArenaHttp.cs:252`](Infra/ArenaHttp.cs#L252) |

### `tb_clear_graves`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2493–L2506)](integrations/dsh-terrabind-tools/lib/index.js#L2493-L2506)
- **功能说明**：清掉附近的墓碑：自己走过去一个个挖掉，掉落不捡。死多了墓碑成片会变成墓地环境，白天也刷僵尸。每次复活后会自动清一次身边 60 格内的，这个工具用来清更远的。最多等 30 秒；没完就在后台继续，结束时推送 task_done 事件。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等结束。默认 false |
| `radius` | `integer \| string` | 否 | 上下左右找多少格，可选，默认 100 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/clear_graves` | 清理附近墓碑以消除墓地生态 | [`Infra/HttpServerSystem.RoutesB.cs:50`](Infra/HttpServerSystem.RoutesB.cs#L50) |

### `tb_template`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2682–L2744)](integrations/dsh-terrabind-tools/lib/index.js#L2682-L2744)
- **功能说明**：照模板盖房（默认 23×8 双间晶塔房：两间合格 NPC 房 + 中间晶塔位）。自己清场、砸掉房间里的野生墙、从下往上铺方块平台、按房间铺墙、放门/工作台/椅子/火把；npcs 给了就把 NPC 分进两间并带回家；晶塔按当地环境挑（auto），身上没有就分完房后找心情够好的 NPC 买，买不到会报 NPC 心情原话。盖完标保护区（导航不挖）。**先 dry=true 看计划（左上角、要清几格、缺什么料）**；不给 y 就按 x..x+22 那段地面放。**盖之前先问玩家**：NPC 在 bot 盖的房子里容易死，地狱这类危险地方最好由玩家自己造。最多等 30 秒，没盖完在后台继续，结束推送 task_done（build_template）。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `dry` | `boolean` | 否 | true 只看计划不开工 |
| `noWait` | `boolean` | 否 | true 时发出就返回，用 tb_wait 等 build_template 的 task_done |
| `npcs` | `string` | 否 | 分进两间房的 NPC，逗号分开，比如 渔夫,服装商；可选 |
| `pylon` | `string` | 否 | auto（默认，按当地环境，身上没有去 NPC 那里买）/ none（不放）/ 晶塔名 |
| `template` | `string` | 否 | 模板名，默认 pylon_house_23x8 |
| `x` | `integer \| string` | 是 | 模板左上角的列 |
| `y` | `integer \| string` | 否 | 模板左上角的行；不给按地面（模板最后一行是地面） |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/build_template` | 按内置模板或蓝图建造结构（如各类农场、房间模板） | [`Infra/Day3Http.cs:257`](Infra/Day3Http.cs#L257) |
| `GET` | `/build_template_status` | `action=status` 或等待时查询模板建造进度 | [`Infra/Day3Http.cs:292`](Infra/Day3Http.cs#L292) |
| `POST` | `/build_template_stop` | `action=stop` 或取消时停止 | [`Infra/Day3Http.cs:293`](Infra/Day3Http.cs#L293) |

## 十、自定义建筑设计与渲染

### `tb_palette`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2745–L2769)](integrations/dsh-terrabind-tools/lib/index.js#L2745-L2769)
- **功能说明**：查能用来盖东西的素材（方块、平台、背景墙、家具、油漆）：名字、主色、性质、背包里有几个。设计稿（tb_design）里直接写这里的名字就行（木材、木墙、木椅、木材@深红漆），不用记编号；想知道有哪些料、什么颜色、背包里有什么、哪些算 NPC 房间的椅子桌子光源时用它。只读，不动人。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `flag` | `string` | 否 | 按性质筛：house（NPC 认的墙）、room_chair / room_table / room_light / room_door（NPC 房间要的椅子/桌子/光源/门）、glows（发光）、on_floor / hangs / on_wall（放地上/吊着/挂墙） |
| `have` | `boolean` | 否 | true 只要背包里有的 |
| `kind` | `string` | 否 | block / platform / wall / furniture / paint；不给就都查 |
| `limit` | `integer \| string` | 否 | 最多几条，默认 20 |
| `near` | `string` | 否 | 按主色从近到远排，给 #rrggbb，比如 #8c6239 |
| `q` | `string` | 否 | 名字里包含的字（中文或英文内部名），比如 木、砖、椅、chair |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `GET / POST` | `/palette` | 查询或按关键词检索可用建筑方块、背景墙与家具调色板 ID | [`Infra/PaletteHttp.cs:33`](Infra/PaletteHttp.cs#L33) |

### `tb_design`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2770–L2873)](integrations/dsh-terrabind-tools/lib/index.js#L2770-L2873)
- **功能说明**：照你自己的设计盖东西。设计稿是一段 JSON（写进文件给 file，或者直接给 design）：
{"size":[宽,高], "legend":{"#":"木材","=":"木平台","o":"木墙","R":"红砖@深红漆","/":"木材:br"}, "tiles":["####","#..#","####"], "walls":["....",".oo.","...."], "objects":[{"key":"木椅","on":[1,2],"facing":"right"},{"key":"火把","at":[2,1]}]}
legend 一个字符对一种素材，直接写物品名（写错了、或者有好几种叫这个名字的，会把候选列给你）；后面加 @漆名 是刷漆（@深红漆），加 :half :bl :br :tl :tr 是半砖和斜坡（两个字母 = 实心直角在哪个角，b 下 t 上 l 左 r 右）；"." 表示这格不管；把一个字符对成 null 是"这格必须空着"（施工会清掉、验收会查），人要走的步道和门洞用它留出三格净高，不然原来在那儿的树叶土块不会清。tiles 是前景（方块、平台）的字符画，walls 是背景墙的字符画，都是一行一个字符串、从上到下，左上角是 (0,0)。objects 是家具：on = 站在那格上面，under = 挂在那格下面，at = 左上角在那格；facing 写 left / right 是朝哪边。
action=preview：不花材料、不动世界。不给 x：摆到空白画布上检查——房间能不能住 NPC 和缺什么、哪件家具悬空、左右对不对称、要哪些材料和油漆各多少，并存一张图。给了 x（y 可以不给）：摆在世界里那个位置看和周围搭不搭（拍完原样放回），告诉你真盖要先清几格。改稿再 preview，满意了再盖。
action=site：这份设计稿放哪合适，在你附近挑几个候选（要清几格、地面平不平、压不压到别人盖的东西）。
action=build：真盖。x、y 是设计稿左上角（用 site 给的或者自己定；不给 y 就把最后一行落在地面上；不给 x 会先给你候选位置）。先 dry=true 看计划和缺料。开工后自己走过去、清场、砸掉不对的墙、从站的那一角往对角一格一格放、摆家具、敲形状、刮掉旧漆（要带漆铲）、刷漆（身上有喷漆器时放下去就带漆，没有就要漆刷刷方块家具、漆滚刷墙）。结束时告诉你和设计稿还有哪几格不一样；同样的参数再跑一次只补缺的。最多等 30 秒，没盖完在后台继续，结束推 build_template 的 task_done。
action=verify：任何时候拿设计稿和世界对一遍（x 用盖的时候的），列出不一样的格（包括要空着却有东西的格、导航在工地附近垫了没拆的方块），并存一张把它们圈红的图。
action=status 看进度，action=stop 停。
NPC 要住的房子盖之前先问玩家。设计稿最大 108×108。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `action` | `string` | 是 | preview / site / build / verify / status / stop |
| `design` | `string` | 否 | 或者直接给设计稿 JSON 文本 |
| `dry` | `boolean` | 否 | build：true 只看计划和缺料，不开工 |
| `file` | `string` | 否 | 设计稿 JSON 文件的绝对路径（改稿只改文件，不用每次把全文发一遍） |
| `from` | `string` | 否 | build：从哪一角开始放，left / right / auto（默认：人在工地哪半边就是哪边） |
| `noWait` | `boolean` | 否 | build：true 发出就返回，用 tb_wait 等 build_template 的 task_done |
| `x` | `integer \| string` | 否 | 设计稿左上角的列。build、verify 要给；preview 给了就是摆在实地看 |
| `y` | `integer \| string` | 否 | 设计稿左上角的行；不给按地面（那里已经盖过这份设计稿的会自己对上） |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/design_site` | `action=site`：勘测选址并返回地形尺寸与可建区域 | [`Infra/DesignHttp.cs:70`](Infra/DesignHttp.cs#L70) |
| `POST` | `/design_verify` | `action=verify`：校验自定义建筑蓝图语法、材料缺口与碰撞 | [`Infra/DesignHttp.cs:70`](Infra/DesignHttp.cs#L70) |
| `POST` | `/design_preview` | `action=preview`：生成蓝图字符画/结构预览 | [`Infra/DesignHttp.cs:69`](Infra/DesignHttp.cs#L69) |
| `POST` | `/design_build` | `action=build`：按校验通过的蓝图在世界中施工 | [`Infra/DesignHttp.cs:69`](Infra/DesignHttp.cs#L69) |
| `GET` | `/design_build_status` | `action=status`：查询蓝图施工进度 | [`Infra/DesignHttp.cs:69`](Infra/DesignHttp.cs#L69) |
| `POST` | `/design_build_stop` | `action=stop`：停止蓝图施工 | [`Infra/DesignHttp.cs:69`](Infra/DesignHttp.cs#L69) |

### `tb_render`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L2874–L2911)](integrations/dsh-terrabind-tools/lib/index.js#L2874-L2911)
- **功能说明**：把世界里一块矩形区域画成一张 PNG（和游戏里看到的一样，四周带格坐标标尺），返回图片文件路径。盖完想看成品、动工前想看一片地长什么样时用。light=full 全亮（默认），real 是真实光照（配 time=night 能看火把照到哪）。联机时离人太远、没从服务器收到的地方是空的。只读，不动人；看不了图片就用 tb_grid。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `light` | `string` | 否 | full（默认，全亮）/ real（真实光照） |
| `name` | `string` | 否 | 图片文件名（不带 .png）；不给自动起 |
| `time` | `string` | 否 | current / day / night / dawn / dusk；real 光照时有用 |
| `x0` | `integer \| string` | 是 | 左上角的列 |
| `x1` | `integer \| string` | 是 | 右下角的列 |
| `y0` | `integer \| string` | 是 | 左上角的行 |
| `y1` | `integer \| string` | 是 | 右下角的行 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `POST` | `/render` | 将世界指定区域渲染为 PNG 图片文件以便直观检查建筑效果 | [`Infra/RenderHttp.cs:52`](Infra/RenderHttp.cs#L52) |

## 十一、本机一键联机管理

### `tb_mp_start`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L3103–L3157)](integrations/dsh-terrabind-tools/lib/index.js#L3103-L3157)
- **功能说明**：一键开本机联机（只支持 Windows + Steam 版 tModLoader）：调 AiTerra 仓库的 tools/mp/start-mp.ps1，开 1 个专用服务器 + ai_count 个 AI 客户端（各自存档目录、各自 HTTP 端口 http_base、http_base+1…，窗口静音），human=true 再开一个给真人玩的窗口（那个窗口 AI 不接管）。世界不存在就按 world_size/difficulty/seed 新建，角色不存在就自动建。要等模组加载、建世界、进服，**几分钟**。开好后本插件自动改连第 connect 个 AI（默认 1，0 不改），其余 AI 要各配一个 agent（另一个 DSH 配置里把插件 port 设成它的端口，或那边 tb_connect ai=k）。端口被占用（比如已经开着一个游戏）会直接报错，换 http_base/server_port。点停止只停脚本，已经开起来的游戏窗口不关，用 tb_mp_stop。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `ai_count` | `integer \| string` | 否 | AI 客户端个数 1~4，默认 2 |
| `ai_names` | `string` | 否 | AI 角色名，逗号分开，默认 AI-1,AI-2…（角色已存在时不改名） |
| `connect` | `integer \| string` | 否 | 开好后本插件连第几个 AI，默认 1，0 不改连 |
| `difficulty` | `integer \| string` | 否 | 新建世界难度：0 经典 1 专家 2 大师 3 旅行，默认 0 |
| `http_base` | `integer \| string` | 否 | 第 1 个 AI 的 HTTP 端口，后面的依次 +1，默认 17878 |
| `human` | `boolean` | 否 | 再开一个真人玩的窗口，默认不开 |
| `human_name` | `string` | 否 | 真人窗口新建角色的名字，默认 Player |
| `human_player` | `string` | 否 | 真人用已有角色：.plr 文件完整路径 |
| `join_timeout` | `integer \| string` | 否 | 等 AI 进世界最多几秒，默认 240 |
| `keep_sound` | `boolean` | 否 | AI 窗口不静音 |
| `root` | `string` | 否 | 联机存档总目录，默认 文档\My Games\Terraria\AiTerra-MP |
| `seed` | `string` | 否 | 新建世界的种子，可选 |
| `server_port` | `integer \| string` | 否 | 服务器端口，默认 7777 |
| `source_dir` | `string` | 否 | 从哪个 tModLoader 存档目录拷模组和设置（只读不改），默认 文档\My Games\Terraria\tModLoader |
| `world` | `string` | 否 | 世界名，默认 AiTerraWorld |
| `world_size` | `integer \| string` | 否 | 新建世界大小：1 小 2 中 3 大，默认 2 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `LOCAL` | PowerShell `tools/mp/start-mp.ps1` | 本地脚本启动 tModLoader 专用服务器 + 多个 AI 客户端（非游戏内 HTTP 接口）；启动后通过 `GET /team` 切换连接 | 本地脚本 / 插件内存状态 |

### `tb_mp_status`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L3158–L3173)](integrations/dsh-terrabind-tools/lib/index.js#L3158-L3173)
- **功能说明**：看一键联机开的进程（服务器、各 AI 客户端、真人窗口）、每个 AI 的 HTTP 端口在不在听、本插件现在连哪个。save=true 让服务器马上存一次世界。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `root` | `string` | 否 | 联机存档总目录，tb_mp_start 时给过别的 root 才要写 |
| `save` | `boolean` | 否 | true 时马上存世界 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `LOCAL` | PowerShell `tools/mp/start-mp.ps1 -Status / -Save` | 本地脚本检查联机进程、各端口监听状态或触发服务器存盘 | 本地脚本 / 插件内存状态 |

### `tb_mp_stop`

- **工具定义位置**：[`integrations/dsh-terrabind-tools/lib/index.js` (L3174–L3189)](integrations/dsh-terrabind-tools/lib/index.js#L3174-L3189)
- **功能说明**：关掉一键联机：先存世界，AI 客户端存角色退出，再停服务器。真人窗口还开着时不关，要真人先在自己窗口里存档退出；force=true 连真人窗口一起强关（真人角色不存）。

**参数列表**

| 参数 | 类型 | 必填 | 说明 |
|---|---|:---:|---|
| `force` | `boolean` | 否 | true 时真人窗口也强关，不存真人角色 |
| `root` | `string` | 否 | 联机存档总目录，tb_mp_start 时给过别的 root 才要写 |

**对应 HTTP 实现**

| 方法 | HTTP 端点 / 机制 | 说明 | C# 模组路由位置 |
|---|---|---|---|
| `LOCAL` | PowerShell `tools/mp/start-mp.ps1 -Stop` | 本地脚本保存世界并关闭所有 AI 客户端与专用服务器 | 本地脚本 / 插件内存状态 |
