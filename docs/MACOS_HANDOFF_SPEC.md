# FarSight (轻暖远眺护眼助手) — macOS 1:1 复刻设计规格与 AI 交接手册

> **用途**：本文件是 FarSight（Windows 版 v0.0.6+）的完整产品设计、视觉规范、核心算法与 macOS 原生实现对照规格书。  
> **目标**：让 macOS 上的 AI 开发助手（Claude / Gemini / Codex / Cursor）在 **不走样、不重新发明轮子、不踩已填过的坑** 的前提下，1:1 还原 FarSight 的外观、交互、护眼引擎与光学体验。

---

## 1. 给 macOS AI 的推荐技术栈与架构原则

### 1.1 推荐技术栈
- **语言与框架**：**Swift 5.9+ / SwiftUI + AppKit 混合**（macOS 13.0+，推荐针对 macOS 14.2+ Sonoma / Sequoia 优化以原生支持 CoreAudio 进程音频检测）。
- **核心分层（必须严格解耦，与 Windows 版 `FarSight.Core` / `FarSight.App` 一致）**：
  1. **`FarSightCore`（纯 Swift Package，零 UI/系统依赖，可 100% 跑确定性单元测试）**：
     - `EyeCareEngine`（20-20-20 + 离屏长休状态机）
     - `DisplayScheduleCalculator`（4 阶段 PCHIP 平滑节律曲线）
     - `SolarTimeCalculator`（NOAA 离线日出日落计算）
     - `AudioSessionPolicy`（视频/会议/纯音乐判定策略）
     - `TelemetryStore`（本地 JSON / JSONL 统计读写）
     - `VersionComparer`（版本比较与更新校验）
  2. **`FarSightMac`（AppKit + SwiftUI 壳层）**：
     - 菜单栏状态项（`NSStatusItem` + `NSPopover`）
     - 主设置窗口（`NSWindow` 固定尺寸 `940 × 626`，无滚动条）
     - 顶部不抢焦点倒计时胶囊（`NSPanel` `.nonactivatingPanel`）
     - 全屏毛玻璃远眺遮罩（多屏每屏一个无边框 `NSWindow`）
     - 硬件亮度 / 原生 Night Shift / 活动传感器 / 柔音合成器

### 1.2 核心非功能约束（红线）
- **极致轻量**：常驻菜单栏内存控制在 ~30–50 MB，1Hz 后台心跳 CPU 接近 0%，不常驻多余渲染线程。
- **100% 本地隐私**：零网络遥测、零窗口标题采集、零摄像头/麦克风权限（仅进程名粗分类）。
- **零抢焦点打扰**：倒计时胶囊绝对不能抢占键盘焦点（正在写代码/聊天/打游戏时绝不打断输入）。
- **零硬件闪烁与光标卡顿**：绝不使用传统软件 Gamma LUT 覆盖导致光标色偏或卡顿，必须接入 macOS 原生 Night Shift（`CBBlueLightClient`）+ 硬件背光（DDC/CI + 内置屏亮度）。
- **首启不刺眼**：首次启动时读取当前显示器亮度并以此为上限生成自适应曲线，绝不在首次启动或开机时突然把屏幕调亮。

---

## 2. 视觉设计系统（Apple Liquid Glass · 日/夜双主题 1:1 Token）

> 图标资产直接复用仓库中的：
> - 暗色主图标：`src/FarSight.App/Assets/FarSight.png`（256×256，暖暮远山 · 深邃暮色）
> - 亮色主图标：`src/FarSight.App/Assets/FarSightLight.png`（256×256，晨曦蜜桃 · 亮色主题）
> - 交互与视觉高保真参考：直接用浏览器打开仓库根目录的 `index.html` 即可看到完整的 1:1 界面布局、胶囊、图表与双主题效果。

### 2.1 色彩 Token（精确 Hex）

| Token | 亮色主题 · Day（暖白雪花石 + 落日珊瑚） | 暗色主题 · Night（深邃黑曜石 + 琥珀暖光） | 用途 |
| :--- | :--- | :--- | :--- |
| `WindowCanvas` | `#EFEDE8` → `#E8E5DF` → `#E2DED6` | `#13151B` → `#0F1116` → `#0C0D11` | 主窗口背景渐变 |
| `SidebarGlass` | `#ECE9E3` (85%) → `#E3DFD8` (85%) | `#101217` (92%) → `#0B0C10` (92%) | 左侧导航栏（212px 宽） |
| `GlassCard` | `#FFFFFF` (98%) → `#FAF8F5` (88%) | `#262A33` (92%) → `#1A1D24` (86%) | 玻璃卡片填充 |
| `GlassCardBorder` | `#FFFFFF` → `#DCD8D0` → `#CAC4BA` | `rgba(255,255,255,0.36 → 0.09)` | 玻璃卡片高光描边 |
| `BgCardSoft` | `#F4F2EE` (91%) | `#181B21` (87%) | 卡片内子区块（滑块格、长休行） |
| `Accent` | `#EA633A`（悬停 `#D8532B`） | `#FF7B54`（悬停 `#FF8F6D`） | 主强调色（落日珊瑚，亮度曲线、日间柱状图、主按钮） |
| `WarmAccent` | `#E58E26` | `#FFB24D` | 暖琥珀色（色温曲线、深夜 ≥22:00 柱状图、夜间模式状态） |
| `SecondaryAccent` | `#4B7BEC` | `#74A8FF` | 次强调蓝（推迟时长滑块等） |
| `TextPrimary` | `#16171A` | `#F5F7FA` | 主文字 |
| `TextSecondary` | `#525660` | `#A8B0BE` | 次级文字 |
| `TextMuted` | `#838894` | `#737B8A` | 辅助说明文字 |
| `SegmentTrackBg` | `#E4E0D8` | `#13151B` | 分段控件轨道（自动/日间/夜间、日/周） |
| `SegmentActiveBg` | `#FFFFFF` → `#FBF9F6`（边 `#C8C2B8`） | `#40475A` → `#33394A`（边 `#606982`） | 分段控件选中胶囊 |
| `ChartBarTrack` | `#E1DDD5` | `#252934` | 柱状图背景槽 |
| `ChartBarDay` | `#F2734B` → `#D94F26` | `#FF855E` → `#FF5E38` | 常规时段盯屏柱 |
| `ChartBarLate` | `#F2A03A` → `#D87B16` | `#FFBC5E` → `#E89028` | 深夜时段（≥22:00）盯屏柱 |
| `ReminderPillBg` | `#FFFFFF` (99%) → `#F6F3EE` (99%) | `#1E222B` (99%) → `#161920` (99%) | 顶部倒计时胶囊 / 弹窗实色底 |

### 2.2 主题自动切换规则
- 三档：`自动` / `日间` / `夜间`。
- **`自动` 判定规则**：`isSystemDarkMode || SolarTimeCalculator.isNightTime(now)`（系统深色模式优先；否则根据当日真实日出/日落时间自动切换）。
- 切换主题时，左上角品牌图标在 `FarSight.png`（暗）和 `FarSightLight.png`（亮）之间 **0ms 热切换**。

---

## 3. 四个核心窗口与 UI 布局规范

### 3.1 菜单栏图标与悬浮弹窗（Popover · 宽 ~344px）
- **菜单栏图标**：动态绘制单色/暖色环形进度图标（反映本轮 20 分钟已消耗进度，或暂停/远眺状态）。
- **Popover 自上而下 4 块**：
  1. **顶栏**：小圆点 + `FarSight 远眺助手` + 状态徽章（`护眼中` / `远眺中` / `已暂停` / `免打扰`）+ 右侧 2 个图标按钮（主题快切、打开主设置窗口）；副标题显示主显示器名称与调光方式。
  2. **倒计时主卡片**：左侧进度环（默认按“剩余填满/递减”清晰展示，中心大字 `MM:SS` + `下次远眺`）；右侧状态语 + `20-20-20 · 距离屏长休约 XX 分钟` + `[立即远眺 20s]` 主按钮 + `[暂停]` 按钮。
  3. **光学控制卡片**：
     - 硬件亮度滑块（0–100%，实时拖动节流 ~80ms，松手落盘）
     - Night Shift / 色温滑块（强度 0–100% + 右侧 `已开启/已关闭` 开关按钮 + `强度 XX% · XXXXK`，实时拖动节流 ~45ms；拖到 0% 松手时自动关闭 Night Shift）
     - 4 个快捷预设胶囊：`自动` / `办公` / `傍晚` / `深夜` + 底部 `当前策略：xxx`。
  4. **今日摘要三栏**：`今日活跃` | `最长连盯` | `有效休息`。

### 3.2 主设置窗口（Dashboard · 固定 `940 × 626`，零滚动条）
- **左侧栏（212px）**：
  - 顶部品牌区：36×36 圆角图标 + `FarSight` + `轻暖远眺护眼助手`（**不放版本号徽章**，保持极简）。
  - **严格 4 个 Tab**：
    1. `用眼概览`
    2. `亮度与色温`
    3. `护眼节律`
    4. `通用设置`（发现新版本时仅亮一颗极淡的珊瑚色圆点，绝不弹窗打扰）
  - 左下角常驻显示器状态小卡：状态圆点 + 显示器简称 + `亮度% · 夜间强度 XX% / 夜间模式关`。
- **窗口生命周期规范**：
  - 关闭窗口（红叉）时隐藏复用实例以保证二次秒开，同时执行统一的 `ResetTransientViewState()`：重置选中日期为今天、视图回默认「日」视图、关闭所有残余弹窗、清空临时保存提示。
  - 窗口开着切换 Tab 时完整保留当前浏览日期与日/周视图；若窗口跨午夜保持打开且正停留在昨天的“今天”，自动滚动到新的一天。

#### Tab 0：`用眼概览`
- 顶部 4 张等宽 KPI 卡片（大数值用自适应缩放防止省略号截断）：
  1. `今日活跃盯屏`（如 `5.9 小时` + 时段范围 `11:46 - 23:26`）
  2. `今日最长连盯`（如 `59.7 分钟` + 窗口 `21:16-22:21`）
  3. `20-20-20 有效休息`（如 `29 次` + `远眺 7 · 自动休 22`）
  4. `当前光学状态`（如 `40% · 强度 49%` + `夜间高亮: 0m`；历史日期显示当天夜间均态）
- 中间主图表卡片（占满剩余高度）：
  - 标题 + 右上角日期切换器（`< 今天 >`，非今天时点日期文字一键回今天）+ `日 | 周` 分段开关。
  - **日视图**：24 根圆角胶囊柱（00–23 时），常规时段珊瑚橙、≥22:00 暖琥珀，带深色背景槽与 Hover 精确提示框（分钟数 + 占比）。
  - **周视图**：最近 7 天大柱子，Hover 时整列浅底高亮框（与日视图区分开），点击某天柱子直接下钻到该天日视图。
- 底部场景分布横条卡：`今日用眼场景分布`（堆叠彩条 + 图例：`编码 / 阅读浏览 / 通讯 / 会议媒体 / 其他`，标注“仅进程粗分类 · 零窗口标题采集”）。

#### Tab 1：`亮度与色温`
- 顶部显示器状态条：显示器名 + `DDC/CI 已连接` 徽章 + 3 个开关：`自动曲线`、`联动色温`、`远眺柔暗`。
- 中间 **24 小时护眼曲线卡片**（`Height="*"` 吃满主要视觉空间）：
  - 标题 `24 小时护眼曲线 · 四季自适应 · 今日日落 HH:MM`（**不要在 UI 文案里写具体城市名**）+ 图例（亮度 / 色温 / 当前时刻）。
  - 每 4 分钟采样绘制双平滑曲线（珊瑚橙亮度 + 暖琥珀色温）+ 柔和底部渐变填充 + 当前时刻虚线与双实心白边圆点。
- 底部 **4 阶段参数表**（`日出 / 日落 / 夜间 / 深夜`）：
  - 列：`阶段` | `节点时刻` | `硬件亮度（点击滑动）` | `色温（点击滑动）` | `色温感观`（实时色温预览条）。
  - 点击或滚轮即可直接在内联弹出滑块中微调；底栏操作按钮：`系统夜间模式`、`恢复推荐曲线`、`保存并立即应用`。

#### Tab 2：`护眼节律`
- 卡片 1（`护眼节律`）：
  - 2×2 滑块网格（均支持拖动与滚轮微调，400ms 防抖自动保存）：
    - `工作间隔`：5–60 分钟（默认 `20 分钟`）
    - `远眺时长`：10–60 秒（默认 `20 秒`）
    - `推迟时长`：1–15 分钟（默认 `5 分钟`）
    - `闲置清零微休`：30–300 秒（默认 `2 分钟`）
  - 下方一行紧凑子卡 **`离屏长休`**：
    - 副标题：`锁屏或休眠满时长自动清零，支持延后或跳过`
    - 右侧三短胶囊 + 开关：`[每 60 分]`（45/50/60/90） `[休 5 分]`（3/5/10） `[离屏 10 分]`（5/10/15/30） `[开关]`（均支持点击与滚轮切换）。
- 卡片 2（`提醒与智能场景`）：
  - `休息结束轻音` + `[试听]` 按钮 + 开关
  - `会议与全屏免打扰` + `[名单 (9) ›]` 按钮 + 开关（点击弹出窗口内实色 Liquid Glass 模态框，支持正在运行的应用选择器、浏览添加、× 移除、恢复默认、Esc/点击遮罩关闭）
  - `后台纯音乐不阻止休息` + `[名单 (18) ›]` 按钮 + 开关（同上模态框）。

#### Tab 3：`通用设置`
- 卡片 1（`外观与启动`）：`外观主题`（`自动 / 日间 / 夜间` 分段开关）+ `开机自动启动` 开关。
- 卡片 2（`版本与更新`）：当前版本号胶囊（如 `v0.0.6`）+ 状态文案 + `[前往 Releases]` + `[检查更新]`（发现新版后变为 `[立即更新]` + 进度条）+ `每日自动检查更新` 开关。
- 卡片 3（`本地数据与隐私`）：本地数据目录路径 + `[打开数据目录]` + `[GitHub 仓库]`。

### 3.3 顶部倒计时胶囊（`ReminderPill`）
- **触发时机**：在工作间隔到达前 **15 秒**（`ReminderLeadSeconds = 15`）从屏幕顶部中央平滑滑入。
- **外观**：高不透明度圆角胶囊，**围绕胶囊外圈一圈连续缩减的倒计时进度描边** + 倒计时数字提示（自动进入全屏，不设“立即”按钮），右侧仅保留两个轻按钮：**`延后 5m`** 与 **`跳过`**。
- **行为**：严格不抢焦点（macOS 用 `NSPanel` + `.nonactivatingPanel` + `.canJoinAllSpaces`），15 秒倒计时归零自动进入全屏远眺遮罩。

### 3.4 全屏远眺遮罩（`BreakOverlay`）
- **视觉**：所有显示器同步覆盖深色磨砂玻璃全屏层，中央大号圆环倒计时 + 简洁远眺提示文案（如“望向 6 米外远处，放松睫状肌”）+ 柔和呼吸光晕 + 底部轻按钮（`提前结束` / `跳过`；长休时显示 5 分钟倒计时）。
- **联动柔暗**：若开启 `远眺柔暗`，进入遮罩时将显示器硬件亮度临时降低 `15%`（最低不低于 10%），结束时自动平滑恢复。
- **结束轻音**：自然倒计时归零完成时，播放一声极轻的合成玻璃铃音（详见第 4.5 节）。

---

## 4. 核心算法与业务逻辑（必须 1:1 复刻，已踩坑总结）

> **强烈建议**：直接把本仓库的 `src/FarSight.Core/` 目录（共约 10 个纯 C# 文件）作为参考真源交给 macOS AI，让它直接把其中的纯算法翻译为 Swift，并**同时把 `tests/FarSight.Core.Tests/Program.cs` 的 19 个单元测试全部翻译过来跑通**！

### 4.1 护眼状态机（`EyeCareEngine.cs`）
- **状态枚举**：`Working`、`Reminding`、`OnBreak`、`PossibleRest`、`DndPaused`、`Snoozed`、`ManuallyPaused`。
- **关键规则（每一条都是实测踩坑后定型的）**：
  1. **绝不做 5 秒微停顿**：读代码、看文档时不动鼠标几十秒非常正常，绝不能 5 秒就切到“休息中”。
  2. **普通键鼠闲置（仅影响微休，绝不清零长休）**：
     - 连续无键鼠操作且非看视频/全屏/会议，达到 `AutoIdleResetSeconds`（默认 `120s`）时，判定为一次自然休息（`AutoRestCompleted`），回滚前面误计的 `idleResetTarget - 1` 秒并清零 `_workSeconds`。
  3. **视频后宽限锚点（`_idleOffsetSeconds`）**：
     - 当 `passiveWatching = isAudioPlaying || isFullscreen || isMeeting` 时，持续把 `_idleOffsetSeconds` 锚定到当前 `idleSeconds`。
     - 有效闲置 = `max(0, idleSeconds - _idleOffsetSeconds)`。这样连续看 15 分钟视频后切集或静音停顿 30 秒，**绝不会瞬间重置**，必须从停播起重新满 120 秒才算离开。
  4. **离屏长休重置（仅休眠/睡眠 + 锁屏/自动息屏）**：
     - 两次 Tick 间隔 `wallGapSeconds >= 30s` 判定为系统休眠/睡眠唤醒，将 `wallGapSeconds` 计入 `_awayOffScreenSeconds`；若 `>= breakTarget` 清零当轮微休，若 `>= LongBreakAwayResetMinutes * 60`（默认 `10 分钟`）清零 `_longBreakWorkSeconds`。
     - 锁屏或显示器息屏期间每秒累加 `_awayOffScreenSeconds`，满 `LongBreakAwayResetMinutes * 60` 清零 `_longBreakWorkSeconds`。
     - **普通键鼠闲置绝不清零 `_longBreakWorkSeconds`**（避免看长文/静音视频误清零，保持长休偏强制）。
  5. **跳过/推迟不破坏连续盯屏统计**：`SkipCycle()` 和 `SnoozeReminder()` 不清零 `_continuousStreakSeconds`，保证“今日最长连盯”真实反映连续用眼时长。

### 4.2 四阶段连续 PCHIP 节律曲线 + NOAA 太阳时（`DisplayScheduleCalculator.cs` & `SolarTimeCalculator.cs`）
- **4 个阶段节点**（默认）：
  - `日出`：`06:30`（四季自适应），`68%` / `6500K`
  - `日落`：`18:00`（四季自适应），`58%` / `5800K`
  - `夜间`：`21:00`，`52%` / `5300K`
  - `深夜`：`23:00`，`45%` / `4800K`
- **曲线插值公式**：
  - **日出前（00:00 → sunrise）**：保持深夜稳态平台。
  - **日出过渡（sunrise → sunrise + 60m）**：平滑余弦 S 曲线（`0.5 * (1 - cos(π * t))`）升至白天。
  - **白天平台（sunrise + 60m → sunset - 60m）**：恒定白天亮度与 **`6500K`**（彻底关闭夜间模式）。
  - **傍晚至深夜（sunset - 60m → lateNight）**：使用 **Fritsch-Carlson 单调三次埃尔米特样条（PCHIP）** 穿过 `(sunset - 60m, day) → (sunset, sunsetVal) → (night, nightVal) → (lateNight, lateVal)`，保证 **$C^1$ 一阶导数连续、零平直台阶、零过冲震荡**。
- **已知坑提醒（今天刚在 Windows 实测发现，macOS 版请直接规避！）**：
  - 定时 5 分钟刷新的防抖阈值（如 `|curK - targetK| < 100K`）**绝不能拦住“目标 `>= 6450K` 且当前夜间模式仍开启”的情况**！否则日出爬升到 `6411K` 后差 `89K` 会被阈值跳过，导致白天一直挂着 2% 强度的夜间模式关不掉。
  - 正确判断：`bool mustDisableNightShift = target.Kelvin >= 6450 && isNightShiftEnabled;` — 只要为 true 必须强制下发关闭。

### 4.3 视频音频与智能场景策略（`AudioSessionPolicy.cs`）
- **默认会议名单（9 个，macOS 对应映射为进程名/BundleID）**：腾讯会议(`TencentMeeting`)、飞书(`Feishu`/`Lark`)、Zoom(`zoom.us`)、Teams(`Microsoft Teams`)、钉钉(`DingTalk`)、OBS(`OBS`) 等。
- **默认纯音乐忽略名单（18 个）**：网易云音乐、QQ音乐、汽水音乐、酷狗、酷我、喜马拉雅、咪咕音乐、Spotify、Apple Music(`Music`)、LX Music、YesPlayMusic、Cider 等。
- **判定逻辑**：
  - 纯音乐应用无论前后台一律**忽略**（听歌离座依然正常判定休息）。
  - 会议应用、专用视频播放器（VLC/IINA/mpv/Bilibili 客户端等）有音频输出即视为**正在看屏**。
  - 浏览器（Safari/Chrome/Edge/Arc/Firefox/ego 等）：**仅当前台应用匹配时**视为看视频（注意 Chromium 多进程架构下音频子进程 PID ≠ 窗口主进程 PID，需按进程名或父进程归属匹配）；后台浏览器放音乐一律忽略。
  - 检测到有效视频音频后保留 **20 秒对白静音桥接**，避免剧情停顿闪断。

### 4.4 本地数据格式（`TelemetryStore.cs`）
- 存放在 `~/Library/Application Support/FarSight/`（含 `settings.json`、`logs/daily-YYYY-MM.json`、`logs/events-YYYY-MM.jsonl`）。
- 仅记录：日期、每小时活跃秒数（24 格）、各类别活跃秒数、最长连续盯屏及起止时间、主动远眺次数、自动休息次数、夜间高亮分钟数、离散事件流（`AppStarted/BreakCompleted/LongBreakCompleted/AutoRestCompleted/LockRestCompleted/DndDeferred` 等）。

### 4.5 休息结束轻音合成（`GentleChimePlayer.cs`）
- 内存直接合成 44.1kHz 16-bit Mono PCM（无需外部音频文件），时长 `0.48s`：
  - 基频 `f1 = 587.33 Hz`（D5），衰减 `exp(-7.5 * t)`
  - 泛音 `f2 = 1174.66 Hz`（D6，权重 `0.18`），衰减 `exp(-15.0 * t)`
  - 柔和起音 `14ms` 余弦淡入，尾部 `40ms` 淡出，总音量 `0.22`（深夜戴耳机也不刺耳）。

---

## 5. Windows → macOS 原生系统能力 1:1 映射表

| 模块 | Windows 版实现 | macOS 原生实现方案 | 关键注意事项 |
| :--- | :--- | :--- | :--- |
| **常驻托盘 + 弹窗** | `NotifyIcon` + `TrayFlyoutWindow` | `NSStatusItem` + `NSPopover`（`.transient`） | 图标支持暗/亮菜单栏自适应 |
| **不抢焦点顶部胶囊** | `WS_EX_NOACTIVATE` + `Topmost` | `NSPanel`（`.nonactivatingPanel`, `.borderless`, `level = .statusBar`, `collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]`） | 绝不能调用 `NSApp.activate`，保证全屏 App 上方也能浮现且不切空间 |
| **全屏远眺遮罩** | 多屏 WPF Window | 遍历 `NSScreen.screens` 为每块屏创建无边框 `NSWindow` + `NSVisualEffectView(.fullScreenUI)` | 覆盖菜单栏与 Dock（`level = .screenSaver`），支持 Esc 提前结束 |
| **内置屏 + 外接屏亮度** | Win32 `dxva2.dll` DDC/CI | **内置屏/Apple 屏**：`DisplayServicesSetBrightness`；**外接屏 Apple Silicon (M1–M4)**：`IOAVService` DDC/CI；**Intel Mac**：`IOI2CInterface` | 可直接参考开源 `MonitorControl` / `m1ddc` 的 `IOAVService` 封装；拖动滑块 80ms 节流 + 后台队列合并最新值 |
| **原生夜间色温** | Win11 CloudStore Night Light | **`CBBlueLightClient`**（`CoreBrightness.framework` 私有 API，f.lux / Lunar 同款） | `setEnabled:` + `setStrength:commit:`（0.0–1.0 对应 6500K–2700K/1200K）；零光标延迟，拖动 45ms 节流 |
| **键鼠闲置时长** | `GetLastInputInfo` | `CGEventSource.secondsSinceLastEventType(.combinedSessionState, eventType: .anyInputEventType)` | 无需任何辅助功能权限即可直接读取 |
| **前台应用与全屏检测** | `GetForegroundWindow` + `GetWindowRect` | `NSWorkspace.shared.frontmostApplication` + `CGWindowListCopyWindowInfo(.optionOnScreenOnly)` | 判断前台窗口 frame 是否覆盖所在 `NSScreen.frame` |
| **锁屏 / 息屏 / 休眠唤醒** | `SessionSwitch` + `GUID_CONSOLE_DISPLAY_STATE` + `PowerModeChanged` | `DistributedNotificationCenter`（`com.apple.screenIsLocked` / `screenIsUnlocked`）+ `NSWorkspace.screensDidSleepNotification` / `screensDidWakeNotification` / `didWakeNotification` | 唤醒后延迟 `2.5s` 重新探测显示器并强制同步亮度、Night Shift 与自动主题 |
| **按进程音频检测** | Windows Core Audio `IAudioSessionManager2` | **macOS 14.2+**：CoreAudio `kAudioHardwarePropertyProcessObjectList` + `kAudioProcessPropertyIsRunningOutput` + `kAudioProcessPropertyBundleID` / `PID` | **零麦克风/录屏权限**，原生精准判断哪个进程正在发声！macOS 13 降级为全局设备运行状态 |
| **开机自启** | 注册表 `HKCU\...\Run` | `SMAppService.mainApp.register()` / `unregister()` | macOS 13+ 官方原生 API |
| **应用内检查更新** | GitHub Releases API + 302 回退 + NTFS 换名 | GitHub Releases API + `/releases/latest` 302 无速率限制回退 + **Sparkle 2** 或 `.zip` 解压原子替换 `.app` | 保留 24h 每日静默检查一次 + 仅亮圆点不弹窗策略 |
| **结束轻音** | 内存 WAV + `SoundPlayer` | 内存 PCM 写入 `AVAudioPCMBuffer` + `AVAudioEngine`（或 `AVAudioPlayer(data:)`） | 完全复刻 587.33Hz + 1174.66Hz 波形 |

---

## 6. 实操交接清单（怎么交给 macOS 上的 AI 还原度最高）

### 第一步：带走这 4 样东西（直接 `git clone https://github.com/lkangle/FarSight.git` 即可全套拿到！）
1. **本规格书**：`docs/MACOS_HANDOFF_SPEC.md`（产品/UI/架构/避坑总纲）
2. **纯算法参考源码**：`src/FarSight.Core/` + `tests/FarSight.Core.Tests/Program.cs`（让 macOS AI 直接 1:1 翻译算法和全部 19 条单测）
3. **高清双主题图标**：`src/FarSight.App/Assets/FarSight.png`、`FarSightLight.png`（同时用于生成 macOS `.icns` AppIcon 和侧边栏双主题热切换）
4. **高保真 UI 交互蓝本**：`index.html`（macOS 上双击用 Safari/Chrome 打开，直接给 AI 截图或读 HTML 里的布局/配色/卡片结构，还原度瞬间拉满）

### 第二步：建议分 4 个里程碑让 macOS AI 推进（不要一口气全写）
1. **Milestone 1（Core + 19 条单元测试）**：建 Swift Package `FarSightCore`，1:1 翻译 `EyeCareEngine`、`DisplayScheduleCalculator`、`SolarTimeCalculator`、`AudioSessionPolicy`、`TelemetryStore`、`VersionComparer`，跑通全部 19 条 XCTest。
2. **Milestone 2（macOS 硬件与系统桥接）**：实现 `CBBlueLightClient`（Night Shift）、内置屏 + `IOAVService` DDC/CI 亮度、`CGEventSource` 闲置 + CoreAudio 进程音频 + 锁屏/息屏/休眠唤醒通知，先写一个 CLI 自检命令在真机上逐项实测通过。
3. **Milestone 3（UI 1:1 还原）**：严格按第 2–3 节的 Token、尺寸（`940×626` 无滚动条）、4 Tab 结构与 `index.html` 蓝本，搭建 MenuBar Popover、Dashboard 4 Tab、顶部不抢焦点倒计时胶囊、多屏全屏遮罩，并逐页截图核对日/夜双主题。
4. **Milestone 4（打包、自启、更新与长时间实测）**：接入 `SMAppService` 开机自启、GitHub Releases 检查更新、代码签名/公证（或本地 Ad-hoc 签名打包 `.dmg`）。

### 第三步：可直接复制给 macOS AI 的开场 Prompt

```text
请先完整阅读仓库中的 `docs/MACOS_HANDOFF_SPEC.md`，以及 `src/FarSight.Core/`、`tests/FarSight.Core.Tests/Program.cs` 和 `index.html`。

我要在当前 macOS 上用 SwiftUI + AppKit 1:1 复刻这款 FarSight 护眼软件（保留全部视觉风格、Apple Liquid Glass 日/夜双主题色板、4 Tab 无滚动条主窗口、顶部不抢焦点倒计时胶囊、全屏远眺遮罩，以及 100% 一致的护眼状态机、4 阶段 PCHIP 色温曲线和智能音频/免打扰逻辑）。

请严格按文档第 6 节的 4 个 Milestone 推进：
1. 先输出你的项目结构设计与 macOS 系统 API 落地方案（特别说明当前这台 Mac 是 Apple Silicon 还是 Intel，以及外接屏 DDC/CI 与 CoreAudio 进程音频检测的实现方式），等我确认后再写代码。
2. Milestone 1 必须把 `FarSight.Core` 的全部核心算法和 19 条单元测试 1:1 翻译为 Swift 并全部跑通。
3. 注意规避文档 4.2 节记录的白天 6500K 阈值边界坑（target >= 6450K 且 Night Shift 开启时必须强制关闭）。
```
