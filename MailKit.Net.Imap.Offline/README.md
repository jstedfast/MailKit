# MailKit.Net.Imap.Offline

The offline account keeps an optimistic view of one IMAP account. Folder lists,
cached summaries, previously downloaded messages and MIME sections can be read
without a connection. Local searches distinguish a definite non-match from
`Unknown`: missing evidence is not a negative result. Explicit server search
can resolve candidates with verified UIDs, but does not override pending edits.
Fetching uncached content, refreshing the mailbox and replaying edits require
an authenticated IMAP connection.

SQLite caches keep decoded envelope fields and attachment filenames alongside
the original summaries. Search text is normalized to Unicode NFC both when
indexing and when matching envelope terms locally. Original summaries and
server queries are unchanged. `SearchIndex` can scan envelope and flag predicates
without deserializing every summary. It fills missing index rows in batches
when searching older caches; cancellation preserves completed batches. No
message bodies or additional IMAP fields are downloaded to build the index.
`EnumerateCachedAttachmentNames` returns decoded filenames by membership key.
A null list means BODYSTRUCTURE is unavailable; an empty list means there are
no named attachments, not necessarily that there are no attachments.

## Cache compatibility and backup

The built-in SQLite store opens **schema 1** for the same account identity.
The schema number is independent of the NuGet version. Older schema-1 caches
can acquire derived indexes and optional tables. There is no cross-version
migration: unsupported schemas are rejected, not reset or downgraded. The
writer that created a cache, not an arbitrary earlier preview, is the safest
recovery tool. Custom metadata stores must define their own policy.

Before upgrading, stop the worker, dispose the account, and back up the
**entire cache directory** together. Keep `account.db`, any SQLite sidecar
files and the `messages` directory together, plus any keys needed by your
content protector. The default cache is not encrypted. A server resync cannot
recover an unsent append or draft, pending edits, or an uncertain replay.

If opening fails, preserve the original directory. Do not edit the schema
number, remove SQLite sidecars or delete the cache to make the error go away.
Restore a complete backup to a separate directory or use a compatible library
on a copy with the original account identity. Recover local messages and
reconcile the journal before starting a fresh cache. If no compatible reader
or backup is available, retain the original for recovery.

## Interrupted replay

An unacknowledged mutation is not proof of failure. On reconnect inspect the
journal and the server. For `Uncertain`, use `ResolveOperation` with
`ConfirmApplied` only after verifying the effect (supply the verified result
UID and validity where required), or `ConfirmNotApplied` only after verifying
it did not occur. If you cannot distinguish the two, leave the entry unresolved.
`Discard` abandons local intent; it does not undo a server operation.
