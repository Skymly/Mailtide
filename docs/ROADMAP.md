# ROADMAP

MailTide product ladder (`0.N`). Architecture minors at `0.5` / `0.10` / `0.15` / `0.20`.

## 进行中

0.22–0.25 已在本地实现并通过 Windows 和 Linux 托管回归，进入发布评估。发行版本保持不变。详见[持久化操作决策](adr/0006-durable-mail-operations.md)和[性能对照脚本](../tests/Measure-Delivery.ps1)。

| 里程碑 | 本地验收结果 | 发布评估关注点 |
| --- | --- | --- |
| 0.22 | V2 和异常 V9 可迁移至 V14，附件异常阻止提交，结果不明保留核对入口。Windows、Linux 和 Android x86_64 平板已启动 | ARM64 实机新装与覆盖安装、16 KiB 内核、正式签名及裁剪警告 |
| 0.23 | 断网阅读和标记可跨进程恢复。万封邮件中 5,000 命中的 BrowseShell 中位 137 ms，累计分配 24.41 MiB | 真实 OAuth 登录、跨设备冲突和 Core 独立查询波动 |
| 0.24 | 100 会话的筛选范围、待同步、部分失败、重试、取消和恢复单选均已验证 | 批量操作限单个 Mailbox，归档须在线且目标有效 |
| 0.25 | 五万封按批提交，首封可读 518 ms，中断重开复用 384 个正文。换代后内容摘要一致 | 高延迟下的额外命令、换代清理时间、超大单封和迁移空间 |

## 排期

_(empty until the next PlanRoadmap)_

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