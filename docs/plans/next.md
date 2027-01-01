# Mailtide 历史评估与后续目标

2026-12-12 · [主线 3ff929a](https://github.com/Skymly/Mailtide/commit/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845) · 历史规划草案

下文描述该基线当时的行为。后续结果见[首轮验收记录](0.22-0.25.md)和[路线图](../ROADMAP.md)。

**建议先解决三项发布阻塞问题。** 主线已实现多账户收发、离线阅读、会话浏览、撰写和本地搜索。但从上个发行版升级后会读不出账户，发件箱可能漏发附件，Android 调试包在模拟器上启动即退出。下一阶段优先保证升级后能打开、能读取、能完整发送。

## 能力与交付状态

| 范围 | 已有能力 | 下一步判断 |
| --- | --- | --- |
| 账户与宿主 | Google、Microsoft 个人账户、QQ、手动 IMAP/SMTP。Core 通过宿主访问系统凭据存储 | 保持 Core 与 UI 分离。真实授权、刷新、重新授权、移除账户后清理凭据需要在目标平台验收 |
| 收取与存储 | 前台定时同步和 IMAP IDLE、多账户并发、UIDVALIDITY 校验、SQLite V9、持久化预览和全文索引 | 旧数据升级优先。大邮箱还需测首次收取和中断恢复 |
| 阅读与发送 | 三栏会话、统一收件箱、HTML 阅读、草稿、附件、按账户划分的 Outbox、快捷键 | 优先验证发件内容与发送状态，再补离线标记和批量处理 |
| 平台 | Windows、Linux、Android 共享 Avalonia 界面。Android 沿用桌面或平板宽度 | 本轮保持 [v1 平台范围](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/README.zh-CN.md)，手机窄屏单独评估 |

最新 [GitHub Release v0.2.0](https://github.com/Skymly/Mailtide/releases/tag/v0.2.0) 发布于 2026-09-02，含 Windows 安装包、Linux AppImage 和 Android APK。主线此后新增 64 个提交，包含 [0.21 三栏界面](0.21.md) 和 V9 存储优化。产品里程碑与发行标签分别管理。

截至评估时，开放 PR 为 0。唯一开放的 [议题 #208](https://github.com/Skymly/Mailtide/issues/208) 记录交互决策，正文显示没有阻塞交接的待决问题。建议对照 0.21 验收结果收尾，后续开发任务另行跟踪。

## 0.22 · 升级、发件完整性与 Android 启动

### 1. 旧安装能保留数据并正常进入收件箱

**复现**　用 v0.2.0 标签下的 Core 建立 V2 库，写入一个账户、两封邮件、收件附件、带附件的草稿和待发邮件。主线首次打开后版本号已为 9，连续两次调用 `ListAccountsAsync` 都报 `no such column: a.Signature`。仅在测试副本补齐该列后，账户、正文预览、纯文本和 HTML 搜索、附件、草稿与待发队列恢复可读，模拟 SMTP 收到的附件字节正确。没有证据表明原数据已丢失。

**原因**　[StoreMigrator](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.Core/Store/StoreMigrator.cs) 只在 V1 步骤添加 `Accounts.Signature`。已有 V2 库跳过该步骤。[启动流程](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.UI/MailShellView.axaml.cs) 会立即加载账户。[现有测试](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/tests/Mailtide.Core.Tests/StoreMigratorTests.cs) 验证无版本号旧库和模拟 V8 库，仍需覆盖真实发行版结构。

- [ ] 第一项开发任务是固定最小 V2 数据样本，并复现已经写入版本 9 但仍缺列的状态。样本只含合成数据。
- [ ] 按 [ADR-0004](../adr/0004-versioned-store-migrations.md) 追加幂等的前向迁移，建议用 V10。修复已升级的异常库，保留已有签名。禁止以重建数据库或清空本地数据恢复。
- [ ] 新安装、发行版 V2、正常 V9、缺列 V9 均连续打开两次，核对账户、邮件、草稿、队列、附件字节与搜索结果。注入迁移中断后再次打开可恢复，失败步骤不得提前推进版本号。

### 2. 发件箱保证附件完整并显示发送结果

[发件路径](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.Core/MailtideApp.cs) 先落库 `Sending`，再读取附件。文件不存在时直接跳过，读取失败时外层异常处理只处理 `Queued`。当前 [状态定义](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.Core/Outbox/OutboxItemInfo.cs) 无法区分提交前中断和提交后结果未知。

| 模拟 SMTP 场景 | 实测 | 应达到的结果 |
| --- | --- | --- |
| 正常发送一份附件 | 提交 1 次，含 1 份附件，队列清空 | 维持现状，成功后清理附件文件 |
| 入队后移走文件 | 提交 1 次，含 0 份附件，队列清空 | 提交 0 次，保留邮件和附件引用，提示恢复文件或返回编辑 |
| 附件被独占锁定 | 提交 0 次，解除锁定、重开并再次发送后仍为 `Sending`，手动重试被拒绝 | 明确提示附件读取失败，解除锁定后允许重试，最终只提交 1 次 |

- [ ] SMTP 提交前确认所有附件完整可读。单封邮件的附件失败不影响同账户后续可发送邮件。缺失、独占、取消、部分可读均有回归测试。
- [ ] 将确定尚未提交、提交结果不明、服务器已确认接收后本地清理失败分开处理。重启后不盲目重发结果不明的邮件，界面提供核对和明确处置入口。
- [ ] 验证进程中断、重复点击和前台同步并发。记录尝试信息，避免在错误提示和日志中暴露凭据或邮件内容。

### 3. Android 安装后能创建或打开本地库

**运行结果**　在独立的 Android API 34 x86_64 平板模拟器上安装主线 Debug APK，使用默认调试签名并内嵌程序集。两次启动都在 `Microsoft.Data.Sqlite.SqliteConnection` 初始化时退出，加载 `libe_sqlite3.so` 报缺少 `libc.so.6`。

**产物核对**　主线 APK 的 x86_64 与 ARM64 库分别与 `SQLitePCLRaw.lib.e_sqlite3 2.1.12` 中的 Linux 对应文件哈希相同。上个发行版 APK 的 SHA-256 与 GitHub 记录一致，其中 ARM64 库也与 Linux ARM64 文件相同，动态依赖包括 `libc.so.6` 和 `ld-linux-aarch64.so.1`。发行版只做了静态核对，ARM64 启动结果仍待实测。

[Core 项目](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.Core/Mailtide.Core.csproj) 引入通用原生包，[Android 宿主](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.Android/Mailtide.Android.csproj) 还经 EF Core 间接引入 Android 包。构建出现 XA4301 重复库、XA0141 页面大小和 NU1903 依赖告警。Android 包 2.1.11 位于 [GitHub 公告 GHSA-2m69-gcr7-jv3q](https://github.com/advisories/GHSA-2m69-gcr7-jv3q) 列出的受影响范围内。依赖告警与本次加载失败需分别处理。

- [ ] 为每个目标平台选择匹配的 SQLite 原生资产，核实最终 APK 中各 ABI 的实际来源、依赖、页对齐与 SQLite 版本，消除上述告警。保留全文搜索和子串索引能力。
- [ ] 在 [CI](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/.github/workflows/ci.yml) 增加 x86_64 模拟器安装与冷启动，检查零账户页、建库、重开、搜索和 Android Keystore 存取与删除。只检查启动命令的返回码会漏过本次崩溃。
- [ ] 用 ARM64 Release 候选包做真机新装和覆盖安装，记录启动、收件箱、附件与前后台切换结果。Windows 验证安装包，Linux 验证 AppImage 和可用的 Secret Service。

**发布判断**　以上三项可独立实现。先固定 V2 升级回归，同时处理 Android 打包。发件箱按“提交前失败”和“提交后结果不明”拆开验收。三项均通过后再评估三端发行。对 OAuth 和手动账户做受控收发、重新授权、断网重开和移除账户验证，记录实际通过的平台和服务商。

## 0.23 · 离线标记与会话搜索

### 离线读过的消息重连后仍是已读

在模拟 IMAP 断网时打开已缓存的未读邮件，正文可读，本地变为已读，账户状态为 Error。恢复网络后执行同步，账户回到 Idle，同一封邮件却恢复为未读。[标记逻辑](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.Core/MailtideApp.MessageImap.cs) 先写本地，远端失败后只记录账户错误。下次 [同步](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.Core/Sync/RemoteSnapshotSync.cs) 以服务端快照覆盖本地标记。已实测已读，未读和星标共用这条路径，需要分别验证。

- [ ] 由 Core 持久化未完成的已读、未读和星标操作，与本地修改一起提交。按账户、Mailbox、UIDVALIDITY、UID 和标记种类合并重复操作，界面区分待同步和失败。
- [ ] 覆盖断网后修改、重启、重连、连续反向操作、另一客户端改动。建议先验证一种冲突处理方式，以本地最后一次尚未同步的标记为准，收到远端确认后再清除待办记录。
- [ ] UIDVALIDITY 变化、邮件已删除或账户被移除时，旧操作不得作用于新邮件。移动和永久删除另行设计。

### 大量命中时，搜索结果仍能快速显示

[BrowseShell](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.UI/BrowseShell.cs) 按命中范围重取会话，并在每个命中会话中用全部命中邮件重建预览字典。把字典构造移出循环后，重复分配显著减少。下表为本机 Release 对照，实验只改临时副本。

| 邮件数 / 未读数 | 主线 Core 查询 | 主线 BrowseShell 搜索 | 临时副本 BrowseShell 搜索 | 主线 → 临时副本累计托管分配 |
| --- | ---: | ---: | ---: | ---: |
| 1,000 / 500 | 6 ms | 64 ms | 27 ms | 59 → 2.8 MiB |
| 5,000 / 2,500 | 20 ms | 908 ms | 112 ms | 1,403 → 14 MiB |
| 10,000 / 5,000 | 24 ms | 4,146 ms | 175 ms | 5,709 → 28 MiB |

使用一个账户、一个收件箱、每封独立成会话、半数未读，在统一收件箱搜索 `is:unread`。每组两轮，每轮预热一次、测量三次，取六次中位数。BrowseShell 包含 Core 查询及会话组装，不含 Avalonia 绘制。累计分配量按进程计，不代表峰值内存。实验仅断言命中数，仍需验证真实会话内容和顺序。

- [ ] 将预览映射改为每次搜索构造一次，确保跨账户、同一会话多次命中、命中非最新邮件时，结果顺序、预览与打开对象保持正确。快速更改查询时旧结果不能覆盖新结果。
- [ ] 建议以同机同数据下 BrowseShell 搜索中位数 ≤ 500 ms、累计分配 ≤ 64 MiB 为目标。单独记录实际界面从输入到可操作首屏的耗时。在固定基准机上评估时间，普通 CI 以功能和分配规模回归为主。
- [ ] 搜索优化可在 0.22 的平台验证期间单独推进，无须等待离线操作设计完成。

## 0.24 · 单个 Mailbox 内的批量处理

建议先支持多选会话、标为已读或未读、加星和归档。限制为同一账户的一个 Mailbox，操作前显示选中会话数和受影响邮件数。沿用 [0.21](0.21.md) 的菜单与快捷键约定。

- [ ] 复用 0.23 的标记同步机制。归档先限定在线操作，明确缺少归档目标时的处理方式。
- [ ] 用 100 个会话验证范围和失败处理。部分失败需保留失败项，重试不得重复处理成功项。切换账户、Mailbox 或查询后不保留旧选择。
- [ ] 暂缓跨账户批量移动、永久删除、手机窄屏、定时发送和稍后提醒。

## 0.25 · 大邮箱同步能中断并恢复

[IMAP 适配器](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.Core/Imap/MailKitImapClient.cs) 仍请求整个 Mailbox 的摘要，对缺失 UID 逐封读取 MIME。[快照同步](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/src/Mailtide.Core/Sync/RemoteSnapshotSync.cs) 汇总多个 Mailbox 后才持久化。V9 已减少已知邮件正文读取，首次收取的网络与内存开销仍需实测。

- [ ] 先以 1 万和 5 万封合成邮件建立首次同步、无变化同步、少量新增、网络中断四组基线。记录首屏可读时间、网络字节、峰值内存与重连请求数。
- [ ] 再按 Mailbox 和批次保存进度，允许取消与续传。未完整取得远端清单时不得将尚未拉取的本地邮件当作已删除。
- [ ] 用同一数据集验证中断恢复后无重复、无遗漏、附件可读、全文搜索与邮件表一致。未变化邮件不重复拉取正文，UIDVALIDITY 改变时旧进度失效。

## 验证范围

评估使用 Windows x64 和 .NET SDK 10.0.303。主线 [CI #268](https://github.com/Skymly/Mailtide/actions/runs/47088912633) 的 Ubuntu 测试和 Android 编译均通过。

| 检查 | 结果 |
| --- | --- |
| `.\build.ps1 Test` | Core 277、Desktop 288、Android 托管 15、Build 16 项通过。合计 596 通过、4 跳过、0 失败。跳过项为 Linux 凭据存储 3 项和 Android Keystore 运行条件 1 项 |
| `.\build.ps1 CompileAndroid` | 编译通过。运行时启动失败见 0.22 |
| [仓库大库基准](https://github.com/Skymly/Mailtide/blob/3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845/tests/Mailtide.Core.Tests/LargeStoreBenchmark.cs) | 单独设置 `MAILTIDE_SCALE_REPORT` 运行 Release，三账户共一万封邮件，去掉首轮后取三次中位数。V8 升级打开 684 ms、统一收件箱会话 88 ms、未读查询 45 ms |
| 补充实验 | 仅使用合成数据库、模拟收发和独立模拟器。未连接真实邮箱，未操作个人数据。Linux 桌面、ARM64 真机和主线正式签名包尚未做本轮运行验收 |

本文是规划与验证记录。产品代码、数据库版本和发布标签保持不变。
