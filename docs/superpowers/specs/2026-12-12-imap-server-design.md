# IMAP Server Front-End — Design

## Status: Awaiting approval

## 1. Intent

Let the app act as an IMAP server so that real mail apps (Apple Mail, Thunderbird,
phone clients) and any other IMAP-speaking tool can connect to **one authenticated
endpoint** and see every configured mailbox, backed by the existing cache and
enriched with the app's own features (labels, saved searches, duplicate and
analysis views).

The wider aim is to run the app on a server instead of a laptop. The IMAP server
is one of three pieces of that; the other two are separate projects (section 10).

## 2. Goals, non-goals, anti-goals

**Goals**

- A mail app can add the endpoint as an ordinary IMAP account and browse, read,
  search, flag, move, copy, delete and file mail in every configured account.
- New mail shows up without a manual refresh (IDLE).
- App features are visible through IMAP-native concepts: labels as keywords,
  virtual folders for saved searches and built-in views.
- Off by default, fully configurable, TLS only, authenticated with per-device
  app passwords.
- The current architecture holds: the SQLite DB stays a cache, accounts and
  secrets stay in config/accounts store.

**Non-goals (phase 1)**

- Sending mail. SMTP submission is phase 2; in phase 1 a mail app can read and
  organise but not send through this endpoint.
- Multiple end users with separate mailboxes. One owner, many devices.
- CONDSTORE/QRESYNC, NOTIFY, ACLs, quotas, server-side Sieve.
- Custom IMAP commands for MCP tools. No existing client would send them.
- Auth for the MCP HTTP endpoint and server-portable credential encryption
  (separate projects, section 10).

**Anti-goals** — these make it a failure even if it "works"

- A mail app silently losing or hiding mail: a folder that shows only the cached
  window, a move that reports OK but never reaches the real mailbox.
- An unauthenticated or plaintext listener reachable from the network.
- Turning the cache into a mandatory full mirror of all mail.
- Starving the existing sync of upstream connections.

## 3. Constraints found in the code

| Fact | Consequence |
| --- | --- |
| Cache stores parsed `body_text`/`body_html`; `raw_headers` only after a body fetch; no raw MIME, no BODYSTRUCTURE, no INTERNALDATE | Raw messages must be fetched from upstream on demand; structure is computed locally from the raw bytes |
| Cache is a window (`CacheEvictor`, `max_size_mb`, window days) | The folder's message list must come from upstream, not from cached rows alone |
| No UIDVALIDITY tracked anywhere | Must be captured per folder and exposed |
| `messages.uid` is the origin-folder UID; per-folder UID is `message_folders.uid` | The IMAP layer uses only the junction UID for the selected folder |
| Write queue flushes on 2–300 s timers | IMAP-originated writes cannot go through it (section 6.5) |
| Upstream connections are capped per account (`ConnectionThrottle`, default 5); some providers are strict | Client sessions must share pooled upstream connections, never hold one each |
| Some upstream servers return malformed BODYSTRUCTURE (sync already skips it per account) | Never proxy upstream BODYSTRUCTURE |
| Upstream access is abstracted (`IEmailSyncBackend`, `IEmailOperationBackend`), but only the IMAP backend exists today | Upstream access goes through those interfaces, extended additively (sections 6.3, 6.5) |
| One `messages` row per Message-ID per account, with a single `flags` column; the junction's key is `(message_id, folder_id)` | Flags are not per-folder today, and two same-Message-ID copies in one folder cannot both be linked (section 6.3) |
| There is no upstream connection pool: every caller builds its own `ImapConnectionManager`, each holding one throttle slot | The IMAP server needs its own small pool (section 6.6) |
| The write backend has only move, delete-with-expunge and a four-value flag action | The write side needs new operations (section 6.5) |
| Labels are IMAP keywords where supported, otherwise `LocalLabelRepository` | Both are presented as keywords |
| MailKit/MimeKit are client-side only | The IMAP server protocol layer is written here; MimeKit parses MIME |
| Multi-instance: only the leader syncs and runs the queue | Only the leader listens for IMAP |

## 4. Approaches considered

**A. Live proxy.** Translate every client command to upstream in real time, cache
as an accelerator. Highest fidelity and trivial UID handling, but each client
session pins upstream connections (provider limits), nothing works when upstream
is down, and virtual folders have no natural home.

**B. Full local store.** Sync every raw message and serve only from disk. Fast and
offline-capable, but makes the cache a full mirror, reversing the cache-only rule
and multiplying disk use.

**C. Hybrid — chosen.** Folder lists, flags, envelopes and search from the cache;
the authoritative per-folder UID list and any uncached metadata from upstream;
raw messages fetched on first open into a size-capped disk cache; writes go
straight to upstream and are mirrored into the cache. Keeps the architecture and
makes virtual folders easy. Cost: the most protocol code.

**Dropped: Dovecot sidecar** with the app syncing into it. Battle-tested, but
labels and virtual folders would live outside it, and two-way sync creates a
second source of truth.

The owner picked **C**.

## 5. Decisions made by the owner

- Target clients are real mail apps, not just scripts.
- Hybrid approach (C).
- Must be configurable and properly authenticated.
- The app should end up deployable to a server.

Everything else in this document is a proposal by the author and is marked
**(call)** where it is a choice rather than a consequence.

## 6. Design

### 6.1 Shape

A new project `src/AwesomeImapMcp.ImapServer/` hosting a `BackgroundService`
(`ImapServerHost`) registered from `Program.cs` next to the dashboard and HTTP
transport hosts. It listens only when `imap_server.enabled` is true and this
instance is the leader. **`IInstanceCoordinator.IsLeader` is the only gate**
(call): a non-leader never binds the port, and a leader that loses leadership
closes the listener and its sessions. If the bind itself fails, the host retries
with backoff as `HttpMcpTransportHost` does, but winning the port never makes an
instance serve IMAP.

Layers, each testable alone:

1. **Wire** — TLS listener, line/literal reader, response writer, command parser
   (IMAP4rev1 grammar incl. literals, `LITERAL+`, sequence sets, FETCH/SEARCH
   grammars).
2. **Session** — state machine (not-authenticated → authenticated → selected),
   per-session selected-mailbox snapshot, pending untagged updates.
3. **Mailbox view** — abstraction over "a folder as IMAP sees it"; two
   implementations: real folder and virtual folder.
4. **Store adapters** — cache repositories, upstream access via backend
   interfaces, raw-message cache.

### 6.2 Protocol surface (phase 1)

Commands: `CAPABILITY NOOP LOGOUT LOGIN AUTHENTICATE(PLAIN) ID NAMESPACE LIST
LSUB SUBSCRIBE UNSUBSCRIBE STATUS SELECT EXAMINE CREATE DELETE RENAME APPEND
CHECK CLOSE UNSELECT EXPUNGE SEARCH FETCH STORE COPY MOVE UID(…) IDLE ENABLE`.

Advertised capabilities: `IMAP4rev1 AUTH=PLAIN LITERAL+ SASL-IR IDLE NAMESPACE
UIDPLUS MOVE UNSELECT CHILDREN SPECIAL-USE ID ENABLE`. No `STARTTLS` (implicit
TLS only), no `CONDSTORE`.

Unsupported commands return `BAD`; nothing is silently accepted.

### 6.3 Mailbox model and UIDs

**Namespace (call).** One login sees every enabled account as a top-level folder
named after the account, with that account's folders beneath it, delimiter `/`:

```
Work/INBOX
Work/Sent
Personal/INBOX
Views/Unread everywhere
Views/Duplicates
Labels/receipts
```

Logging in as `user+accountname` scopes the session to that one account, whose
folders then appear at the root (`INBOX`, `Sent`, …) — the natural shape for a
mail app that wants one identity per account. In the unified login, the
mandatory root `INBOX` is a read-only virtual folder merging all inboxes (call).

Upstream delimiters are translated to `/`; SPECIAL-USE attributes are taken from
`FolderMapper`.

**Real folders.**

- UIDs are the upstream UIDs for that folder (`message_folders.uid`).
- UIDVALIDITY is the upstream value, captured at sync and stored on the folder
  (new nullable column, new migration). A change upstream clears that folder's
  links, as a real client would.
- On `SELECT`, the view needs the folder's complete ascending UID list to map
  sequence numbers. It is obtained from upstream (`UID SEARCH ALL` or backend
  equivalent), kept in memory per folder, shared across sessions, and refreshed
  on sync events and after writes. If upstream is unreachable, the view falls
  back to cached UIDs and the `SELECT` response carries an `[ALERT]` saying the
  folder is shown from cache only (call).
- Metadata for a UID comes from the cache when the row exists. For UIDs outside
  the cached window it is fetched from upstream in batches and held in a bounded
  in-memory LRU; it is **not** inserted into the cache, so window eviction keeps
  its meaning (call).
- Header fetches (`BODY[HEADER]`, `HEADER.FIELDS`) use `raw_headers` when
  present, else upstream in batches; fetched headers are written back to
  `raw_headers` for cached rows.
- `INTERNALDATE` uses the cached message date (the cache has no separate
  internal date). Accepted inaccuracy (call).
- `RFC822.SIZE` uses cached `size_bytes`; once the raw message is held locally
  the actual byte length is used.
- **Flags are per folder (call).** A new nullable `flags` column on
  `message_folders` holds the flags of that folder's copy. Sync and IMAP writes
  set it; the IMAP layer reads it and falls back to `messages.flags` when it is
  null. `messages.flags` and everything that reads it (MCP tools, dashboard,
  existing queries) are left exactly as they are. No existing behaviour changes.
- **Unlinked copies.** A UID present upstream with no junction row (for example
  a second copy with the same Message-ID in the same folder) is treated like a
  UID outside the cached window: metadata from upstream. It is therefore visible
  over IMAP even though the cache holds one row. The junction key is not changed
  in this project.

**Backend interface additions** (`IEmailSyncBackend`), additive, existing
members untouched:

- list all UIDs of a folder, with its UIDVALIDITY and UIDNEXT
- fetch envelope/flags/size/headers for a UID set
- fetch the raw RFC 822 bytes of one message

Only the IMAP backend exists today, so the exposure rule is simply: an account
is served over IMAP if it is enabled and has an IMAP host. No capability
mechanism is built (call).

**Virtual folders** (read-only for message content; flags can be changed).

- `Labels/<name>` — one per label in the vocabulary.
- `Views/…` — built-ins (all inboxes, unread, flagged, has attachments,
  duplicates) plus saved searches defined in config (section 7).
- Each virtual folder owns a persistent UID map `(virtual_folder, message db id)
  → uid`, monotonically assigned, with its own UIDVALIDITY, stored in a small
  table in the cache DB. Rebuilding the cache bumps UIDVALIDITY.
- `COPY`/`MOVE` out of a virtual folder acts on the underlying message in its
  real folder. `APPEND`/`COPY` into a `Labels/<name>` folder applies that label
  (call). Into any other virtual folder: `NO [CANNOT]`.
- `EXPUNGE` in a virtual folder never deletes mail; it only drops the entry if
  the message no longer matches (call).

### 6.4 Message content

- **Raw cache.** Files under `<data dir>/raw/`, keyed by
  `(folder id, UIDVALIDITY, uid)`, LRU-evicted to
  `imap_server.raw_cache_max_mb`. Keying by folder copy rather than by message
  row is deliberate (call): copies sharing a Message-ID can differ in bytes
  (a sent copy versus the received one), and serving the wrong bytes is worse
  than storing a message twice. Entries go when the folder link goes. This is a
  cache: deleting the directory loses nothing.
- `BODY[]`, `BODY[n]`, `BODY[n.MIME]`, `BODY[TEXT]`, partials (`<o.n>`), and
  `BODYSTRUCTURE` are all served from the raw file via MimeKit. First access
  fetches it from upstream; concurrent requests for the same message share one
  fetch.
- A `FETCH` of `BODYSTRUCTURE` across many messages (some clients do this on
  folder open) fetches raw messages in bounded batches. Computed BODYSTRUCTURE
  strings are persisted per folder copy, beside the raw cache key, so this cost
  is paid once (call).
- `\Seen` is set on non-PEEK body fetches, as the RFC requires.

### 6.5 Writes

All IMAP-originated writes are **executed against upstream synchronously, then
mirrored into the cache**, and the tagged `OK` is sent only after upstream
confirms (call — this replaces the "apply locally, then queue" idea from the
approach discussion, because the queue's 2–300 s flush lets a sync revert a flag
before it is sent, and cannot return the new UIDs that `UIDPLUS` promises).

**Write-backend additions.** `IEmailOperationBackend` gains new members; the
existing `MoveAsync`, `DeleteAsync` and `SetFlagsAsync` signatures and their
callers (MCP tools, queue executors) are not touched (call). New operations,
implemented for the IMAP backend:

- add/remove/replace an arbitrary set of system flags and keywords
- copy, and move, returning the destination UIDs when upstream reports them
- append raw bytes with flags and date, returning the new UID when reported
- expunge all `\Deleted`, or a UID set (`UID EXPUNGE`)
- create, delete, rename folder

This is the bulk of delivery step 4.

- `STORE` → the new flag operation; per-folder cache flags updated; other sessions on the
  folder get an untagged `FETCH`. Keywords on accounts without keyword support
  go to `LocalLabelRepository`. Keywords outside the label vocabulary are passed
  through to upstream untouched and never added to the vocabulary (call).
- `COPY`/`MOVE` → backend; `COPYUID` returned when upstream supplies it; cache
  links updated per folder (source link removed on move, destination linked).
- `EXPUNGE`/`UID EXPUNGE`/`CLOSE` → upstream expunge of `\Deleted` messages.
  Deletion is permanent upstream exactly as with any IMAP client; nothing is
  added or softened.
- `APPEND` → upstream append; `APPENDUID` returned when available.
- `CREATE`/`DELETE`/`RENAME` → upstream, then folder sync. Not allowed on the
  account-level folders or virtual folders.
- Upstream failure → tagged `NO` with the reason. No queueing, no retry: mail
  apps have their own offline queues, and a false `OK` is the anti-goal.
- The existing MCP tools and their queue are unchanged.

### 6.6 Upstream connections

Sessions never own upstream connections. No pool exists today, so the IMAP
server gets its own small per-account pool of `ImapConnectionManager` instances
(call):

- `upstream_connections_max` is a **ceiling** on the IMAP server's connections
  per account (default 2), not a reservation. Sync, the queue and the MCP tools
  are unchanged.
- Each pooled connection takes a slot from the existing `ConnectionThrottle`, so
  the account's overall cap still holds. The effective ceiling is the smaller of
  the configured value and the account cap minus two, but never below one.
- Connections open on demand and close after a short idle period.
- A command that cannot get a connection waits up to a timeout, then gets
  tagged `NO [UNAVAILABLE]`. It never blocks indefinitely and never reports
  success.
- Reads answerable from the cache and raw cache need no connection at all.

### 6.7 Change notification and IDLE

- The view subscribes to sync events (`SyncCompleteEvent` and friends). The
  event bus currently lives in the Dashboard project; it needs to be reachable
  from the new project (move the interface to Core — builder's call how).
- On each event the folder's UID list is diffed and sessions that have it
  selected receive `EXISTS`, `EXPUNGE`, `FETCH FLAGS` at the next permitted
  point (during `IDLE`, or after a command per RFC rules about `EXPUNGE`).
- Selecting a folder over IMAP asks `SyncManager` to treat it as "hot": synced
  promptly now and polled at a short interval while any session has it selected
  (call). Real push latency therefore equals upstream IDLE for configured
  `idle_folders`, and the hot-poll interval for the rest.
- `IDLE` sends a keepalive `* OK Still here` every few minutes.

### 6.8 Search

`SEARCH`/`UID SEARCH` criteria are evaluated against the cache where the cache
can answer (flags, keywords, dates, size, from/to/cc/subject, UID and sequence
sets, `TEXT`/`BODY` via FTS for messages whose body is cached). When the folder
is not fully cached, or `BODY`/`TEXT` is asked of messages without cached
bodies, the query is sent to upstream and the UID result returned (call). In
virtual folders, search runs on the cache only.

### 6.9 Authentication and transport

- **Implicit TLS only**, default port 993. Certificate from PEM files in config
  (`cert_path`, `key_path`), reloaded when the files change so ACME renewals
  need no restart. If no certificate is configured, the listener binds to
  loopback only with a generated self-signed certificate and logs that it is in
  local-test mode; it refuses a non-loopback bind without a real certificate
  (call).
- Binding follows the existing `ListenAddress` rules via its own
  `imap_server.bind_address` (default loopback).
- **Credentials.** One username (`imap_server.username`) and any number of
  **app passwords**, each named for a device, generated by the app (random,
  ≥ 128 bits, shown once), stored only as hashes in their own file beside the
  accounts store, individually revocable, with last-used time and address
  recorded. Managed from the dashboard and by a CLI flag for headless setups.
  No way to set a weak password by hand (call).
- Optional per-password restriction to one account and/or read-only (call).
- **Abuse limits.** Per-address failed-login backoff and temporary lockout, a
  constant delay on every failed login, pre-auth command and line-length
  limits, idle timeouts (short before login, 30 min after), a cap on concurrent
  sessions overall and per address.
- Logins, failures and lockouts go to the existing log store. Message content
  and credentials are never logged; protocol logging, if enabled, redacts
  `LOGIN`/`AUTHENTICATE` arguments and literals.

### 6.10 Dashboard

A small "IMAP server" settings section: enabled state, address/port,
certificate status, app-password list (create, revoke, last used), active
sessions, and the client settings to paste into a mail app. REST endpoints
follow the existing camelCase and `{ error }` conventions.

## 7. Configuration

```json
"imap_server": {
  "enabled": false,
  "port": 993,
  "bind_address": "localhost",
  "cert_path": null,
  "key_path": null,
  "username": "mail",
  "unified_login": true,
  "raw_cache_max_mb": 1024,
  "upstream_connections_max": 2,
  "hot_poll_interval": 60,
  "max_sessions": 32,
  "virtual_folders": {
    "labels": true,
    "builtin_views": true,
    "saved_searches": [
      { "name": "Invoices this year", "query": "invoice", "from_date": "2026-01-01" }
    ]
  }
}
```

Saved searches use the same filter fields as `SearchFilter`. `config.example.json`,
README and SECURITY.md are updated.

## 8. Testing

- Unit tests per layer: parser (incl. literals and malformed input), sequence
  sets, FETCH/SEARCH evaluation, BODYSTRUCTURE generation against known MIME
  samples, UID maps, auth and lockout.
- Session tests driving the server over an in-memory stream with a fake
  backend.
- Integration tests using **MailKit as the client** against the running server
  with the Dovecot container in `docker-compose.yml` as upstream: select, fetch,
  flag, move, append, expunge, idle.
- Fuzz-style tests on the pre-auth parser (it is the network-exposed surface).
- A manual acceptance pass with Apple Mail and Thunderbird before the feature
  is called done; findings recorded in the PR.
- Test data is invented; no real addresses or mail.

## 9. Delivery order

Each step is a mergeable PR behind `enabled: false`.

1. Wire layer, session skeleton, TLS, app passwords, `LOGIN`/`CAPABILITY`/`LIST`.
2. Read path for real folders: `SELECT`, `FETCH` (metadata, headers), `SEARCH`,
   UIDVALIDITY capture, backend additions.
3. Raw cache, body sections, BODYSTRUCTURE.
4. Writes: `STORE`, `COPY`, `MOVE`, `EXPUNGE`, `APPEND`, folder management.
5. IDLE and change notification, hot folders.
6. Virtual folders and labels-as-folders.
7. Dashboard section, docs, mail-app acceptance pass.

## 10. Related projects, not part of this one

1. **Auth on the MCP HTTP endpoint** (bearer token). Today it is unauthenticated
   and loopback-only; a server deployment needs this regardless of IMAP.
2. **Server-portable secrets.** `CredentialEncryptor.FromMachineId()` ties stored
   credentials to the machine; a server needs a passphrase/env-key path and a
   migration. OAuth account setup also assumes a local browser redirect, and ACP
   analysis providers assume locally logged-in CLIs.
3. **SMTP submission** (phase 2 of this feature) so mail apps can send.

Suggested order: 1 → this project → 2 → 3.

## 11. Left to the builder

- Internal class layout within the layers of 6.1.
- Where the event-bus interface moves.
- Persistence format for app passwords and virtual UID maps.
- In-memory LRU sizes, batch sizes, exact timeouts and lockout numbers.
- Whether the wire layer uses `System.IO.Pipelines` or streams.
