# ROADMAP

MailTide product ladder (`0.N`). Architecture minors at `0.5` / `0.10` / `0.15` / `0.20`.

## 当前候选

多账户与离线恢复工作进入评审，数据库版本为 V18。覆盖范围和剩余外验见[多账户日用计划](plans/daily-driver/README.md)及[验证清单](plans/daily-driver/VALIDATION.md)。平台凭据、真实收发与裁剪兼容性仍需独立验收。

首次同步及 UIDVALIDITY 换代保持静默。只对已初始化的同一代中新到的未读邮件，在事务提交后尽力通知。重启不补报，提交后、回调前退出可能漏掉通知。此行为复用已有同步游标。

## 历史里程碑

[2026-12-12 评估与规划](plans/next.md)记录了旧基线。[0.22–0.25 本地验收记录](plans/0.22-0.25.md)及下表对应 V14 候选。历史数字仅用于复核当时的结果。另见[持久化操作决策](adr/0006-durable-mail-operations.md)和[性能对照脚本](../tests/Measure-Delivery.ps1)。

| 里程碑 | 本地验收结果 | 发布评估关注点 |
| --- | --- | --- |
| 0.22 | V2 和异常 V9 可迁移至 V14，附件异常阻止提交，结果不明保留核对入口。Windows、Linux 和 Android x86_64 平板已启动 | ARM64 实机新装与覆盖安装、16 KiB 内核、正式签名及裁剪警告 |
| 0.23 | 断网阅读和标记可跨进程恢复。万封邮件中 5,000 命中的 BrowseShell 中位 137 ms，累计分配 24.41 MiB | 真实 OAuth 登录、跨设备冲突和 Core 独立查询波动 |
| 0.24 | 100 会话的筛选范围、待同步、部分失败、重试、取消和恢复单选均已验证 | 批量操作限单个 Mailbox，归档须在线且目标有效 |
| 0.25 | 五万封按批提交，首封可读 518 ms，中断重开复用 384 个正文。换代后内容摘要一致 | 高延迟下的额外命令、换代清理时间、超大单封和迁移空间 |

## 已完成

- 0.21 Compact Fluent 3-pane daily shell (nav | Thread list | reading/compose), Outlook shortcuts, conversation pane — [plan](plans/0.21.md)
- 0.20 IMAP UIDVALIDITY, forced TLS, session reuse, versioned store migrations, FTS search, internal Core modules, reading/compose main surface — [plan](plans/0.20.md)
- 0.10 Message move, Move-to-Trash, and Restore-from-Trash share one Core relocate ritual — [plan](plans/0.10.md) (#203)
- 0.9 The Person can move a selected Mailbox reply thread's Messages into another Mailbox on the same Account — [plan](plans/0.9.md) (#197)
- 0.8 The Person can browse Unified Inbox Messages grouped by reply thread — [plan](plans/0.8.md) (#191)
- 0.7 The Person can browse a Mailbox's Messages grouped by reply thread — [plan](plans/0.7.md) (#185)
- 0.6 The Person can delete a Mailbox on an Account — [plan](plans/0.6.md) (#179)
- 0.5 Mailbox create and rename share one Core lifecycle ritual — [plan](plans/0.5.md) (#173)
- 0.4 The Person can rename a Mailbox on an Account — [plan](plans/0.4.md) (#167)
- 0.3 The Person can create a Mailbox on an Account — [plan](plans/0.3.md) (#161)
- 0.2 The Person can move a selected Message into another Mailbox on the same Account — [plan](plans/0.2.md) (#155)
- 0.1 GitHub Releases [v0.1.0](https://github.com/Skymly/Mailtide/releases/tag/v0.1.0) / [v0.1.1](https://github.com/Skymly/Mailtide/releases/tag/v0.1.1) — Accounts, sync, read, compose, send, search, Message actions