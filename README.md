<div align="center">

# 时迹 · UsageTracker

**Windows 本地使用时长记录工具 —— 自动记录 · 智能空闲判定 · 时间脉络可视化**

[![Release](https://img.shields.io/github/v/release/Junmst/UsageTracker)](https://github.com/Junmst/UsageTracker/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-blue)](https://github.com/Junmst/UsageTracker/releases/latest)
[![Runtime](https://img.shields.io/badge/.NET-8%20self--contained-8A2BE2)](https://github.com/Junmst/UsageTracker/releases/latest)
[![License: 非商用](https://img.shields.io/badge/license-Non--Commercial-orange)](#-许可证)

### [⬇️ 点击下载已发布版（解压即用）](https://github.com/Junmst/UsageTracker/releases/download/v4.1.0/UT-v4.1.0-win-x64.zip)

> 当前版本：**v4.2.0009**（`debug` 分支，未发布开发版），含尚未合入 `master` 的改动与 Demo 入口；已发布版本 **v4.1.0** 见 `master` 分支。

<img src="docs/screenshots/overview.png" width="100%" alt="总览页 —— 每日使用节奏与应用排行"/>

*总览 · 深色模式 · 每日使用节奏与应用排行*

</div>

---

## ✨ 特性一览

- **自动记录** —— 后台采样前台窗口，精确到进程名与窗口标题，SQLite 本地持久化
- **智能空闲判定** —— 看视频、听音乐、阅读等无键鼠输入场景不误判：音频会话检测 + 前台视频播放识别 + 多进程映射（如腾讯视频 QQLive 及其子进程）
- **真实标题识别** —— 基于 UI Automation 读取浏览器标签页、本地 PDF 等真实标题，而不是只记一个"学习"
- **时间分布图** —— Canvas 高性能时间轴：滚轮缩放、拖动、惯性滑动，按天分行的使用脉络一览无余
- **三级分类体系** —— 大类 / 父类 / 子类 + 关键词规则 + 手动指定，自动归类每一段使用会话
- **桌面小窗** —— 呼吸灯实时呈现记录 / 空闲 / 看视频状态；吸顶吸附屏幕顶缘、拖动自动吸边、单击进入手动空闲
- **全局快捷键** —— 自定义组合键，一键手动进入 / 退出空闲
- **空闲判定自定义** —— 1–1440 分钟自由设置，本地持久化保存
- **深浅色主题** —— 深色 / 浅色 / 跟随系统；内置取色板（色相 / 明度 / 饱和度）与 34 色强调色预设，主题色自由可调；卡片与小窗背景透明度可调
- **数据完全本地** —— 无需联网注册；支持使用数据 / 分类配置 / 完整备份的导入导出，导入前预览与冲突统计

## 🆕 v4.1.0 已发布特性

- **分类修改支持"当日 / 全历史"两种生效模式** —— 当日模式只作用于当日及以后，历史记录保持不变；全历史模式重写全部历史；重命名 / 删除分类自动同步维护时间线
- **小窗背景透明度可调** —— 0–100% 自由调节，设置页拖动即时预览并持久化；0% 时背景、边框、阴影全部消失，仅文字与状态灯可见，整块区域仍可交互
- **并行活动管理增强** —— 并行白名单进程支持重命名；音乐等并行时长整段累计，会话中途停止不再丢失；明细页并行信息展示更清晰
- **关键词匹配优先最长命中** —— 同一标题命中多个关键词时按最长者归类（如"计算机专项知识"优先于"计算机"）
- **数位板书写识别** —— 部分笔驱动不更新系统空闲计时，现补充指针移动检测，数位板书写不再被误判空闲

## 🚧 debug 分支当前改动（未发布）

工作区与 `debug` 分支在 v4.1.0 之上的增量：

- **九个看板入口** —— 侧栏 WORKSPACE 组为总览、使用明细、时长分布、进程统计、分类统计、AI分析、任务管理；TOOLS 组为分类管理、设置
- **AI 分析与任务管理 Demo** —— 新增「AI分析」「任务管理」页面及独立样式，展示示例统计与 Super Productivity 任务状态；目前为 Demo 数据，外部任务桥接尚未接通。完整规划见 `docs/任务清单与AI接入改造方案.md`，AI 定位为使用数据分析师，不决定任务进度或完成状态
- **媒体播放检测增强** —— 新增 `CoreAudioInterfaceIds`、`ForegroundVideoPlaybackDetector` 及对应回归测试，调整 `GlobalMediaPlaybackMonitor`、`UsageTrackerService`、`UsageTrackerRepository`、`ClassificationResolver`，改进音频会话与前台视频播放识别，减少看视频 / 听音乐被误判空闲
- **时间分布与前端交互调整** —— 拆分 `lib/timeDistribution.ts`，重做 `TimeDistribution` 渲染；设置页支持精确分段 / 同进程合并 / 连续区间合并三种模式，选择持久化到本地；调整总览、明细、统计、设置页、主题系统与后端只读查询
- **浏览器深色模式适配** —— 透明窗口背景仅保留给桌面 WebView2 壳以透出壁纸；普通浏览器使用实色底色，避免深色模式下出现白底浅字
- **窄窗口侧栏折叠修复** —— 窗口宽度 ≤ 920px 时导航栏仍可正常收起 / 展开（此前媒体查询会锁死展开态）
- **设计文档** —— `docs/` 下补充系统总体设计说明书、详细设计说明书与任务接入改造方案

## 🖼️ 界面预览

以下截图取自 `debug` 分支当前深色主题界面（1440 × 900，截图配色 `#E5EFFF`、卡片透明度 82%、分布图连续区间合并；主题色与合并模式均可在设置页自由调整）：

| 使用明细 | 时长分布 |
| --- | --- |
| <img src="docs/screenshots/sessions.png" width="100%" alt="使用明细"/> | <img src="docs/screenshots/distribution.png" width="100%" alt="时长分布"/> |
| **进程统计** | **分类统计** |
| <img src="docs/screenshots/process.png" width="100%" alt="进程统计"/> | <img src="docs/screenshots/categories.png" width="100%" alt="分类统计"/> |
| **AI分析（Demo）** | **任务管理（Demo）** |
| <img src="docs/screenshots/ai-analysis.png" width="100%" alt="AI分析"/> | <img src="docs/screenshots/task-center.png" width="100%" alt="任务管理"/> |
| **设置** | |
| <img src="docs/screenshots/settings.png" width="100%" alt="设置"/> | |

## 📦 下载即用

1. 从 [**Releases**](https://github.com/Junmst/UsageTracker/releases/latest) 下载 `UT-v*-win-x64.zip`
2. 完整解压到任意目录（不要只复制单个 exe）
3. 双击 **`时迹Web.exe`** —— 自动启动同目录 `时迹.exe` 开始后台记录
4. 从系统托盘菜单、桌面小窗或全局快捷键打开网页看板

> 💡 无需安装 .NET 运行时，压缩包已包含全部依赖。Windows 10/11 x64。
> 数据保存在本地 `%LocalAppData%\时迹`，卸载只需删除目录。

## 🏗️ 架构

```text
┌────────────────────────────────┐       Named Pipe        ┌────────────────────────────┐
│  时迹Web.exe                    │ ◄─────────────────────► │  时迹.exe                   │
│  · 托盘 + 桌面小窗              │                         │  · 前台窗口采样             │
│  · WebView2 网页看板            │   web: 命令 / 查询       │  · UIA 真实标题读取         │
│  · ASP.NET Core Minimal API    │   native: 会话数据       │  · 空闲 / 音频 / 视频检测    │
│  · React + TypeScript + Vite   │                         │  · SQLite (WAL) 持久化      │
└────────────────────────────────┘                         └────────────────────────────┘
```

| 目录 | 说明 |
| --- | --- |
| `UsageTrackerNative/` | 无窗口后台记录代理（前台采样、UIA 标题、空闲/媒体检测、SQLite） |
| `UsageTrackerWeb/web/` | React + TypeScript + Vite 前端 |
| `UsageTrackerWeb/backend/` | ASP.NET Core Minimal API、托盘 / 小窗 / WebView2 壳，内置构建好的 `wwwroot` |
| `docs/` | 界面截图、系统设计与改造方案文档 |
| `UsageTrackerNative/tests/` | 核心逻辑回归测试（日界线、跨日裁剪、表达式匹配、分类优先级、媒体检测） |

Web 与 Native 通过 Named Pipe 通信；Web 端以只读方式访问 SQLite（WAL 模式），读写分离互不阻塞。

## 🛠️ 从源码构建

环境要求：Windows 10/11 x64、.NET 8 SDK、Node.js 18+。

```powershell
# 1. 前端
cd UsageTrackerWeb/web
npm ci
npm run build

# 2. Web 后端（托盘 + 看板 + API）
cd ..\backend
dotnet publish -c Release -r win-x64 --self-contained true -o ..\..\publish

# 3. Native 后台记录代理（与 Web 输出到同一目录）
cd ..\..\UsageTrackerNative\src\UsageTrackerNative
dotnet publish -c Release -r win-x64 --self-contained true -o ..\..\..\publish
```

> `UsageTrackerWeb/backend/UsageTrackerWeb.csproj` 默认在 `dotnet build/publish` 前自动执行前端构建；离线或只验证后端时可加 `-p:SkipFrontendBuild=true`。
> 发布顺序必须先 Web 后端、后 Native：时迹Web 只会启动同目录的 `时迹.exe`，缺少该文件时看板无法读写数据。

## 🧪 自动化测试

```powershell
cd UsageTrackerNative\tests\UsageTrackerNative.Tests
dotnet test -c Release
```

覆盖 4:00 日界线、跨日时长裁剪、搜索表达式匹配、直属子类规则和手动分类优先级；`debug` 分支新增核心音频接口 ID 与前台视频播放检测测试。

## 📄 许可证

版权所有 © 2026 白泽 <jun396@qq.com>。本项目仅供个人学习、研究、非商用使用，允许复制、修改、分发，但禁止用于任何盈利、付费、商业服务场景；如需商用，请联系作者获取书面授权。详见 [LICENSE](LICENSE)。
