# Mailtide

**English** | [简体中文](README.zh-CN.md) | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md)

A personal, multi-account, offline-first email client for **Windows**, **Linux**, and **Android**.

Built with **.NET 10** and **Avalonia 12** (Fluent theme). Core mail logic stays UI-agnostic; thin Desktop and Android hosts provide lifecycle, secure storage, and OAuth system-browser flows.

[![CI](https://github.com/Skymly/Mailtide/actions/workflows/ci.yml/badge.svg)](https://github.com/Skymly/Mailtide/actions/workflows/ci.yml)
[![GitHub Release](https://img.shields.io/github/v/release/Skymly/Mailtide?label=Release)](https://github.com/Skymly/Mailtide/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

## Who it is for

People who keep several personal mail Accounts on one device and need mail to stay readable when the network drops. Mailtide is a local client (IMAP/SMTP), not a webmail wrapper and not an enterprise / Entra work-account product.

**v1 platforms:** Windows · Linux (Ubuntu 24.04 x64 baseline) · Android  
v1 Android uses the shared desktop/tablet-width shell. Phone / narrow-width folding is out of scope.  
**Not in v1:** macOS · iOS · Microsoft Store / Play Store / Flatpak / deb as distribution channels

## Status

Active development — the compact Fluent 3-pane daily shell (Outlook-style nav | Thread list | reading/compose) runs on top of the local IMAP/SMTP, SQLite store, and search engine.

Download prebuilt packages from [GitHub Releases](https://github.com/Skymly/Mailtide/releases) or build from source below. Local `dotnet run` needs OAuth env vars for Google/Microsoft accounts unless a Release pack baked the public client IDs.

## Capabilities

| Area | What ships |
|------|------------|
| Accounts | Google (OAuth), Microsoft consumer / Outlook.com (OAuth), QQ Mail (preset + auth code), manual IMAP/SMTP + password / app password |
| Offline | Install-wide EF Core + SQLite store; attachment blobs on disk; read synced Messages without network |
| Sync | In-process sync engine; per-Account parallel sync; drafts → Outbox → SMTP |
| UI | Compact Fluent 3-pane daily shell (left Account/Mailbox tree, Thread list, reading/compose), shared by Desktop and Android at desktop/tablet width. Unified Inbox, per-Mailbox Threads, conversation reading, inline compose with Drafts, Outbox, HTML view, move/reply, Mailbox management, and Ctrl+ shortcuts. |
| Search | Local full-text and operator search within the current nav scope (status, attachment, header fields, dates, sizes, Mailbox roles, and `-` negation). |
| Security | Credentials only via OS-backed secure storage (Windows DPAPI, Linux libsecret, Android Keystore) — no plaintext fallback |
| Updates | Desktop checks GitHub Releases; Android updates by installing a newer APK from Releases |

<details>
<summary>Supported local search operators</summary>

- **Flags:** `is:unread`, `is:read`, `is:flagged`, `is:starred`, `is:failed`, `has:attachment` (`has:attach`, `has:attachments`)
- **Fields:** `from:`, `to:`, `cc:`, `bcc:`, `subject:`, `filename:` / `file:`, `in:` / `label:`, `rfc822msgid:` / `msgid:` (`from:me`, `to:me`, `cc:me`, `bcc:me` match the Account address)
- **Dates & sizes:** `after:`, `before:`, `on:`, `older_than:`, `newer_than:`, `larger:` / `size:`, `smaller:`
- **Mailbox scopes:** `is:` and `in:` accept role names (`inbox`, `sent`, `draft` / `drafts`, `trash` / `bin` / `deleted`, `junk` / `spam`, `archive`) plus `in:anywhere` / `in:all` / `in:any`
- **Negation:** prefix any operator with `-` (plus plain full-text terms)

</details>

Domain vocabulary (Account, Person, Message, Mailbox, Unified Inbox, Outbox, Credential) is defined in [`CONTEXT.md`](CONTEXT.md).

## Reading, selecting and recovering mail

- Open a cached Message while offline. Read, unread and star changes survive a restart. Sync after reconnecting. If the server rejects a flag, check mailbox permissions or sign in again before retrying. A first sync shows recent mail in batches. Reopen Mailtide and sync to resume after an interruption.
- In one Mailbox choose **Select** and tap rows, or use Ctrl-click, Shift-click and Ctrl+A. Check the Thread and Message counts. Without a filter the action covers the selected conversations in this Mailbox. With a search such as `is:unread` it covers only matching Messages. Selecting leaves the reading pane alone. **Done** or Esc returns to single selection.
- **Archive** requires an online Account with a valid Archive destination. Retry only the failures offered by the app. If a move is unconfirmed, sync and check both Mailboxes first.
- If a draft changes in another window, keep a copy of any unsaved text, reopen the draft and check the recipients, body and attachments before sending. If a connection drops during sign-in, retry when online. Sign in again if the Account requests it.
- In Outbox, restore a missing or damaged attachment before retrying, or choose **Edit in Drafts** and replace it. For an unconfirmed submission, check with your provider or recipient. Choose **I verified receipt…** only after confirmation. **Send again…** may deliver a duplicate. Accepted submissions only need local cleanup.
- Keep the data directory intact if opening an old store fails. Check free space and permissions, close other windows, then reopen. To use a different email address or IMAP server with an existing mail cache, add a new Account. See the [design notes on mail recovery](docs/adr/0006-durable-mail-operations.md).

## Repository layout

```
├── src/
│   ├── Mailtide.Core/       # Store, sync, IMAP/SMTP, Auth orchestration (no UI)
│   ├── Mailtide.UI/         # Shared Avalonia UI (presentation + intents)
│   ├── Mailtide.Desktop/    # Windows / Linux host
│   └── Mailtide.Android/    # Android host
├── tests/                   # MSTest + Microsoft.Testing.Platform
├── build/                   # NUKE build project
├── packaging/               # Windows Inno Setup · Linux AppImage scaffolding
├── docs/adr/                # Architecture decision records
└── Mailtide.slnx
```

See [ADR-0001](docs/adr/0001-core-thin-hosts.md) (Core + thin hosts), [ADR-0002](docs/adr/0002-ef-core-sqlite-store.md) (SQLite store), [ADR-0003](docs/adr/0003-secure-storage-apis.md) (secure storage).

## Prerequisites

- **.NET SDK** matching [`global.json`](global.json) (currently `10.0.302`, `rollForward: latestFeature`)
- **Android workload** only when building the Android host (`CompileAndroid` / `PublishAndroidApk`):

  ```bash
  dotnet workload install android
  ```

  Default `Restore` / `Compile` / `Test` and Desktop publish do not restore the Android host. If `CompileAndroid` then fails with `NETSDK1147` (`wasm-tools`), run `dotnet workload restore` so workloads match the SDK selected by `rollForward`.

- **Linux display** requires X11 or XWayland, GTK 3 and WebKitGTK 4.1 for HTML mail.
- **Linux Desktop credentials:** a working Freedesktop Secret Service (libsecret) for Credential storage
- **Optional — OAuth Account types:** public OAuth client IDs (see [OAuth setup](#oauth-setup) below). QQ Mail and manual IMAP/SMTP do not need these.

## Clone, build, test

```bash
git clone https://github.com/Skymly/Mailtide.git
cd Mailtide
```

Nuke entrypoints (preferred; same path CI uses):

```bash
# Linux / bash
./build.sh Test

# Windows
.\build.ps1 Test
# or: build.cmd Test
```
Useful targets:

| Target | Purpose |
|--------|---------|
| `Restore` / `Compile` / `Test` | Restore, build, and run managed test projects. Does not restore or build the Android host. Default target is `Test`. |
| `CompileAndroid` | Restore and build the Android host (requires the Android workload) |
| `PublishDesktopWindows` / `PackWindowsInstaller` | Windows trimmed self-contained publish + Inno Setup installer (Windows only) |
| `PublishDesktopLinux` / `PackAppImage` | Linux trimmed self-contained publish + AppImage (Linux only) |
| `PublishAndroidApk` | Sideload APK under `artifacts/release/` |
| `Pack` / `Release` | Aggregate release artifacts / upload via `gh` |

Pass version for packaging, e.g. `./build.sh PackAppImage --Version 0.1.0`.

You can also open `Mailtide.slnx` in your IDE, or restore/build individual projects with `dotnet`.

## Run (Desktop)

```bash
# Optional OAuth (Google / Microsoft consumer Accounts)
export MAILTIDE_GOOGLE_OAUTH_CLIENT_ID="your-google-client-id.apps.googleusercontent.com"
export MAILTIDE_MICROSOFT_OAUTH_CLIENT_ID="your-microsoft-public-client-id"

dotnet run --project src/Mailtide.Desktop
```

On Windows PowerShell:

```powershell
$env:MAILTIDE_GOOGLE_OAUTH_CLIENT_ID = "your-google-client-id.apps.googleusercontent.com"
$env:MAILTIDE_MICROSOFT_OAUTH_CLIENT_ID = "your-microsoft-public-client-id"
dotnet run --project src/Mailtide.Desktop
```

App data lives under the OS local application-data folder, subdirectory `Mailtide`.

## Run / deploy (Android)

```bash
# Bake public OAuth client IDs into the APK process environment at build time
dotnet publish src/Mailtide.Android/Mailtide.Android.csproj \
  -c Release -f net10.0-android \
  -p:MAILTIDE_GOOGLE_OAUTH_CLIENT_ID=your-google-client-id.apps.googleusercontent.com \
  -p:MAILTIDE_MICROSOFT_OAUTH_CLIENT_ID=your-microsoft-public-client-id
```

Or use Nuke: `./build.sh PublishAndroidApk --Version 0.1.0`  
Release signing uses `ANDROID_KEYSTORE_PATH`, `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS`, and `ANDROID_KEY_PASSWORD` when set; otherwise publish uses default/debug signing for sideload.

## OAuth setup

Desktop and Android read **public** OAuth client IDs from the environment (no client secret in the app):

| Variable | Used for |
|----------|----------|
| `MAILTIDE_GOOGLE_OAUTH_CLIENT_ID` | Google / Gmail OAuth |
| `MAILTIDE_MICROSOFT_OAUTH_CLIENT_ID` | Microsoft consumer (Outlook.com / Hotmail / Live) — not Entra work/school |
| `MAILTIDE_GITHUB_TOKEN` | Desktop-only: optional PAT for authenticated GitHub Releases API checks (raises rate limits). Never commit this token. Android has no in-app updater. |

Register a public / native client with a loopback (Desktop) or custom-scheme / intent (Android) redirect that matches the Host OAuth client. Without these variables, Google and Microsoft Account add flows fail at authorize time; QQ Mail and manual IMAP/SMTP still work.

## Distribution

Install from [GitHub Releases](https://github.com/Skymly/Mailtide/releases):

- Windows: `Mailtide-*-win-x64-setup.exe` (Inno Setup)
- Linux: `Mailtide-*-linux-x64.AppImage`
- Android: `Mailtide-*-android.apk`

Tag pushes / the Release workflow drive packaging (see [`.github/workflows/release.yml`](.github/workflows/release.yml)).

## Docs for contributors & agents

| Doc | Role |
|-----|------|
| [`CONTEXT.md`](CONTEXT.md) | Product one-liner + domain glossary |
| [`docs/adr/`](docs/adr/) | Architecture decisions |
| [`AGENTS.md`](AGENTS.md) | Agent entry: issues, triage labels, domain docs |
| [`docs/agents/`](docs/agents/) | Issue tracker, triage vocabulary, domain-doc layout |

Issues live in GitHub Issues. Prefer the glossary terms from `CONTEXT.md` in tickets and PRs.
