# debug 分支 · 变更与方向

> 未发布开发版 · 当前 **v4.2.0015**（基于 `master` v4.1.0）
>
> 本文只记录 **debug 相对 master 的改动、优化与后续方向**。基础功能、下载安装、架构与构建说明见 [`master` 分支 README](https://gitee.com/junmst/usage-tracker/blob/master/README.md)。

---

## 相对 master 的改动

### Web 看板

| 模块 | 改动 |
| --- | --- |
| 导航 | 侧栏扩展为 9 个入口：WORKSPACE（总览、使用明细、时长分布、进程统计、分类统计、AI分析、任务管理）+ TOOLS（分类管理、设置）；窄窗口 ≤920px 下仍可正常折叠 / 展开 |
| AI分析 / 任务管理 | 新增两个独立页面及样式，当前为 **Demo 数据**，展示示例统计与任务状态；外部任务桥接与真实 AI 分析尚未接通 |
| 时长分布 | 拆分 `lib/timeDistribution.ts`，重做 `TimeDistribution` Canvas 渲染；设置页支持**精确分段 / 同进程合并 / 连续区间合并**三种合并模式，选择持久化在本地 |
| 主题与外观 | 取色板（色相 / 明度 / 饱和度）与 34 色预设保持可调；普通浏览器深色模式改用实色底，仅 WebView2 桌面壳保留透明窗口背景，修复白底浅字 |
| 数据与查询 | 调整总览、明细、统计、设置页与后端只读查询接口 |

### 原生检测

- 新增 `CoreAudioInterfaceIds`、`ForegroundVideoPlaybackDetector` 及对应回归测试
- 调整 `GlobalMediaPlaybackMonitor`、`UsageTrackerService`、`UsageTrackerRepository`、`ClassificationResolver`
- 改进音频会话与前台视频播放识别，减少看视频 / 听音乐被误判空闲

### 文档

- `docs/时迹系统总体设计说明书.md`
- `docs/时迹系统详细设计说明书.md`
- `docs/任务清单与AI接入改造方案.md`

## 优化点

- **渲染性能**：时长分布 Canvas 分帧构建行缓存、按可见行绘制，滚轮缩放与惯性拖动保持流畅
- **合并策略**：三种区间合并算法在 `lib/timeDistribution.ts` 中纯函数化并有回归测试覆盖
- **主题兼容性**：按宿主区分 WebView2 与普通浏览器，桌面小窗透明效果不变，浏览器预览不再出现白底浅字
- **窄窗口可用性**：移除 `@media (max-width: 920px)` 对侧栏折叠态的强制覆盖，收起后宽度回到 52px
- **检测准确性**：音频会话识别 + 前台视频播放检测双路径，补充核心音频接口 ID 与视频检测单元测试

## 界面预览

截图取自当前 debug 深色界面（1440 × 900，截图配色 `#E5EFFF`、卡片透明度 82%、分布图连续区间合并）。主题色与合并模式均可在设置页自由调整，并非固定值。

| 使用明细 | 时长分布 |
| --- | --- |
| <img src="docs/screenshots/sessions.png" width="100%" alt="使用明细"/> | <img src="docs/screenshots/distribution.png" width="100%" alt="时长分布"/> |
| **进程统计** | **分类统计** |
| <img src="docs/screenshots/process.png" width="100%" alt="进程统计"/> | <img src="docs/screenshots/categories.png" width="100%" alt="分类统计"/> |
| **AI分析（Demo）** | **任务管理（Demo）** |
| <img src="docs/screenshots/ai-analysis.png" width="100%" alt="AI分析"/> | <img src="docs/screenshots/task-center.png" width="100%" alt="任务管理"/> |
| **设置（含取色板）** | |
| <img src="docs/screenshots/settings.png" width="100%" alt="设置"/> | |

## 后续方向

任务规划入口归外部软件，**时迹不自建第二套任务规划或模型对话能力**。详细方案见 [`docs/任务清单与AI接入改造方案.md`](docs/任务清单与AI接入改造方案.md)。

1. **接口与工具验证**：验证 Super Productivity Local REST API（本机 `127.0.0.1:3876`，Bearer Token 由用户开启），明确 SP AI Assistant / AI Command 在 SP 内完成规划、时迹读取任务的边界
2. **任务桥接基础**：实现本地连接配置、连通性测试与同步范围选择；设置页增加「与时迹联动启动 Super Productivity」开关与幂等启动
3. **自动匹配与进度**：按进程 / 窗口标题 / 分类 / 关键词将使用会话关联到 SP 任务，事件驱动计时器启停；达到预估时长时标记完成并发送桌面提示，本地记录超时量与目标阈值状态，处理日界线口径差异与同步冲突
4. **AI 分析落地**：以独立「使用数据分析师」入口读取时迹统计与 SP 任务状态，输出任务完成分析、时间利用率、带证据的建议；保持与任务桥接页分离

> 以上为规划，不代表已实现。当前 debug 中的「AI分析」「任务管理」仍为 Demo。
