# Offline IMAP performance priorities

The first workload to optimize is opening an already-cached Inbox and bringing
it up to date. A client should be able to display mail before connecting, and
neither displaying nor refreshing the Inbox should require visiting Archive.
These priorities come from the current code paths, not measured timings.

## Replay and checkpoint design

For every journal operation, enqueue, reopen, replay and crash recovery should
cost work proportional to the affected rows, journal dependencies and requested
page, not the number of unrelated messages in the account. A folder-wide
operation can touch the whole affected folder or subtree; it should not scan
other folders. Keep indexes on journal order, local keys and dependencies so
that replaying successive entries does not repeatedly rewrite the remaining queue.

The acceptance workload is a fixed batch of offline moves and copies with flags
interleaved, including flagging a moved local key before its destination UID
exists. Compare the same batch against 500 and 500,000 cached Inbox messages,
with seed time excluded. Check that the mapped UID and dependent operations
become durable together. The single-move measurements below do not establish
this property for general journals.

`TestInterleavedFilingAsync` moves one message, flags its local result, copies
a second message and moves a third, then closes and reopens before replay.
The scripted server requires the flag STORE to use the first destination UID.
With 500 cached Inbox messages, enqueue / reopen and read / replay took
161 / 9 / 133 ms. With 500,000, the same four operations took
28,083 / 2,308 / 21,485 ms and allocated 4,550 / 941 / 11,276 MiB,
respectively (one local Release run per size; database seeding excluded).
This was the baseline: the dependent flag edit left the single-copy path at
enqueue. The general projection and replay results below supersede it.

| Inbox rows | Workload | Enqueue | Reopen and read | Replay | Replay allocations |
|---:|---|---:|---:|---:|---:|
| 500 | 4 operations | 127 ms | 13 ms | 86 ms | 0.3 MiB |
| 500,000 | 4 operations | 117 ms | 19 ms | 73 ms | 0.3 MiB |
| 500 | 50 messages | 344 ms | 17 ms | 623 ms | 34.7 MiB |
| 500,000 | 50 messages | 405 ms | 18 ms | 581 ms | 34.1 MiB |

The 50-message workload performs 25 moves, 25 copies and 25 flag edits on
move results. Every unrelated Inbox payload is intentionally unreadable: zero
such payloads were deserialized in either run. This does not count index
probes or repeated reads within the edited set. These are individual local
scripted runs, not live-server timings or a claim that work is linear in
journal length. Deep offsets and persisted anchors can walk index entries.
Full snapshots, initial index construction and mailbox reconciliation are
separate from these journal measurements.

The same 50-message workload also runs through `RunAsync`: discovery, a
reverse-index first page, checkpoint verification in both folders, and replay.
One variant expunges Inbox UID 1 on the server while offline, shifting every
source sequence number. The page must show refreshed subjects and pending
moves before replay, and the moved messages' flags must survive another reopen
with their destination UIDs. Unrelated Inbox payloads remain unreadable.

| Inbox rows | Server change | First refreshed page | Through replay to poll wait |
|---:|---|---:|---:|
| 500 | None | 261 ms | 1,311 ms |
| 500 | Expunge | 34 ms | 1,350 ms |
| 500,000 | None | 578 ms | 1,541 ms |
| 500,000 | Expunge | 450 ms | 1,398 ms |

These are individual local Release runs with a scripted authenticated client,
excluding cache setup and login. The expunge requires a membership comparison;
avoiding unrelated payload reads does not eliminate index work.

### Journal-length baseline

With the Inbox fixed at 500,000 rows, compare `BenchmarkInterleavedFiling50`
and `BenchmarkInterleavedFiling500`. Both move half the messages, flag every
move result and copy the rest. Reopen reads the same 50-row destination page.
Replay is explicit, not worker reconnect. One local Release comparison:

| Messages / entries | Enqueue (ms / MiB allocated) | Reopen and read (ms / MiB) | Replay (ms / MiB) |
|---|---:|---:|---:|
| 50 / 75 | 1,079 / 16.1 | 61 / 0.4 | 916 / 34.1 |
| 500 / 750 | 5,397 / 1,451.3 | 35 / 3.6 | 9,258 / 3,149.1 |

These are cumulative managed allocations, not peak memory. A tenfold batch
increase caused roughly 90x the enqueue allocations and 92x the replay
allocations. Timing is noisier and should not be used to infer complexity.
In a separate 750-entry run, allocation counters inside `ChangeJournal`
attributed 1,819 MiB of replay to `SaveJournalScope`, 978 MiB to
`SetJournalView`, and 333 MiB to copying the baseline. Saving serializes
both scoped row sets to compute their differences; projecting clones and
reapplies the remaining journal. Both repeat for each head transition.
The first optimization target is to persist just the changed rows and
operation bindings without weakening the in-flight and completion transactions.

After recording changed message and folder rows at completion instead of
serializing the whole scope twice, the same comparison gave:

| Messages / entries | Enqueue (ms / MiB allocated) | Reopen and read (ms / MiB) | Replay (ms / MiB) |
|---|---:|---:|---:|
| 50 / 75 | 515 / 12.2 | 25 / 0.4 | 482 / 16.4 |
| 500 / 750 | 7,152 / 1,094.6 | 19 / 3.6 | 7,157 / 1,388.3 |

This removes 56% of the larger replay's cumulative allocations. It does
not make journal processing linear: the in-memory scope is still cloned,
the remaining intents projected, and the FIFO compared on each transition.

With incremental projection of message dependencies, the same 75-entry run
used 2.1 MiB to enqueue and 5.0 MiB to replay (396 / 667 ms). The 750-entry
run used 45.1 / 100.3 MiB (1,856 / 3,562 ms). Reopening the 50-row page
took 26 / 29 ms respectively. Independent message payloads are no longer
cloned or reprojected on each transition. Finding dependencies, merging FIFO
order, and comparing journal entries still walk the queue. Mailbox operations
and blocked projections retain the full journal-scope reconciliation path.

- Follow [Thunderbird's lightweight selection before playback](https://github.com/mozilla/releases-comm-central/blob/master/mailnews/imap/src/nsImapOfflineSync.cpp#L733-L794):
  separate verifying the target mailbox generation from reconciling its messages.
  Keep MailKit's durable intent, original `UNCHANGEDSINCE`, and explicit conflict
  or uncertain outcome; a generation change must not silently discard an edit.
- Follow [Trojita's checkpoint consistency checks](https://github.com/KDE/trojita/blob/master/src/Imap/Tasks/ObtainSynchronizedMailboxTask.cpp#L264-L322):
  test the shortcut against contradictory observations, not guessed server quirks.
  Complete checkpoints now persist `UIDNEXT` when available. If it changes
  while `HIGHESTMODSEQ` stays constant, reconcile even when the count is equal.
  Missing historical evidence is not a contradiction.

## 1. Refresh one known folder

Use `RefreshFolderAsync(client, folderKey, cancellationToken)` to refresh one
known folder with QRESYNC, CONDSTORE, or the fallback logic. The worker uses
this path after a watched-folder notification. INBOX is the default; call
`account.SetWatchedFolder(folderKey)` to follow the current view without
reconnecting, or pass `null` to return to INBOX. On connection and at the poll deadline,
it still refreshes the account to discover new, renamed, and removed folders.
A local journal wake-up alone does not trigger discovery.

Use an IMAP replay test with a cached Inbox and Archive: following an Inbox
notification, no command should list all folders or select Archive. Verify
that Archive's checkpoint is unchanged. If the Inbox identity cannot be
verified, reconcile it rather than binding pending edits to a replacement
mailbox. Never advance the checkpoint on a canceled or failed refresh.

### Fetch the first screen before the rest of the folder

Call `RefreshFirstPageAsync` for a known folder, display its return value,
then call `RefreshFolderAsync` for the remainder. Sort criteria are applied in
list order before taking the page. Without server sorting, the client supports
any combination of sent date, arrival date, and size in either direction. Fetch missing
summaries for that page in a bounded UID batch and make them visible before
fetching the remaining pages. Use cached sort keys when sufficient, or `UID
SORT` when the server supports the requested ordering. On a cold cache without
`SORT`, an exact first page may require fetching sort keys across the folder;
fetch only the fields needed to establish that order first. Do not assume the
highest UID has the newest sent date. Publishing a page must not mark the
whole folder synchronized.

For last-added order, use `OrderBy.ReverseIndex`. The first screen needs only
one sequence-range `FETCH` after opening the folder, even on a cold cache.
UID gaps do not affect page size, and an empty folder needs no `FETCH`.

The worker checks for a new watched folder after each first page and between
background FETCH requests of at most 200 UIDs. It finishes an in-flight batch
before switching and serves the latest selection first. Interrupted summaries
stay in memory; on returning to that mailbox, the worker verifies UIDVALIDITY
and reconciles membership and flags before committing the folder checkpoint.
The batch size is independent of the UI page size. Tune it by measuring both
switch-to-first-page latency and total synchronization time on a slow connection.

Later, let the client replace the first-page hint with the message keys
currently visible after scrolling. Prefer keys over row numbers: arrivals,
expunges and local edits can shift the rows. Finish the current batch, then
prefer the latest viewport over obsolete hints; reuse completed work and
continue filling the rest of the folder in the background.

Measure time to the first usable page, not just total refresh time. A replay
test should sort by sent date with dates deliberately out of UID order and
show the correct first page before the remaining summaries are fetched.

## 2. Make cached reads and edits proportional to their scope

`GetSummaries(folderKey)` now reads a folder-indexed optimistic view built at
load and commit time. Only the selected folder's summaries are materialized;
`GetSnapshot()` still returns a detached account-wide view. Single-message
flag edits now look up the projected membership by key and update just that
summary after the SQLite journal row is durable. Copying the journal list
still costs time proportional to pending edits, not cached messages. Other
edits still rebuild the index and compare serialized rows across the account.

The collection flag overloads queue a selection in one local transaction and
publish one revision. Replay groups compatible entries into one `STORE` per
command chunk while retaining per-message `MODIFIED` results.

Measure opening a fixed-size Inbox and marking one message read, first with
an empty Archive and then with 100,000 unrelated cached messages. Record
elapsed time and allocations for each operation separately from account
startup. The goal is for the unrelated messages not to affect either operation.
Publish folder-level change sets so clients need not reread a folder to update
one row.

### Cached Inbox startup baseline

Windows, .NET 8 Release reader, offline, one synthetic SQLite Inbox. Each
message had a UID, flags, size, mod-sequence, internal date, and an envelope
with sender and subject; no MIME bodies or journal entries. Each sample ran
in a fresh process with output redirected (18 displayed rows). Times below
are independent medians in milliseconds of three runs after one warm-up per
size; they measure application startup, not cold disk or process launch.

| Messages | Open account | Check journal | Read folders | Load/sort index | Draw | First 50 navigable |
|---:|---:|---:|---:|---:|---:|---:|
| 1,000 | 98 | 34 | 16 | 15 | 13 | 178 |
| 10,000 | 193 | 180 | 143 | 71 | 12 | 601 |
| 100,000 | 759 | 569 | 355 | 522 | 13 | 2,233 |

In the baseline both the journal check and the folder list called
`GetSnapshot()`, cloning the entire account even though neither needed any
message rows. After switching to `HasJournalEntries` and `GetFolders()`, the
median journal check and folder-list times were 0 ms and 1 ms respectively
at all three sizes. The first 50 were navigable in 161, 345, and 1,570 ms.
At 100,000 messages, account opening (911 ms) and loading/sorting the index
(611 ms) now dominate; paging would target the latter, not the former.

With the bounded `GetSummaries` overload, the reader loaded its first 50
summaries in 9, 8, and 8 ms respectively. The corresponding startup medians
were 133, 239, and 847 ms. At 100,000 messages, opening the account still
took 821 ms, including construction of the ordered folder index.

Larger synthetic Inboxes with the same metadata workload, measured after
paging was implemented:

| Cached messages | Open account | Load first page | First 50 navigable | Peak working set |
|---:|---:|---:|---:|---:|
| 300,000 | 2,755 ms | 14 ms | 2,814 ms | 442 MiB |
| 500,000 | 4,733 ms | 11 ms | 4,771 ms | 702 MiB |

Memory is the Windows peak resident working set of the reader process through
its first screen, not just managed heap usage. These figures are medians of
three fresh processes after one warm-up per size, without downloading bodies.
The page remains inexpensive, but account opening still reads every metadata
row and constructs an in-memory index before the page can be shown.

With `deferMessageLoad: true` and an empty journal, the reader instead reads
folder membership in SQLite mailbox order and deserializes just the page:

| Cached messages | First 50 navigable | Peak working set | First screen including one-time index build |
|---:|---:|---:|---:|
| 300,000 | 226 ms | 42.7 MiB | 7.0 s |
| 500,000 | 260 ms | 42.5 MiB | 19.4 s |

The last column is a single run upgrading a populated unindexed cache. New
caches maintain the index as messages arrive. These numbers cover offline
browsing, not full synchronization; the first operation requiring full state
still loads it. Mixed journals and operations requiring recovery load eagerly.

## Later increments

### First offline flag edit

In one .NET 8 Release run with a clean deferred Inbox of 500,000 synthetic
messages, marking one visible message read took **1,542 ms**. The timer covered
only `QueueAddFlags`, after account opening and reading the first 50 summaries.
The synchronous call allocated 483.3 MiB on the calling thread; test-host
working set rose from 74.8 to 541.8 MiB. Although only one journal intent is
written, preparing the edit loads the account state and builds its summary
index. No server was involved.

With the deferred flag-edit path, the same operation took **32 ms** and
allocated **0.1 MiB**; working set went from 72.1 to 73.3 MiB. The journal
write is durable before subsequent page reads show the changed flags.

Reopening that cache with one pending flag edit and reading the first 50 took
80 ms and allocated 0.1 MiB on the calling thread, versus 1,753 ms and
487.1 MiB with eager recovery (single local runs). A deferred open restores
pending flag edits in journal order from just the affected message and folder
rows. Refreshing server metadata with pending edits still loads the full account.

### Visible-page previews and named headers

The reader profile enriches the visible first page, not every message in the
folder. Existing callers retain the original fetch policy. Header coverage is
per name: a missing header value or an explicit NIL preview is not a cache miss.
Changing the policy does not invalidate the mailbox checkpoint.

Single .NET 8 Release replays with 500,000 cached messages, 50 visible plain-text
messages, a minimal baseline (UID, flags and envelope), three list headers and
80 ms simulated RTT per response, excluding setup and authentication:

| Preview source | Cold page | Reopened page | Commands (cold / reopened) |
|---|---:|---:|---:|
| Server PREVIEW | 442 ms | 203 ms | 3 / 2 |
| Body-part fallback | 395 ms | 186 ms | 4 / 2 |

These are individual test-host timings, not evidence that fallback is faster.
Both paths select and fetch the page baseline. A cold fallback also needs a
partial body fetch; heterogeneous MIME structures can require more commands.
Neither reopened page fetched previews or named list headers again.

In the `BenchmarkRapidScroll` replay, four requests for successive 50-message
pages arrived while the first page's native PREVIEW fetch was in flight. The
worker finished that fetch, skipped the three intermediate pages and fetched
only the latest one. With 500,000 cached messages and 80 ms simulated RTT, it
took 328 ms from the last hint until the latest previews were readable from the
cache (one .NET 8 Release run, excluding discovery and mailbox selection).
This measures cache availability, not screen redraw or body-part fallback.

Repeating the same scroll with and without native PREVIEW in one test-host run
took 464 ms and 587 ms, respectively. Both fetched only the in-flight and final
pages. For these single-part plain-text messages the fallback issued one
BODYSTRUCTURE fetch and one grouped partial body fetch per page: four commands
instead of two. The in-flight page still finished its body fetch before the
final page started.

`BenchmarkRapidScrollMixedFallback` repeats that workload with 17 plain-text,
17 multipart/alternative and 16 HTML-only messages per page. Each page needed
one BODYSTRUCTURE fetch and three grouped body fetches (plain TEXT, plain part
1, and HTML TEXT). The intermediate pages were still skipped. In one paired
run at 80 ms simulated RTT, the latest previews were cached after 1,177 ms for
mixed MIME versus 950 ms for plain text (eight versus four FETCH commands).

The worker now checks whether a scrolled page is still current before each
supplemental body fetch. When the latest hint arrived during BODYSTRUCTURE,
the mixed replay used five FETCH commands instead of eight: one for the old
page and four for the final page. If a body fetch is already running, its
response is consumed and cached; unsent groups are left unfetched. The
500,000-message replay took 1,834 ms in a separate run, so the command saving
is verified but a wall-clock improvement has not been demonstrated.

`BenchmarkReturnToPartialPreviewPage` scrolls away while the first plain-text
body fetch is in flight, then returns after the other page finishes. All 17
completed previews were reused. The return issued one BODYSTRUCTURE fetch for
the remaining 33 UIDs and two grouped body fetches (17 multipart/alternative,
16 HTML-only). All 50 previews were readable after 466 ms in one 500,000-message
replay at 80 ms simulated RTT.

### A pending flag edit and a move

`BenchmarkPendingFlagAndMove` queues Seen on the newest Inbox message and
moves the next-newest to Trash. It closes the account, reopens it, reads the
newest 50 rows, then replays both operations against an authenticated scripted
server. It verifies the local flag, the missing source row on the page, and the
destination UID mapping after another reopen. This isolates journal replay;
it excludes discovery, a worker refresh, and network latency.

| Phase | 500,000 cached Inbox messages | Managed allocation |
|---|---:|---:|
| Queue the move after the flag edit | 26,288 ms | 3,449.4 MiB |
| Reopen through the first 50 Inbox rows | 2,148 ms | 933.4 MiB |
| Replay the flag and move | 9,347 ms | 4,592.7 MiB |

These are single local Release measurements of cumulative process-wide
allocations, not peak memory. The first full load is **before reconnect**:
`QueueCopy(move: true)` enters the general enqueue path and clones account
state to project pending operations. On reopen, the mixed journal also rules
out the flag-only shortcut. Making only the replay faster would leave the
largest foreground delay untouched.

After saving the first copy or move directly to the deferred SQLite journal,
the same move took **5 ms** (under 0.1 MiB allocated). The source row and both
folder identities are sufficient when only flag edits precede it. A regression
test leaves an unrelated Inbox row unreadable to guard that boundary.

The mixed journal still needs a full projection for subsequent browsing or
replay. Reopening through the first page took 3,276 ms and replay took
38,861 ms in this run. The measured improvement is in enqueue, not end-to-end.

With SQLite paging for a verified flag journal followed by one copy or move,
reopening through the same first 50 took **81 ms and 0.2 MiB**. A move hides
the original key and the destination shows the pending result with no UID.
Replay still loads the full account: 30,497 ms and 6,340.6 MiB cumulatively
allocated in this run.

Direct SQLite replay now records the copy/move as in flight before sending it.
On a trustworthy UID mapping it commits the destination row, the source removal
for a move, and the journal removal in one transaction. In the same local
500,000-message benchmark, enqueue took 4 ms, reopening through the first 50
rows took 101 ms, and replay took **51 ms and 0.1 MiB** of managed allocation.
This measures explicit journal replay, not worker discovery or refresh.

### Reconnect with one pending flag edit

With the same 500,000-message Inbox, a single local worker replay took **28.85 s**
from worker start to poll wait and peaked at **2,561.7 MiB** in the test host.
The account was already reopened and the client authenticated; there was no
first-page hint, body download, Internet delay, or server-side mailbox change.
Discovery and refresh through the writable SELECT took **24.50 s**, including
a membership search and 2,500 conditional 200-UID flag fetches that returned
no changes. From writable SELECT through one successful conditional STORE
and draining the journal took **4.35 s**. Reopening confirmed the journal was
empty and the message retained its Seen flag.

After allowing a deferred flag-only journal to use the unchanged-folder
checkpoint, the same local replay issued no membership search or flag fetches.
It reached the writable SELECT in 1.73 s and poll wait in 21.35 s overall;
peak test-host working set was 2,296.1 MiB. At that point replay still
materialized and committed full account state.

With direct SQLite replay of successful pending flags, the same run took
25 ms through writable SELECT and another 19 ms through poll wait, peaking at
77.6 MiB. Each STORE chunk is marked in flight before sending; its confirmed
message updates and journal removal commit together. Errors and partial
conflicts still use the full recovery path.

With the reader's reverse-index first page enabled, the worker fetched the
newest 50 summaries, verified the unchanged checkpoint, then replayed one
pending Seen edit on the newest message. A single local 500,000-message
replay took 96 ms through writable SELECT and another 109 ms to poll wait,
with an 83.0 MiB peak test-host working set. The page transaction saves server
flags; cached reads overlay pending edits on the refreshed rows. Neither
refreshing the page nor updating the overlay changes the STORE precondition.

On reconnect with an indexed, journal-free cache, unchanged folder discovery
reads only cached folder metadata. An index-ordered first-page refresh merges
the fetched summaries into SQLite in one transaction. In single local IMAP
replay runs, opening the cache through committing a confirmed 50-message page
took 267 ms with 300,000 cached messages and 183 ms with 500,000. Peak test
host working sets (including fixture setup) were 79 and 78 MiB respectively.
These measurements exclude Internet latency and the subsequent full refresh.

After a complete refresh, a clean deferred cache can skip reconciliation when
a fresh read-only selection verifies mailbox identity, UIDVALIDITY, nonzero
HIGHESTMODSEQ, and message count against that checkpoint. Older caches qualify
after their next complete refresh; publishing a first page alone never qualifies.
With on-demand bodies and no journal entries, single unchanged-Inbox replay
runs reached the worker's poll wait in 216 ms at 300,000 messages and 160 ms at
500,000, with peak test-host working sets of about 80 MiB (including setup).

With 500,000 cached messages and a higher HIGHESTMODSEQ, a clean deferred
cache can compare the live UID set against the SQLite membership index,
fetch flags for changed messages and full summaries for arrivals, then
commit the updates, expunges and checkpoint together.

| Change since checkpoint | Time to worker poll wait | Peak test-host working set |
|---|---:|---:|
| One arrival | 740 ms | 83.6 MiB |
| One flag change | 813 ms | 84.0 MiB |
| One arrival and one expunge (unchanged count) | 617 ms | 83.5 MiB |

Each row is one local scripted replay, not a Gmail latency measurement.
The benchmark uses compact ESEARCH ranges; CONDSTORE still requires a
whole-folder UID search and an index scan to detect expunges. Unordered
membership results and inconsistent fetches fall back to ordinary reconciliation.

The worker now fetches changes in batches of at most 200 UIDs and stages the
summaries in a connection-private SQLite table. No network request holds a
SQLite transaction open. If the connection drops, the staged batches are
discarded; the next attempt starts from the last published checkpoint.
Single local replays at the same Inbox
size measured the following from account opening to poll wait:

| Flag changes | FETCH batches for changes | Time to poll wait | Peak test-host working set |
|---:|---:|---:|---:|
| 200 | 1 | 501 ms | 83.5 MiB |
| 201 | 2 | 519 ms | 83.7 MiB |
| 1,000 | 5 | 508 ms | 83.4 MiB |

### Opening an uncached body during a delta

In a single local 500,000-message replay with 1,000 changed flags, the reader
requested a small uncached body as the first 200-UID `FETCH` completed. The
body was available after **1,779 ms**. From worker start through reconciliation
the cycle took **20.91 s**, with a peak test-host working set of **1,749.6 MiB**.
The replay uses no Internet connection and does not request a first page.

The worker yielded after one batch, but `DownloadMessageAsync` looked up the
message through `state.Messages`, loading the entire cache. When synchronization
resumed, the in-memory path repeated the membership search and sent 2,500
conditional flag fetches covering all 500,000 UIDs, including the first 200
again. The server returned flags only for changed messages.

After switching the deferred body lookup to two SQLite primary-key reads
(message and folder), the same local replay delivered the body in **55 ms**
and completed the cycle in **639 ms**, peaking at **81.9 MiB**. The worker
still repeated the membership and MODSEQ searches, but fetched only the
1,000 changed UIDs in five batches after the interruption. Only the first
200 changed UIDs were fetched twice.

### Switching folders late in a refresh

In a single local replay with 500,000 cached Inbox messages and 1,000 changed
flags, the reader switched to Archive at the end of the fourth 200-UID fetch.
It read Archive's 50 server-confirmed summaries from SQLite **11.1 ms** after
the switch request. That interval includes the local reselect immediately
after page publication; it is not a prediction of Internet latency.

On returning to Inbox, the worker refreshed the first page, repeated the
membership and MODSEQ searches, and fetched all five flag batches. Thus 800
UIDs were fetched twice. The Inbox checkpoint stayed unchanged during the
switch and advanced only after the complete refresh.

With batch reuse, the worker still verifies mailbox identity, UIDVALIDITY,
count, the base and selected modification sequences, and repeats both searches.
It reuses a saved update only if it is still requested and its original local
row is unchanged. In a repeat of the 500,000-message replay, only the fifth
Inbox batch needed a fetch. No UIDs were fetched twice. The Archive page took
34.4 ms (previously 11.1 ms); the worker finishes staging the in-flight batch
before switching. The body interruption replay took 92 ms to deliver the body,
781 ms overall and 82.0 MiB peak, with four rather than five resumed fetches.
These single local runs show reduced protocol work, not a local latency win.

With an artificial 80 ms delay per IMAP response, the same switch showed a
return-time benefit. The Archive timer stops after reading its committed
50-message page, before the next simulated round trip. Return time runs from
selecting Inbox again until the worker reaches poll wait with a full checkpoint.

| Inbox on return | Archive page | Return through Inbox checkpoint | Repeated flag fetches |
|---|---:|---:|---:|
| Unchanged since interruption; reuse four batches | 201 ms | 787 ms | 0 |
| Higher HIGHESTMODSEQ; refetch all five batches | 205 ms | 1,178 ms | 4 |

These are individual local replays with fixed latency, not bandwidth limits
or live Gmail measurements. The four avoided exchanges alone account for
320 ms of simulated delay.

- **Connection pooling and MIME-part caching:** defer until measurements show
  the remaining delay is waiting for an active command or transferring
  unwanted attachment bytes, respectively. Neither fixes account-wide scans.
