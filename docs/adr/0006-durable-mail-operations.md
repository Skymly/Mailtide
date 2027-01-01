# Durable Message changes, synchronization and SMTP outcomes

Accepted for the local 0.22–0.25 candidate. Extends [store migrations](0004-versioned-store-migrations.md) and [IMAP identity](0005-imap-tls-uidvalidity-sessions.md).

## Context

IMAP UIDs can repeat across Accounts, Mailboxes and UIDVALIDITY epochs. A local database commit, a file write and a remote command have independent failure boundaries. Losing the reply to an SMTP submission or an IMAP move can leave the client uncertain even when the server succeeded. A user can also edit a flag again while the previous request is outstanding.

## Local identity and serialization

- Keep one UI-independent Core. The UI supplies the intended Account, Mailbox and stable Message IDs. It freezes a batch at selection time, intersects it with the current scope at refresh, and only uses explicit retry for retained failed IDs. A filtered selection includes matching Messages only. Check the source again before acting.
- Use a short database gate for the shared EF context, a separate work gate per Account and OS file handles for operations that must exclude another process. The startup handle covers the EF creation check and migrations. SMTP and IMAP have separate per-Account handles. A Message move also excludes edits of its old binding. Never hold a database transaction across an IMAP or SMTP round trip.
- An Account with local Messages, pending flags, Drafts or Outbox items keeps its login identity. Changing its email address, IMAP host or port requires adding an Account. Reauthorization checks the returned identity before replacing a Credential. Credentials stay in OS storage.
- Confirm UIDVALIDITY before a UID operation and verify the target for batch archiving. A recycled UID cannot inherit the previous Message's flags. A targeted permanent deletion requires UIDPLUS. Do not broaden it to an unrestricted EXPUNGE. An unconfirmed move requires reconciliation with both Mailboxes.

## Credentials and confirmed content

A manual edit that changes a server or login together with its password uses a fresh OS-backed handle. The database selects one complete binding. After the transaction, re-read the selected handle before cleaning up. A crash can strand a handle in the OS keyring. Never recover it into plaintext. Removing an Account clears the secret first, so a rolled-back deletion may require another sign-in.

Serialize OAuth exchanges per handle. Use a separate short lock to compare the credential again before rotation, rejection or deletion. A later user authorization or removal wins against a stale response. Finish a successful rotation before surfacing cancellation. Only a rejected refresh grant invalidates the stored secret. OAuth mail sessions require an advertised XOAUTH2 mechanism. Partition pooled sessions by authentication method and never pass an access token to password authentication.

A compose window saves against the version and content it loaded. Queueing compares the confirmed fields and attachment IDs again in the transaction. A concurrent edit or replacement of a file with the same name invalidates the confirmation. Desktop shutdown snapshots the current controls and gives pending edits priority over layout writes within the exit deadline.

## Local flag intent

The displayed value and a PendingFlags row commit together. One row per Message and flag carries Account, Mailbox, UIDVALIDITY, UID, desired value and a fresh generation ID. Pending intent overlays a conflicting snapshot. A successful STORE removes only the generation that was sent. After acknowledgement, the next server snapshot is authoritative. A delete or identity change retires the obsolete binding and its intent.

Automated reads do not await the remote STORE. A foreground worker coalesces Account wakeups and scheduled synchronization also drains pending rows. A temporary connection failure delays automatic retries. An explicit permission refusal remains visible until user action or reconciliation. Manual synchronization can retry immediately. This policy cannot order a simultaneous edit made on a different device after the server accepts STORE.

## Synchronization checkpoints

1. Obtain a Mailbox list, select the folder and validate its epoch. Retain a UID manifest and local headers. Fetch recent UIDs first, in pages of up to 192 summaries. Split body work at 8 MiB of reported size, charge 64 KiB for missing size and admit an oversized Message alone. This is a scheduling budget. MIME expansion and unknown sizes can exceed it.
2. Download only missing bodies. Record candidate blob IDs durably before writing files. Commit the Message, attachment metadata, previews, search keys and both FTS indexes together. A valid committed UID is the restart checkpoint. The UI can read it while another page downloads. Suppress historical arrivals during an interrupted initial import.
3. On epoch change, retire obsolete UID bindings before accepting reused UIDs. Keep old bodies until a complete manifest authorizes cleanup. For a complete empty replacement, remove the old records before updating the epoch. Failed or truncated enumeration cannot authorize removal of unseen Messages. Defer deletion of absent Mailboxes until all returned Mailboxes have completed.
4. Limit cleanup transactions to 1,024 local IDs per page. Check scope in the same transaction as the indexed deletions. A later pass can finish after interruption. The connection uses a 4,096-page WAL auto-checkpoint interval for sync. Journal mode and synchronous durability settings stay unchanged.

The blob journal is an exclusive list of candidate IDs in the Account's own partition. Rollback removes newly allocated files. Confirmed commit retires obsolete files. If commit status is uncertain or a file cannot be removed, the next open consults Message, Draft and Outbox references in one SQLite snapshot. It never sweeps an entire blob directory. Restore a store together with its Account directories, SQLite sidecars and any outstanding journals.

## SMTP boundary

Attachment preparation leaves an item queued. Read and verify all expected bytes outside the database gate. New attachments have a SHA-256 digest. A historical item can bind only to the first complete readable copy because older stores did not record a digest. The transition to Sending compares the state and attempt history in the database before submission.

| Durable state | Recovery |
| --- | --- |
| Queued | A single lease owner may prepare and submit. |
| Failed | Fix a definite rejection or preparation failure, retry explicitly or return to Drafts. |
| Sending without an owner | Recover as Unconfirmed. |
| Unconfirmed | Keep content and history. Require explicit verification or a deliberate resend decision. |
| Accepted | Finish local cleanup only. A cleanup failure never requeues the item. |

SMTP offers no exactly-once delivery guarantee. Acceptance is the server's response to a submission. A process may stop before recording it. Preserve uncertainty in that case, even when a duplicate might be unlikely.

## Consequences

The recovery model trades extra UID queries, WAL activity and temporary old-epoch disk space for earlier visibility, bounded work and restartable imports. The client keeps a local flag intent until confirmation or invalidation. It does not queue offline moves or persist a UI selection across restarts. The [recovery tests](../../tests/Mailtide.Core.Tests/SyncRecoveryTests.cs) exercise commit boundaries. The [benchmark script](../../tests/Measure-Delivery.ps1) compares search, memory use and IMAP traffic against the V9 baseline.
