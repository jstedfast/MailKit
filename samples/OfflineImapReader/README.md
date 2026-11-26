# Offline IMAP console reader

From the repository root, run:

```powershell
dotnet run --project samples\OfflineImapReader -- imap.example.org you@example.org
```

Use an IMAP account that supports password or app-password authentication.
The reader prompts without echoing the password, uses TLS on port 993, and
does not save credentials. An optional final argument overrides the port;
the connection still requires implicit TLS. OAuth-only accounts are not
supported by this sample.

Use `f` for folders, `j` / `k` to move, and Enter to open. In a message,
Space advances a page; `q` goes back, then quits from the index. The `*`
marks unread mail. Opening a message does not mark it read. The pager shows
plain text or the text extracted from HTML. Use `a` to list attachments and
`s` to save the selected attachment.

From the index, press `/` to search cached subjects and message text in the
current folder. The reader shows matches as they arrive, the number examined,
and how many are undecided. Press `q` to cancel and return to the same index
position. Server completion reuses the scan unless cached data changed.
The reader lists definite matches and counts messages that
the cache cannot decide. Searching does not fetch missing content. When
online, press `c` in the results to explicitly complete the search on the
worker's connection. Matches appear after each SEARCH batch. Press `p` to
pause after the current batch, then `c` to resume. A changed mailbox identity
requires a refresh and a new search. Open a match with Enter; `q` returns to the results,
then to the original index position.

The index shows the last 50 messages added to the folder first, not the
50 newest by date. This lets the reader fetch its first screen without
searching or sorting the whole mailbox.

On exit the reader prints two Inbox startup times to stderr: the first draw
with any message, and the first draw with at least 50 messages available to
navigate. Both include opening the cache and exclude time at the password
prompt. Cached rows count immediately, even online; this is not a measure of
full sync. Stay in the Inbox until it fills, then press `q`. A milestone not
reached before leaving the index is reported as `not reached`.

For an offline demo, first open the messages you want to show while online,
then quit and run with the same host, username and port:

```powershell
dotnet run --project samples\OfflineImapReader -- --offline imap.example.org you@example.org
```

Offline mode makes no connection. Folder lists and summaries can be cached
without bodies. The reader keeps an **unencrypted local mail cache** under
`OfflineImapReader` in the user's local application data directory. Use a
dedicated demo account if you plan to share your screen.
