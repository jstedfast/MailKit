# Offline IMAP live probe

**Use a dedicated disposable mailbox that you control, never a personal or production account.**
`--disposable` is your confirmation. Use the mailbox exclusively during the run: no other
clients, delivery rules or jobs should touch the test folders. The probe creates two folders
and one synthetic message. It discovers folder metadata but refreshes messages only in its
generated folders. There is no folder-name or cache-path override.

## Run from the repository root

```powershell
git submodule update --init --recursive
dotnet build samples\OfflineImapProbe
dotnet run --no-build --project samples\OfflineImapProbe -- --help
```

Help does not connect. For a live run, replace the example host and username below.
Use **`oauth` for Exchange Online** with IMAP enabled and a valid Exchange IMAP access token
for the test mailbox (not a Graph token or refresh token). Obtain it separately; the probe
does not acquire or refresh tokens.

```powershell
dotnet run --no-build --project samples\OfflineImapProbe -- --disposable outlook.office365.com probe@your-tenant.example oauth
```

For a disposable server that permits password or app-password authentication:

```powershell
dotnet run --no-build --project samples\OfflineImapProbe -- --disposable imap.example.org probe@example.org password
```

Enter the secret only at the hidden interactive prompt, never in the command. All logins use
implicit TLS on port 993 with normal certificate validation. The program does not save credentials,
enable protocol logging or print raw server errors. Use a private terminal and local profile.

## What counts as a pass

1. The probe creates empty `OfflineImapProbe-<guid>-source` and `-destination` siblings in the
   first personal namespace and records their identities in a fresh SQLite cache. It disconnects,
   then queues an append, a move of the append result, and `\Flagged` on the move result.
2. After disposing and reopening the cache, it verifies all three pending entries, reconnects
   and replays. The journal must drain. A read-only server check must find an empty source and
   exactly one destination message with this run's Message-Id, flagged and not deleted.
3. It disposes, reopens and reconnects again, then repeats replay and the server checks.
   The counts include `\Deleted` messages so a leftover source copy cannot masquerade as a move.

**Capability-reduced run:** add `--fallback` as the last argument to either live command, e.g.:

```powershell
dotnet run --no-build --project samples\OfflineImapProbe -- --disposable imap.example.org probe@example.org password --fallback
```

This is a new isolated run. The client masks `MOVE` after each login; it does not change server
settings. Here a pass means the append succeeded exactly once, the move stopped with the
missing-`MOVE` conflict, the dependent flag remained pending, and the second replay changed
nothing. The source must contain only the original unflagged marker and the destination must
be empty. No copy/delete emulation or manual journal resolution is attempted. Both modes
require `UIDPLUS` and usable UID mappings; without `UIDPLUS` the probe stops before creating
folders on the initial connection. Unsupported prerequisites are not reported as passes.

Exit codes: **0** = help or verified pass; **1** = failure or unsupported prerequisite;
**2** = invalid invocation (no connection).

## Manual cleanup, including interrupted runs

Keep the printed marker, folder paths and cache path. After the process exits, use your mail
client to inspect the two named folders in the test account. Delete **only those exact folders**
after confirming their contents belong to the run. On a partial failure, only one folder may
exist; if you find unexpected mail, stop and investigate. Do not empty the account's Trash or
use a wildcard. Remove **only the printed run-specific cache directory** from your local profile;
it is unencrypted and can contain account/folder metadata, test content and replay state.
The program never performs cleanup; rerunning creates a new set of names, not a retry or cleanup
of an old run.
