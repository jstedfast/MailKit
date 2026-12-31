# Release Notes

## Unreleased

* `OfflineImapAccount.IndexCachedHeaders` persists application-defined
  header keys in SQLite. `GetHeaderIndexCoverage` tracks checked UIDs
  across restarts and `FindIndexedHeaders` looks up matching UIDs locally.

* `OfflineImapAccount.GetCachedArrivals` reads membership keys, internal
  dates and deletion states in arrival order without loading full summaries
  from the SQLite arrival index.

* `OfflineImapAccount.PrefetchMessagesAsync` downloads small originals for
  offline search without marking them read. Its account-wide budget expires
  older automatic copies first. `OpenRetainedContent` keeps an opened
  message in the ordinary content cache instead.

* `OfflineImapAccount.ContentIndexer` lets applications index cached MIME
  content in background batches and retain complete text sections received
  while generating previews. `GetCachedSearchTextAsync` can read that text
  without treating reconstructed headers as the original MIME headers.

* `OfflineImapAccount.SearchCachedUids` returns definite matches and
  nonmatches for one mailbox generation. Applications can limit server
  searches to live UIDs outside both sets.

* Offline IMAP searches use SQLite FTS5 trigrams, when available, to skip
  messages whose cached subject, addresses or MIME content rule out a match.
  BODY and TEXT searches index unprotected originals and text sections as
  they read them. Trimming a cached file also removes its search terms.

* Offline IMAP searches for bracketed message identifiers use cached ENVELOPE
  and References data, including additional In-Reply-To identifiers.

* Offline IMAP caches index decoded envelopes and attachment filenames during
  synchronization. Cached envelope and flag searches can reuse the index.
  `EnumerateCachedAttachmentNames` reads the indexed filenames by membership.

* Offline IMAP caches use Gmail's message and thread identifiers for
  `EmailId` and `ThreadId` when the server does not advertise OBJECTID.

* Offline IMAP flag replay no longer blocks later edits when the server
  confirms that a missing cached message was expunged from its mailbox.

* New offline IMAP caches maintain arrival order as messages synchronize,
  rather than building the date index when the user first sorts a folder.

* Offline IMAP accounts can reuse indexed internal dates for server UIDs
  from the same mailbox generation without loading message summaries.

* Cached IMAP summaries can now be sorted by their first To recipient.

* Offline IMAP accounts can enumerate cached server UIDs without loading
  message summaries or locking the SQLite cache for a whole-folder scan.

## MailKit 5.2.1 (2026-12-28)

MailKit now depends on MimeKit.Core 5.2.1, which fixes a stack overflow
when converting deeply nested TNEF messages to MIME.

### Security Fixes

* IMAP now rejects oversized COPYUID, ESEARCH and MODIFIED results before
  expanding ranges or allocating arrays for COPY, MOVE and STORE commands.
* Fixed quadratic processing of long IMAP `RIGHTS=` values in `AccessRights`.
* IMAP, POP3 and SMTP now deduplicate capability values in linear time on
  average and reject servers advertising more than 32 distinct values
  for a single capability.
* IMAP, POP3 and SMTP now reject premature SASL success responses, so
  SCRAM and SCRAM-PLUS cannot succeed without verifying the server signature.

### Bug Fixes

* Sorting messages by an annotation attribute now treats missing attributes
  as empty values instead of throwing a `KeyNotFoundException` (#2048).

## MailKit 5.2.0 (2026-12-21)

MailKit now depends on MimeKit.Core 5.2.0, which includes security fixes for
MIME parsing, header processing and TNEF decoding. See the
[MimeKit release notes](https://github.com/jstedfast/MimeKit/blob/master/ReleaseNotes.md)
for details.

### Security Fixes

* Fixed quadratic memory and CPU use when parsing deeply nested IMAP
  body structures and serialized `BodyPart` trees.
* Fixed a hang or exception when processing malformed TargetInfo attributes
  during NTLM authentication. MailKit now rejects the invalid challenge.

### Bug Fixes

* Fixed a `NullReferenceException` when a forced disconnect races with
  network stream cleanup, and preserved completion of pending socket I/O.
* Fixed a `NullReferenceException` when disposing an unconnected IMAP client
  with connection duration metrics enabled. Disposal after disconnect no
  longer records a second duration.
* A rejected IMAP SELECT or EXAMINE now closes the previously selected folder
  locally instead of leaving `IsOpen` true.

## MailKit 5.1.1 (2026-12-16)

### Security

* HTTPS proxy connections now use the proxy hostname for TLS server name indication (SNI)
  and certificate validation. Previously, a certificate valid only for the tunnel destination
  could be accepted for the proxy. The `CONNECT` request still names the destination.
* SCRAM authentication rejects server iteration counts above 2,000,000 with a
  `SaslException` (`InvalidChallenge`) before deriving the salted password. Cancellation
  is also honored during derivation rather than waiting for all iterations to finish.
* SMTP now disconnects if authentication is canceled while the server is waiting
  for a SASL response. Reconnect before sending another command.

### Proxy fixes

* `WebProxyClient.ConnectAsync` now honors proxy bypass rules and connects directly
  when the target is exempt, matching `Connect` ([#2044](https://github.com/jstedfast/MailKit/pull/2044)).
* HTTP and HTTPS proxies now receive bracketed IPv6 destination addresses in both
  the `CONNECT` request target and the `Host` header ([#2045](https://github.com/jstedfast/MailKit/pull/2045)).
* `HttpsProxyClient.ConnectAsync` now reads the proxy response headers asynchronously,
  honors cancellation during the read, and stops reading if the proxy closes the connection.

## MailKit 5.1.0 (2026-12-09)

MailKit now depends on `MimeKit.Core` 5.1.0. See the
[MimeKit release notes](https://github.com/jstedfast/MimeKit/blob/master/ReleaseNotes.md)
for compatibility changes, including stricter parsing of bare mailbox addresses without a domain.

### Sorting and threading

* **Behavior change:** Client-side `OrderBy.Arrival` and `OrderBy.ReverseArrival` now sort by
  `IMessageSummary.InternalDate`, matching IMAP `SORT ARRIVAL`, rather than by message index.
  When fetching summaries for a local arrival sort, include `MessageSummaryItems.InternalDate`;
  sorting summaries without that field throws `ArgumentException`. To keep the 5.0 mailbox
  order without fetching dates, use the new `OrderBy.Index` or `OrderBy.ReverseIndex`.
  The default client-side threading order remains mailbox index order. See
  [Updating from 5.0 to 5.1](PortingGuide.md#updating-from-50-to-51).
* IMAP folders support `OrderBy.Index` and `OrderBy.ReverseIndex` as the primary sort key
  even when the server does not advertise `SORT`. IMAP does not support index as a secondary sort key.
* When IMAP search results are reordered by index, each relevancy score stays paired with
  its message UID.

### New APIs

* Added `BodyPartIterator` to walk an IMAP body structure depth-first without recursion, inspect
  enclosing parts, and skip subtrees such as attached messages
  ([#2040](https://github.com/jstedfast/MailKit/issues/2040)).
* Subclasses of `MessageSummary` can now set `Fields` to report which summary items they populated.

### TLS upgrades

* After STARTTLS, IMAP and SMTP now require a successful `CAPABILITY` or `EHLO` exchange,
  respectively, before completing the connection. Authentication uses the capabilities
  received over TLS. SMTP also requires a successful `EHLO` after authentication negotiates
  a SASL security layer. If the server rejects it, the client disconnects instead of trying `HELO`.

### IMAP fixes

* IMAP message summaries now preserve the same `References` IDs as MimeKit's
  message parser instead of failing the fetch on IDs rejected by `MessageIdList.Add`.
* MailKit now validates header field names and encodes header and annotation names as IMAP
  arguments so punctuation in a name is not interpreted as command syntax.
* MailKit now uses the low 32 bits of oversized IMAP `UIDVALIDITY` values sent by some servers
  ([#2038](https://github.com/jstedfast/MailKit/issues/2038)). Values that differ only in their
  high bits are indistinguishable to a message cache. When QRESYNC is enabled, MailKit still
  rejects oversized values; reconnect without enabling QRESYNC to use these mailboxes.

### Performance

* IMAP parses UIDs, message sequence numbers, and search relevancy scores directly from response
  bytes, avoiding intermediate strings for those numbers.
* IMAP does less work on large result sets: it converts search results to message indexes in one
  pass, avoids repeated lookups when fetching summaries, and skips unnecessary searches and sorts
  when UIDs are already ordered.
* IMAP and SMTP combine consecutive full blocks into a single stream write when sending large buffers.

## MailKit 5.0.0 (2026-11-10)

MailKit 5.0 is a major release containing a number of breaking changes. The headline change is that
MailKit no longer depends on BouncyCastle, allowing it to depend on the new `MimeKit.Core` package
rather than the full MimeKit cryptography stack.

See [PortingGuide.md](PortingGuide.md) for step-by-step instructions on porting a project from MailKit
4.x. The guide is also included in the NuGet package (`docs/PortingGuide.md`).

### Breaking Changes

* `MailKitLite` has been retired. Now that MailKit no longer depends on BouncyCastle, `MailKitLite` was
  functionally identical to `MailKit`. Projects referencing `MailKitLite` should reference `MailKit`
  instead.
* MailKit now depends on `MimeKit.Core` (MimeKit 5.0) instead of `MimeKit`. See the
  [MimeKit 5.0.0 release notes](https://github.com/jstedfast/MimeKit/blob/master/ReleaseNotes.md)
  for details on the MimeKit changes.
  * Applications that use S/MIME, PGP/MIME, DKIM or ARC must now add a reference to the
    `MimeKit.Cryptography` package (or the `MimeKit` meta-package) and call
    `CryptographyModule.Initialize ()` during startup.
* Replaced BouncyCastle's Zlib implementation with `System.IO.Compression.DeflateStream` for the IMAP
  `COMPRESS=DEFLATE` extension. BouncyCastle's Zlib was the last remaining use of BouncyCastle in
  MailKit.
  * `DeflateStream.Flush ()` is a no-op on .NET Framework and .NET Standard, which makes it unusable
    for an interactive protocol. As a result, IMAP `COMPRESS` is now only supported on .NET 8.0 and
    later, and the `IImapClient.Compress ()` and `CompressAsync ()` methods (and their `ImapClient`
    implementations) have been removed from the .NET Framework and .NET Standard builds of MailKit.
  * The compressed stream is now flushed using `Z_SYNC_FLUSH` rather than `Z_FULL_FLUSH`, which means
    that the compression dictionary is no longer reset after each command. This results in better
    compression.
* Moved `DeliveryStatusNotificationType` from the `MailKit.Net.Smtp` namespace to the `MailKit`
  namespace. Add a `using MailKit;` directive if you get a compile error.
* Message sizes, line counts, byte offsets and byte counts are now 64-bit (`long`) values. RFC 3501
  defines these as 32-bit *unsigned* integers, so messages larger than 2 GB could overflow MailKit's
  `int` APIs, and IMAP4rev2 (RFC 9051) widens them to 63 bits. None of the new values will ever be
  negative. The affected APIs are:
  * `IMailFolder.GetStream ()` and `GetStreamAsync ()` overloads that take `offset` and `count`
    arguments now take `long` instead of `int`. This also applies to `MailFolder` and `ImapFolder`.
  * The `offset` and `length` arguments of `ImapFolder.CreateStream ()` and `ImapFolder.CommitStream ()`
    are now `long`.
  * `IMessageSummary.Size` and `MessageSummary.Size` are now `long?` instead of `uint?`.
  * `IMailFolder.Size` and `MailFolder.Size` are now `long?` instead of `ulong?`.
  * `BodyPartText.Lines` and `BodyPartMessage.Lines` are now `long` instead of `uint`.
  * `SearchQuery.LargerThan ()` and `SearchQuery.SmallerThan ()` now take `long` instead of `int`.
  * `IMailSpool.GetMessageSize ()` and `GetMessageSizeAsync ()` now return `long` instead of `int`,
    and `GetMessageSizes ()` and `GetMessageSizesAsync ()` now return `IList<long>` instead of
    `IList<int>`. This also applies to `MailSpool` and `Pop3Client`.
  * `ISmtpClient.MaxSize` and `SmtpClient.MaxSize` are now `long` instead of `uint`. RFC 1870 allows
    SIZE values of up to 20 digits, so a value larger than `long.MaxValue` is clamped to
    `long.MaxValue`.
  * `FolderQuota.MessageLimit`, `StorageLimit`, `CurrentMessageCount` and `CurrentStorageSize`
    are now `long?` instead of `uint?`, and the `messageLimit` and `storageLimit` arguments of
    `IMailFolder.SetQuota ()` and `SetQuotaAsync ()` are now `long?` instead of `uint?`. This also
    applies to `MailFolder` and `ImapFolder`. Negative limits throw `ArgumentOutOfRangeException`.
* `SaslMechanism.Create ()` now returns a non-nullable `SaslMechanism` and throws
  `NotSupportedException` if the requested mechanism is not supported, rather than returning `null`.
  Code that checked the result of `Create ()` for `null` should be updated to use the new
  `SaslMechanism.TryCreate ()` methods instead.
* Removed previously obsoleted APIs:
  * The parameterless `BodyPart`, `BodyPartBasic`, `BodyPartMessage`, `BodyPartMultipart` and
    `BodyPartText` constructors. Use the `(ContentType, string)` constructors instead.
  * The parameterless `MailFolder` constructor. Use
    `MailFolder (string fullName, char directorySeparator, FolderAttributes attributes)` instead.
  * The `ImapFolderConstructorArgs.Name` property.
  * The `SslCipherAlgorithm`, `SslCipherStrength`, `SslHashAlgorithm`, `SslHashStrength`,
    `SslKeyExchangeAlgorithm` and `SslKeyExchangeStrength` properties on `IMailService`,
    `MailService`, `SmtpClient`, `ImapClient` and `Pop3Client` have been removed from the .NET 10.0
    build of MailKit, where the underlying `SslStream` APIs are obsolete. Use `SslCipherSuite`
    instead. They remain available on .NET Framework, .NET Standard and .NET 8.0.
* Removed legacy exception serialization support from all of MailKit's exceptions on .NET
  Framework: the `[Serializable]` attribute, the protected `(SerializationInfo, StreamingContext)`
  constructors and the `GetObjectData ()` overrides. These APIs are obsolete
  ([SYSLIB0051](https://learn.microsoft.com/en-us/dotnet/fundamentals/syslib-diagnostics/syslib0051))
  and `BinaryFormatter`-based serialization is
  [insecure](https://learn.microsoft.com/en-us/dotnet/standard/serialization/binaryformatter-security-guide).
  Exception subclasses that chained to the serialization constructors must remove them.
* The `AnnotationAttribute (string)` constructor now validates the specifier according to
  [rfc5257](https://tools.ietf.org/html/rfc5257) section 3.2 and throws `ArgumentException` if it
  contains empty components (e.g. a leading or trailing `.` or `..`), NUL or non-ASCII characters,
  or `priv`/`shared` components other than the trailing scope suffix (e.g. `value.priv.priv`).
  Previously, only `*` and `%` were rejected. Attribute specifiers parsed from IMAP server responses
  are not validated.
* Replaced `ImapClient.EnableQuickResync ()`, `ImapClient.EnableUTF8 ()` (and their `Async` variants) with
  new `ImapClient.Enable (ImapFeatures)` and `EnableAsync (ImapFeatures)` methods. `ImapFeatures` is a flags
  enum, so multiple features can be enabled with a single `ENABLE` command, e.g.
  `client.Enable (ImapFeatures.QuickResync | ImapFeatures.UTF8Accept)`. `EnableUTF8 ()` has also been removed
  from `IImapClient`, and `EnableQuickResync ()` has been removed from `IMailStore` and `MailStore`.
* Added `IMailFolder.DeletedCount` and `DeletedStorageSize` properties and `DeletedCountChanged` and
  `DeletedStorageSizeChanged` events. Custom `IMailFolder` implementations that do not derive from
  `MailFolder` will need to implement them.
* `ImapFolder.SetQuota ()` and `SetQuotaAsync ()` now throw `NotSupportedException` if the server
  advertises rfc9208 quota resources (`QUOTA=RES-*`) but not the `QUOTASET` capability, since such servers
  do not support the `SETQUOTA` command.
* `SmtpClient` now throws the new `SmtpServiceNotAuthenticatedException` (which derives from
  `ServiceNotAuthenticatedException`) when the server responds with `530 Authentication required`.
  Code that catches `ServiceNotAuthenticatedException` is unaffected, but code that checks for the exact
  type will need to be updated.
* The message of an `SmtpProtocolException` thrown due to an unexpected disconnect no longer includes the
  response text from a previous command. The last response received for the current command is now
  available via the new `SmtpProtocolException.LastResponse` property instead.
  (issue [#1748](https://github.com/jstedfast/MailKit/issues/1748))
* Multi-line SMTP responses are now joined using `\r\n` rather than `\n`, matching the line endings used
  on the wire. This affects `SmtpResponse.ResponseText` as well as the new `SmtpCommandException.ResponseText`
  and `SmtpProtocolException.LastResponse` properties. Code that splits multi-line responses on `'\n'`
  should be updated to split on `"\r\n"` (or trim the trailing `'\r'` from each line).
* The `error.type` values reported by MailKit's metrics are now more specific. See
  [Telemetry changes](#telemetry-changes) below.
* Simplified the `IMailFolder.Store ()` and `StoreAsync ()` methods for annotations to take a new
  `IStoreAnnotationsRequest` parameter (implemented by the new `StoreAnnotationsRequest` class), matching
  the existing flags and labels APIs. The previous overloads that took an `IList<Annotation>` (with or
  without a `modseq`) are now extension methods in `IMailFolderExtensions`, so most calling code should
  continue to compile unchanged. Classes that implement `IMailFolder` (or subclass `MailFolder`) will
  need to implement the new request-based methods instead. The UID and index-based `Store ()` overloads
  now return the UIDs/indexes of the messages that were not updated, and the single-message overloads
  return a `bool`.
* Simplified the `IMailFolder.CopyTo ()`, `MoveTo ()` and `Expunge (IList<UniqueId>)` APIs (and their
  `Async` variants) to take new `ICopyRequest`, `IMoveRequest` and `IExpungeRequest` parameters. The
  previous overloads that took an `IMailFolder destination` (or no request) are now extension methods
  in `IMailFolderExtensions`, so most calling code should continue to compile unchanged. Classes that
  implement `IMailFolder` (or subclass `MailFolder`) will need to implement the new request-based
  methods instead.
* Added `OnStarted ()` and `OnCompleted ()` methods to the `IStoreRequest` and `IAppendRequest`
  interfaces (and therefore `IStoreFlagsRequest`, `IStoreLabelsRequest` and `IReplaceRequest`).
  Custom implementations of these interfaces will need to implement the new methods. The built-in
  `StoreFlagsRequest`, `StoreLabelsRequest`, `AppendRequest` and `ReplaceRequest` classes implement
  them as virtual no-ops.
* Added `OnStarted ()`, `OnCompleted ()` and `OnProgress ()` methods to the `IFetchRequest` interface and
  an `OnProgress ()` method to the `IStoreRequest` interface. Custom implementations of these interfaces
  will need to implement the new methods. The built-in `FetchRequest`, `StoreFlagsRequest`,
  `StoreLabelsRequest` and `StoreAnnotationsRequest` classes implement them as virtual no-ops.
* Removed the `IMessageSummary.Folder` property and the `MessageSummary (IMailFolder, int)` constructor.
  Summaries no longer hold a reference to the folder they were fetched from, which makes it possible to
  cache, serialize and rehydrate them independently of a live `IMailFolder` instance. Applications that
  need to know which folder a summary came from should track that themselves (e.g. alongside the
  collection returned by `Fetch ()`).
* Replaced the `[Flags]` capability enums with capability-set classes. The 64-bit `ImapCapabilities`
  enum was almost out of room for new IMAP extensions, and none of the enums could represent extensions
  that MailKit does not know about.
  * The `ImapCapabilities`, `SmtpCapabilities` and `Pop3Capabilities` enums have been renamed to
    `ImapCapability`, `SmtpCapability` and `Pop3Capability`. They are no longer `[Flags]` enums and
    no longer have a `None` value.
  * `ImapCapabilities`, `SmtpCapabilities` and `Pop3Capabilities` are now sealed classes that
    implement `IReadOnlyCollection<T>` of the corresponding enum. Replace
    `client.Capabilities.HasFlag (ImapCapabilities.Idle)` with
    `client.Capabilities.Contains (ImapCapability.Idle)`.
  * The `Capabilities` properties of `ImapClient`, `SmtpClient` and `Pop3Client` (and their
    interfaces) are now read-only. Replace `client.Capabilities &= ~ImapCapabilities.Compress` with
    `client.Capabilities.Disable (ImapCapability.Compress)` to prevent MailKit from using an extension.
  * The new `Names` property, `Contains (string)` and `GetValues (string)` methods expose the raw
    capabilities advertised by the server, including ones that MailKit does not know about (e.g.
    `client.Capabilities.GetValues ("AUTH")`). `Disable ()` does not affect the raw names.
  * The public constructors can be used to create capability sets when mocking the client interfaces.

* Renamed `SmtpResponse.Response` to `SmtpResponse.ResponseText` for consistency with
  `SmtpCommandException.ResponseText` and `SendResult.ResponseText`.
* Reworked the `IMailTransport` send API around request objects
  (`ISendRequest`/`SendRequest` and `ISmtpSendRequest`/`SmtpSendRequest`):
  * `IMailTransport` and `MailTransport` now only declare `Send ()`/`SendAsync ()` methods that take an
    `ISendRequest` (with or without `FormatOptions`). The previous `Send (MimeMessage, ...)` and
    `Send (MimeMessage, MailboxAddress, IEnumerable<MailboxAddress>, ...)` overloads are now extension
    methods in the `MailKit` namespace, so existing calls continue to compile as long as there is a
    `using MailKit;` directive.
  * The `Send ()` and `SendAsync ()` methods now return a `SendResult` instead of a `string`. The
    server's final response text is available via `SendResult.ResponseText`. `SmtpClient` returns an
    `SmtpSendResult` (cast the result to access its `StatusCode`).
  * Removed the protected `SmtpClient.OnSenderAccepted ()`, `OnSenderNotAccepted ()`,
    `OnRecipientAccepted ()`, `OnRecipientNotAccepted ()`, `OnNoRecipientsAccepted ()`,
    `GetEnvelopeId ()` and `GetDeliveryStatusNotifications ()` virtual methods. Rather than subclassing
    `SmtpClient`, subclass `SmtpSendRequest` and override the equivalent methods, or set its
    `EnvelopeId` and `DeliveryStatusNotifications` properties.
  * Removed the `SmtpClient.DeliveryStatusNotificationType` and
    `ISmtpClient.DeliveryStatusNotificationType` properties. Use
    `SmtpSendRequest.DeliveryStatusNotificationType` instead.
  * The `MessageSentEventArgs` constructor now takes an `ISendRequest` and a `SendResult`, and the
    event args expose new `Request` and `Result` properties. `MessageSentEventArgs.Response` has
    been renamed to `ResponseText`.
* `IMailService` now extends `IAsyncDisposable`. Custom implementations of `IMailService` (or
  `IMailStore`, `IMailTransport` and `IMailSpool`) that do not derive from `MailService` must implement
  `DisposeAsync ()`. On .NET Framework and .NET Standard 2.0, MailKit now depends on
  `Microsoft.Bcl.AsyncInterfaces`.
* `AccessControlList` no longer derives from `List<AccessControl>`. It now implements
  `IList<AccessControl>` and `IReadOnlyList<AccessControl>` (and keeps `AddRange ()`), and its methods throw
  `ArgumentNullException` when given a `null` access control. Use LINQ in place
  of `List<T>`-only methods such as `Find ()`, `Sort ()` or `ForEach ()`.
* `IImapClient` has a new `CreateIdleSession ()` method. Custom implementations of `IImapClient` must
  implement it.

### New Features

* Replaced the Windows Forms IMAP demo with a .NET 10 WPF sample featuring asynchronous,
  serialized IMAP access, paged message lists, text-only previews, live folder updates, and
  opt-in Google and Microsoft 365 OAuth sign-in using your own app registrations.

* `MailService` (and therefore `ImapClient`, `Pop3Client` and `SmtpClient`) now implements
  `IAsyncDisposable`, so clients can be used with `await using`. Like `Dispose ()`, `DisposeAsync ()`
  does not send `LOGOUT`/`QUIT`; call `DisconnectAsync (true)` first to disconnect cleanly. Subclasses
  can override the new protected `DisposeAsyncCore ()` method to release resources asynchronously.

* Added `ISendRequest`/`SendRequest` and `ISmtpSendRequest`/`SmtpSendRequest`, which bundle a message
  with its envelope sender, recipients, transfer progress and (for SMTP) DSN options, making it
  possible to customize a single send operation without subclassing `SmtpClient`.
  * `OnStarted ()` is called once the server is ready to receive the message data and
    `OnCompleted ()` is called after the server has accepted the message.
  * `SmtpSendRequest` also has virtual `OnSenderAccepted ()`, `OnSenderNotAccepted ()`,
    `OnRecipientAccepted ()`, `OnRecipientNotAccepted ()` and `OnNoRecipientsAccepted ()` callbacks.
    Overriding `OnRecipientNotAccepted ()` to not throw allows a message to be delivered to the
    remaining recipients.
* Added `SendResult` (and the SMTP-specific `SmtpSendResult`), which reports the server's final
  response along with the lists of accepted and rejected recipients.
* Added request callbacks that make it possible to observe exactly which changes the IMAP server has
  applied, laying the groundwork for an offline/sync layer
  (issue [#2023](https://github.com/jstedfast/MailKit/issues/2023)):
  * Added the `ICopyRequest`/`CopyRequest`, `IMoveRequest`/`MoveRequest`,
    `IExpungeRequest`/`ExpungeRequest` and `IStoreAnnotationsRequest`/`StoreAnnotationsRequest` types.
  * `IFetchRequest` now has `OnStarted ()` and `OnCompleted ()` callbacks that report the UIDs or indexes
    of the messages fetched by each `FETCH` command.
  * `OnStarted ()` is called immediately before each command is sent to the server, and `OnCompleted ()`
    is called only after the server has successfully completed that command. Large operations may be
    split into multiple commands, in which case the callbacks are called once per subset of messages.
  * Store callbacks report the messages that were not modified due to `UNCHANGEDSINCE`, Append and
    Replace callbacks report the UID of the new message (if available) and Copy/Move callbacks report
    the `UniqueIdMap` of the copied/moved messages.
  * When `ImapFolder` emulates an operation the server does not natively support (e.g. `MOVE` without
    the `MOVE` extension or `MULTIAPPEND`), the callbacks are still invoked once per logical operation.

* Added a `ProtocolErrorType` enum and a `ProtocolException.ErrorType` property that classifies why a
  protocol error occurred (`UnexpectedDisconnect`, `InvalidResponse`, `ServerDisconnected` or
  `ResponseTooLarge`). `ImapProtocolException`, `Pop3ProtocolException` and `SmtpProtocolException`
  have new constructors that take a `ProtocolErrorType`.
* Added a `CommandErrorType` enum and a `CommandException.ErrorType` property that classifies why the
  server rejected a command (`Rejected`, `InvalidCommand`, `NotSupported`, `PermissionDenied`,
  `NotFound`, `AlreadyExists`, `QuotaExceeded`, `LimitExceeded`, `InUse`, `TemporaryFailure` or
  `ServerError`), along with a `CommandException.IsTransient` convenience property that is `true` for
  `TemporaryFailure` and `InUse` errors.
  * `ImapCommandException.ErrorType` is derived from the IMAP response codes (RFC 5530 and others),
    exposed via the new `ImapCommandException.ResponseCodes` property.
  * `Pop3CommandException.ErrorType` is derived from the POP3 extended response code (RFC 2449/3206),
    exposed via the new `Pop3CommandException.ResponseCode` property.
  * `SmtpCommandException.ErrorType` is derived from the SMTP status code.
* Added an `ImapCommandException.ResponseCodes` property, a read-only list of every error response code
  (e.g. `[NONEXISTENT]`, `[OVERQUOTA]` or `[BADURL ...]`) received for the failed command, in the order
  they were received. New `ImapCommandException` constructors take an `IEnumerable<ImapResponseCode>`.
* Made `ImapResponseCode`, `ImapResponseCodeType` and all of the `ImapResponseCode` subclasses (such as
  `AppendUidResponseCode`, `CopyUidResponseCode`, `BadUrlResponseCode`, `UndefinedFilterResponseCode`,
  `WebAlertResponseCode` and `MaxConvertResponseCode`) public. They have public constructors so that
  `ImapCommandException` instances can be created in unit tests.
* Added `ImapCapability` values for more IMAP extensions, and `ImapClient` now detects them:
  `URLAUTH` (rfc4467), `URLAUTH=BINARY` (rfc5524), `URL-PARTIAL` (rfc5550), `IMAPSIEVE` (rfc6785),
  `QUOTASET` and `QUOTA=RES-*` (rfc9208), `INPROGRESS` (rfc9585), `UIDONLY` (rfc9586),
  `LIST-METADATA` (rfc9590), `JMAPACCESS` (rfc9698), `MESSAGELIMIT` and `SAVELIMIT` (rfc9738)
  and `UIDBATCHES` (rfc10022). Other than `INPROGRESS`, MailKit doesn't use these extensions itself
  yet. Advertised values, such as the `MESSAGELIMIT` limit, can be read with `client.Capabilities.GetValues ("MESSAGELIMIT")`.
* Added support for the IMAP `INPROGRESS` extension (rfc9585), which allows servers to report the progress
  of long-running commands. Progress is reported via the new `OnProgress ()` callback on the fetch, store,
  copy, move and expunge request types:
  * `processed` and `total` are reported as-is from the server and may be `null` if the server does not
    know them. If both are `null`, the server has only indicated that the command is still in progress.
  * Progress is reported per command, so if an operation is split into multiple commands, the progress
    starts over for each subset of messages.
  * Added `ImapResponseCodeType.InProgress` and `InProgressResponseCode`. `INPROGRESS` response codes are
    not included in `ImapCommandException.ResponseCodes`.
* Added `ImapIdleSession`, created with `ImapClient.CreateIdleSession ()`, which waits for changes to the
  selected folder without having to manage the `IDLE` command manually:
  * `WaitForChanges ()`/`WaitForChangesAsync ()` return an `ImapIdleChanges` batch of events
    (`CountChangedIdleEvent`, `MessageExpungedIdleEvent`, `MessagesVanishedIdleEvent`,
    `MessageChangedIdleEvent` and `FolderStatusChangedIdleEvent`), and `ReadChangesAsync ()` returns
    the batches as an `IAsyncEnumerable<ImapIdleChanges>`.
  * The `IDLE` command is automatically re-issued before servers time it out, and bursts of events are
    coalesced into a single batch. If the server does not support `IDLE`, the session polls with `NOOP`.
  * Cancelling the `CancellationToken` ends the `IDLE` command gracefully, so the client stays connected
    and usable.
  * `ImapIdleOptions` controls the refresh interval, the polling interval and the coalescing delay.
* Added `ImapFeatures.IMAP4rev2` which can be used with `ImapClient.Enable ()` to enable IMAP4rev2 semantics
  on servers that advertise both `IMAP4rev1` and `IMAP4rev2` (rfc9051 Appendix A). Once enabled, `ImapClient`
  uses UTF-8 mailbox names and assumes the extensions implied by IMAP4rev2.
* Added `StatusItems.Deleted`, which updates the new `IMailFolder.DeletedCount` property (and emits the
  `DeletedCountChanged` event) with the number of messages marked `\Deleted`. This is only supported when
  IMAP4rev2 is in use or when the server advertises `QUOTA=RES-MESSAGE`.
* Added `StatusItems.DeletedStorage`, which updates the new `IMailFolder.DeletedStorageSize` property (and
  emits the `DeletedStorageSizeChanged` event) with the amount of storage, in kilobytes, that expunging the
  folder would reclaim. This is only supported when the server advertises `QUOTA=RES-STORAGE` (rfc9208).
* Added support for the rfc9208 `MAILBOX` and `ANNOTATION-STORAGE` quota resources via the new
  `FolderQuota.MailboxLimit`, `CurrentMailboxCount`, `AnnotationStorageLimit` and
  `CurrentAnnotationStorageSize` properties. All quota resources reported by the server (including
  unrecognized ones) are also available via the new `FolderQuota.Resources` dictionary of
  `FolderQuotaResource` values.
* Added `ProxyProtocolException (string, ProtocolErrorType)` and
  `ProxyProtocolException (string, ProtocolErrorType, Exception)` constructors.
* Added more context to SMTP exceptions to make it easier to diagnose why sending a message failed
  (issue [#1748](https://github.com/jstedfast/MailKit/issues/1748)):
  * Added a public `SmtpCommand` enum identifying the SMTP command (e.g. `MailFrom`, `RcptTo`, `Data`)
    that was being processed when an error occurred.
  * Added `SmtpCommandException.Command` and `SmtpCommandException.ResponseText` properties, along
    with new constructors that take an `SmtpCommand` and `SmtpResponse`.
  * Added `SmtpProtocolException.Command` and `SmtpProtocolException.LastResponse` properties. When
    commands are pipelined, `LastResponse` can be used to determine which of the queued commands the
    server responded to before the error occurred.
  * Added `SmtpServiceNotAuthenticatedException` with `Command`, `StatusCode` and `ResponseText`
    properties.
* `SmtpClient` now validates the sender and recipient addresses with MimeKit's
  `SmtpUtf8AddressValidator` whenever a message is sent using the `SMTPUTF8` extension. If an address
  is not valid, the new `SmtpUtf8AddressException` (which derives from `ArgumentException`) is thrown
  before any commands are sent. The exception's `Mailbox` and `Error` properties identify the address
  and why it was rejected. Only internationalized addresses are validated; ASCII addresses (including
  IDN-encoded `xn--` domains, the null reverse-path and `Postmaster`) are sent as-is.
* When sending with `SMTPUTF8`, `SmtpClient` now sends addresses exactly as parsed or set (IDN-encoded
  domains are no longer decoded). Without `SMTPUTF8`, domains are IDN-encoded. The `RCPT TO` and
  `ORCPT` addresses now follow the same per-message decision as `MAIL FROM`, and duplicate recipients
  are detected by comparing their IDN-encoded forms.

### Telemetry changes

The `error.type` attribute reported by the `mailkit.net.*.client.*` metrics is now more specific for
protocol and command errors. Dashboards or alerts that match on `protocol_error` or `command_error`
should be updated to also match the new values. SMTP command errors continue to report the numeric
SMTP status code (e.g. `550`), and all socket, cancellation and TLS values are unchanged.

| **Old value**    | **New value**         | **Condition**                                                          |
|:-----------------|:----------------------|:-----------------------------------------------------------------------|
| `protocol_error` | `response_ended`      | The server unexpectedly closed the connection.                         |
| `protocol_error` | `invalid_response`    | The server sent a response that could not be parsed.                   |
| `protocol_error` | `server_disconnected` | The server explicitly closed the connection (e.g. IMAP `BYE`).         |
| `protocol_error` | `response_too_large`  | The server sent a response that exceeded the client's limits.          |
| `protocol_error` | `protocol_error`      | Any other protocol error.                                              |
| `command_error`  | `rejected`            | The server rejected the command (e.g. IMAP `NO`, POP3 `-ERR`).         |
| `command_error`  | `invalid_command`     | The command was invalid or malformed (e.g. IMAP `BAD`).                |
| `command_error`  | `not_supported`       | The command or a parameter is not supported.                           |
| `command_error`  | `permission_denied`   | The client lacks permission to perform the operation.                  |
| `command_error`  | `not_found`           | The requested folder, message or other resource does not exist.        |
| `command_error`  | `already_exists`      | The resource being created already exists.                             |
| `command_error`  | `quota_exceeded`      | The operation would exceed a storage quota.                            |
| `command_error`  | `limit_exceeded`      | The operation would exceed a server-imposed limit.                     |
| `command_error`  | `in_use`              | The resource is in use or locked by another session.                   |
| `command_error`  | `temporary_failure`   | The server reported a temporary failure.                               |
| `command_error`  | `server_error`        | The server encountered an internal error.                              |
| `command_error`  | `command_error`       | Any other command error.                                               |

See [Telemetry.md](Telemetry.md) for the full list of `error.type` values.

### Bug Fixes

* Made client-side `MessageThreader` pruning and result construction non-recursive to prevent
  stack overflows from deeply nested message reference chains.
* Made IMAP `THREAD` parsing and `MessageSummary` body lookup and enumeration non-recursive
  to prevent stack overflows from deeply nested server responses.
* Flatten nested address groups into their outermost group when parsing IMAP envelopes and
  when using `Envelope.TryParse ()` or `Envelope.ToString ()`, avoiding recursive group
  notifications and serialization.
* Normalize invalid MIME types in IMAP body structures to `application/octet-stream`, using
  `text/plain` for text parts and `multipart/mixed` for multipart containers, while retaining
  parseable parameters.
* Made IMAP `BODY` and `BODYSTRUCTURE` parsing non-recursive to prevent stack overflows from
  deeply nested multipart bodies, embedded messages, and body-extension lists.
  `BodyPart.TryParse ()` and `BodyPart.ToString ()` also use non-recursive parsing and serialization
  for built-in body structures.
* Fixed `ImapStream.Flush ()` to always flush the underlying stream when data had been written to it.
  Previously, if `Write ()` had drained its internal buffer directly to the underlying stream,
  `Flush ()` would return without flushing the underlying stream, which could deadlock when the
  underlying stream did its own buffering.
* Fixed `SaslMechanismDigestMd5` to verify that the server supports the `"auth"` quality of protection
  before responding with `qop="auth"`. If the server's `qop` list does not include `"auth"`, authentication
  now fails with a `SaslException` (`SaslErrorCode.InvalidChallenge`). The `qop` list is now also parsed
  case-insensitively and tolerates whitespace around commas, as allowed by RFC 2831.
* Fixed `ImapFolder.Append (IList<IAppendRequest>)` to report aggregate progress when the server does not
  support `MULTIAPPEND`. The first request's `TransferProgress` now reports the progress of the entire
  batch, consistent with the `MULTIAPPEND` code path. Previously, each request's `TransferProgress` was
  used to report the progress of its own message.
* Fixed `ImapClient.Notify ()` to throw `InvalidOperationException` if an `ImapMailboxFilter.Mailboxes` or
  `ImapMailboxFilter.Subtree` filter contains folders that belong to a different `ImapClient`.
* Fixed the IMAP parent folder lookup to use the folder's encoded name (as sent by the server) rather than
  re-encoding the parent portion of the decoded `FullName`. Previously, folders with names using raw 8-bit
  characters, non-canonical modified UTF-7, or invalid modified UTF-7 could end up with a phantom
  `\NonExistent` parent folder instead of the real (cached) parent folder.
* Fixed `ImapClient` to use UTF-8 mailbox names (instead of modified UTF-7) when connected to an IMAP server
  that only advertises `IMAP4rev2` (i.e. not `IMAP4rev1`), as required by rfc9051. `ImapClient` now also sends
  non-ASCII strings as UTF-8 quoted strings and omits `CHARSET UTF-8` from `SEARCH` commands when connected to
  such servers.
* Fixed `ImapClient` to assume `STATUS=SIZE` support when connected to an IMAP4rev2-only server (since rfc9051
  folded it into the base protocol), allowing `StatusItems.Size` to be queried.
* Fixed `ImapFolder.Check ()` to send `NOOP` instead of `CHECK` when IMAP4rev2 is in use
  since rfc9051 removed the `CHECK` command.
* Fixed `Socks4Client` and `Socks5Client` to throw a `ProxyProtocolException` (with an `ErrorType` of
  `ProtocolErrorType.UnexpectedDisconnect`) if the proxy server disconnects in the middle of a reply.
  Previously, `Connect ()` and `ConnectAsync ()` would spin in an infinite loop.
* Fixed `ImapFolder.GetQuota ()` to preserve IMAP quota values larger than 32 bits (such as those
  reported by Gmail). Previously, these values were silently truncated to their lower 32 bits. Values
  larger than `long.MaxValue` are now clamped to `long.MaxValue`.
* Fixed `ImapFolder.SetQuota (null, null)` to send `SETQUOTA <root> ()` (which removes all limits).
  Previously, it sent a malformed `SETQUOTA <root> )` command.
* Fixed `ImapFolder` to correctly parse `QUOTA` responses with an empty list of resources.
* Fixed `Envelope.ToString ()` and `Envelope.TryParse ()` so that envelopes reliably round-trip:
  * `Date` values with fractional seconds, or with years earlier than 1000, are now serialized using the
    ISO 8601 round-trip format. Previously, the fractional seconds were lost and a year of `0001`
    became `2001`.
  * `MessageId` and `InReplyTo` values are now preserved exactly. This includes values that are
    already wrapped in angle brackets, values that contain spaces or multiple msg-ids, and `<>`.
  * Mailboxes without a domain (such as `fejj`) are now serialized with an empty domain instead of
    `"localhost"`. As a result, an address such as `root@localhost` now round-trips correctly.
    **Note:** a `"localhost"` domain in strings serialized by older versions of MailKit is now
    parsed literally, so a domain-less address that was serialized by an older version
    deserializes as `user@localhost`.
* Fixed `BodyPart.ToString ()` and `BodyPart.TryParse ()` so that body structures reliably round-trip:
  * `ContentLocation` is now serialized using `Uri.OriginalString`. Previously, `Uri.ToString ()`
    unescaped values such as `a%20b.png`, so they were dropped when parsed.
  * An empty `ContentLanguage` array is now preserved instead of becoming `null`.
  * The type of each deserialized part (`BodyPartBasic`, `BodyPartText` or `BodyPartMessage`) now
    matches the serialized part, regardless of its MIME type. For example, a `BodyPartBasic` with a
    `text/*` type, or a `BodyPartMessage` with a `message/global` type, now round-trips.
  * `BodyPart.TryParse ()` now returns `false` for invalid input instead of throwing an
    `ArgumentException`. Examples of invalid input are an invalid or duplicate parameter name, an
    invalid disposition, or a number that overflows.

## MailKit 4.18.1 (2026-09-27)

* Fixed telemetry duration histograms being 100x too large on Linux/macOS.
  (issue [#2020](https://github.com/jstedfast/MailKit/issues/2020))
* Bumped MimeKit dependency from 4.18.0 to 4.18.1.

## MailKit 4.18.0 (2026-09-13)

* Fixed SaslMechanismNativeNtlm on systems that need a multi-stage auth.
  (issue [#2007](https://github.com/jstedfast/MailKit/issues/2007))
* Added support for the IMAP PARTIAL extension (rfc9294) for paged SEARCH/SORT and FETCH commands.
  (issue [#1687](https://github.com/jstedfast/MailKit/issues/1687))
* Significantly improved IMAP performance by reusing internal buffers for building commands and
  reading responses.
* Fixed a few cases where IMAP did not properly use case-insenstive string comparisons when parsing
  some command responses. (issue [#2013](https://github.com/jstedfast/MailKit/issues/2013))
* Do not default the ImapClient connection to IMAP4rev2 unless it is the only supported protocol version.
  (issue [#2016](https://github.com/jstedfast/MailKit/issues/2016))
* Bumped System.Formats.Asn1 dependency from 8.0.1 to 10.0.0.
* Bumped MimeKit dependency from 4.17.0 to 4.18.0.

## MailKit 4.17.0 (2026-05-26)

* Updated nullability of ImapClient.Inbox (which will never return null).
  (issue [#1996](https://github.com/jstedfast/MailKit/issues/1996))
* Fixed IMAP's logic for ACL, LISTRIGHTS, MYRIGHTS, QUOTAROOT, QUOTA,
  and METADATA response parsers to properly handle []'s in the folder name.
  (issue [#2002](https://github.com/jstedfast/MailKit/issues/2002))
* Updated System.Threading.Tasks.Extensions to v4.6.3.
* Updated System.Formats.Asn1 to v10.0.0 (instead of 10.0.2) for .NET 10.
* Bumped MimeKit dependency to 4.17.0.
* Code quality improvements.

## MailKit 4.16.0 (2026-04-15)

* SECURITY: Fixed protocol streams to reset internal buffers after upgrading to SSL/TLS.
* Dispose of the RandomNumberGenerator used in RC4.GenerateKey().
  (issue [#1989](https://github.com/jstedfast/MailKit/issues/1989))
* Fixed calculation for number of needed bytes in SOCKS5 connect response.
  (issue [#1993](https://github.com/jstedfast/MailKit/issues/1993))
* Bumped MimeKit dependency to 4.16.0.

## MailKit 4.15.1 (2026-03-04)

* SECURITY: Bumped MimeKit to 4.15.1 for a security fix that prevents mailbox addresses from being allowed
  to contain CRLF sequences which can be used to inject SMTP commands in the SmtpClient when it sends
  `MAIL FROM` or `RCPT TO` commands.

## MailKit 4.15.0 (2026-02-15)

* Default the SmtpClient/Pop3Client/ImapClient.SslProtocols to the ServicePointManager.SecurityProtocol
  value in .NET Framework (net4x). (issue [#1952](https://github.com/jstedfast/MailKit/issues/1952))
* Added support for.NET 10.
* Marked IMailService.SslCipherAlgorithm, SslCipherStrength, SslHashAlgorithm, SslHashStrength,
  SslKeyExchangeAlgorithm, and SslKeyExchangeStrength as Obsolete in .NET 10 in favor of the
  IMailService.SslCipherSuite property (.NET 10 only).
* Bumped MimeKit dependency to 4.15.0.

## MailKit 4.14.1 (2025-10-13)

* Re-added NTLM to the list of mechanisms to try by default.
  (issue [#1953](https://github.com/jstedfast/MailKit/issues/1953))
* Fixed IMAP to treat '+' as a normal Atom token.
  (issue [#1956](https://github.com/jstedfast/MailKit/issues/1956))
* Added fallback logic for imap.strato.de if LIST doesn't return the INBOX.
  (issue [#1957](https://github.com/jstedfast/MailKit/issues/1957))

## MailKit 4.14.0 (2025-09-28)

* Updated MailService::GetSslClientAuthenticationOptions to be protected virtual.
  (issue [#1931](https://github.com/jstedfast/MailKit/issues/1931))
* Fixed initialization of SaslMechanism to lazily check if GSSAPI and/or NTLM are
  supported (natively) to avoid undesirable error messages appearing in dotnet logs
  on Linux systems. (issue [#1924](https://github.com/jstedfast/MailKit/issues/1924))
* Bumped MimeKit dependency to 4.14.0.

## MailKit 4.13.0 (2025-06-25)

* Fixed tokenization of IMAP atom tokens that start with '+'.
  (issue [#1914](https://github.com/jstedfast/MailKit/issues/1914))
* Fixed the Imap/Pop3/Smtp clients to no longer fallback to using the
  ServicePointManager.ServerCertificateValidationCallback method on .NET Core.
  (issue [#1925](https://github.com/jstedfast/MailKit/issues/1925))
* Bumped MimeKit dependency to 4.13.0.

## MailKit 4.12.1 (2025-05-17)

* Fixed authentication bugs introduced into 4.12.0 related to adding GSSAPI and native NTLM auth support
  which causes problems on Linux/Mac.
  (issue [#1910](https://github.com/jstedfast/MailKit/issues/1910))
  (issue [#1911](https://github.com/jstedfast/MailKit/issues/1911))
* Reverted System.Threading.Tasks.Extensions dependency back to 4.6.2.
* Reverted System.Formats.Asn1 dependency back to 8.0.1.

## MailKit 4.12.0 (2025-04-28)

* Added support for native NTLM auth (using .NET Core's NegotiateAuthentication API).
  This new class is called SaslMechanismNtlmNative and is the default NTLM mechanism
  used by MailKit clients on net8.0+.
* Added support for the GSSAPI SASL mechanism for net8.0+.
  (issue [#1249](https://github.com/jstedfast/MailKit/issues/1249))
* Fixed MailFolder.FirstUnread to be initialized to -1 to indicate unknown.
  (issue [#1898](https://github.com/jstedfast/MailKit/issues/1898))
* Added support for non-compliant keywords that begin with '\'.
  (issue [#1906](https://github.com/jstedfast/MailKit/issues/1906))
* Added SearchQuery.HasKeywords/NotKeywords() overloads that take params instead of IEnumerable&lt;string&gt;.
* Bumped System.Threading.Tasks.Extensions from 4.6.2 to 4.6.3.
* Bumped System.Formats.Asn1 from 8.0.1 to 8.0.2.
* Bumped MimeKit dependency to 4.12.0.

## MailKit 4.11.0 (2025-03-08)

* Default MailService.SslProtocols to SslProtocols.None which is what the dotnet SslStream team recommends.
  (As weird as it may seem, SslProtocols.None does not mean "don't support any SSL protocols", it means
  don't override the default system settings.)
* Bumped MimeKit dependency to 4.11.0.

## MailKit 4.10.0 (2025-01-26)

* Work around a QQMail/Yandex IMAP BODYSTRUCTURE response for empty multipart.
  (issue [#1861](https://github.com/jstedfast/MailKit/issues/1861))
* Added exception documentation for methods in IMailFolder.
  (issue [#1868](https://github.com/jstedfast/MailKit/issues/1868))
* Added IMailFolder.CanOpen property that checks IMailFolder.Attributes for NoSelect and NonExistent flags.
* Bumped MimeKit dependency to 4.10.0.

## MailKit 4.9.0 (2024-12-09)

* Added an IMAP work-around for mail.ru which sometimes sends integer tokens as decimals in its responses.
  (issue [#1838](https://github.com/jstedfast/MailKit/issues/1838))
* Added a workaround for GMail IMAP BODY responses that include multipart expressions without any children
  (e.g. `("ALTERNATIVE")`). (issue [#1841](https://github.com/jstedfast/MailKit/issues/1841))
* Fixed default system proxy to handle null credentials and check if the targetUri is bypassed.
  (issue [#1852](https://github.com/jstedfast/MailKit/issues/1852))
* Dropped support for net6.0 (Microsoft support ended Nov 12, 2024).
* Bumped System.Threading.Tasks.Extensions dependency to 4.6.0.
* Bumped MimeKit dependency to 4.9.0.

## MailKit 4.8.0 (2024-09-29)

* Added a UniqueIdRange.SortOrder property.
* Updated the protocol log help link for ProtocolExceptions.
  (issue [#1800](https://github.com/jstedfast/MailKit/issues/1800))
* Fix SmtpClient.Dispose() when telemetry is configured.
  (issue [#1816](https://github.com/jstedfast/MailKit/issues/1816))
* Added ProxyClient.SystemProxy as a convenience property that wraps
  the default system proxy (aka HttpClient.DefaultProxy) on net6.0+.

## MailKit 4.7.1 (2024-07-12)

* Fixed ImapClient and Pop3Client.Connect/Async() when OTEL is enabled.
  (issue [#1765](https://github.com/jstedfast/MailKit/issues/1765))
* Bumped MimeKit dependency to 4.7.1 to fix a denial of service security issue in the System.Formats.Asn1
  dependency.

## MailKit 4.7.0 (2024-06-29)

* Added Activity/Metrics for Imap/Pop3/SmtpClient.
  (issue [#1499](https://github.com/jstedfast/MailKit/issues/1499))
* Bumped MimeKit dependency to 4.7.0.

## MailKit 4.6.0 (2024-05-17)

* Swallow SMTP RSET exceptions. These obscure other Send/SendAsync exceptions. Fixes a regression
  introduced in 4.4.0. (issue [#1748](https://github.com/jstedfast/MailKit/issues/1748))
* Fixed ImapUtils.FormatInternalDate() to properly handle negative timezone offsets with non-zero minutes.
  (issue [#1743](https://github.com/jstedfast/MailKit/pull/1753))
* Bumped MimeKit dependency to 4.6.0.

## MailKit 4.5.0 (2024-04-13)

* Added a new SmtpClient.RequireTLS property to fix sending mail via Strato.de.
  (issue [#1737](https://github.com/jstedfast/MailKit/issues/1737))
* Fixed SmtpClient to track the most recent response from the SMTP server in order to include
  it in SmtpProtocolExceptions caused by unexpected server disconnects to provide more context.
  (issue [#1744](https://github.com/jstedfast/MailKit/issues/1744))
* Bumped MimeKit dependency to 4.5.0.

## MailKit 4.4.0 (2024-03-02)

* Added net8.0 targets
* Split more sync/async logic to reduce allocations made by async state machines when
  calling the synchronous public APIs instead of the async APIs.
  (issue [#1335](https://github.com/jstedfast/MailKit/issues/1335))
* Fixed logic for formatting IMAP FETCH HEADER.FIELDS.NOT corner case that was exposed by newly
  added unit tests.
* Fixed SmtpClient to disconnect during Authenticate/Async on socket errors.
* Fixed SmtpClient's re-EHLO logic to disconnect on errors.
* Added workaround for Zoho IMAP servers returning MODSEQ -1.
  (issue [#1686](https://github.com/jstedfast/MailKit/issues/1686))
* Added workaround for some IMAP servers that use () instead of NIL for an unset Content-Location header
  in the BODYSTRUCTURE response.
  (issue [#1700](https://github.com/jstedfast/MailKit/issues/1700))
* Fixed an issue in the Socket.ConnectAsync logic that could result in unhandled exceptions on the
  async thread if the ConnectAsync was cancelled.
  (issue [#1703](https://github.com/jstedfast/MailKit/issues/1703))
* Added work-around for Yandex IMAP GetBodyPart() response not including content.
  (issue [#1708](https://github.com/jstedfast/MailKit/issues/1708))
* Bumped MimeKit dependency to 4.4.0.

## MailKit 4.3.0 (2023-11-11)

* Fixed an ArgumentOutOfRangeException error in Fetch(int min, int max, ...) where min and max were greater
  than folder.Count. (issue [#1640](https://github.com/jstedfast/MailKit/issues/1640))
* Fixed parsing of IMAP FETCH (message/stream) responses with unsolicited FLAGS.
* Fixed support for the IMAP FILTERS extension. Previously this extension was not properly detected.
* When parsing IMAP CAPABILITIES, treat lone '+' tokens as atoms.
  (issue [#1654](https://github.com/jstedfast/MailKit/issues/1654))
* Bumped MimeKit dependency to 4.3.0.

## MailKit 4.2.0 (2023-09-02)

* Fixed a bug where the HttpProxyClient and HttpsProxyClient could end up reading the mail server greeting,
  causing a connection failure for the ImapClient/Pop3Client/SmtpClient.
  (issue [#1603](https://github.com/jstedfast/MailKit/issues/1603))
* Parse IMAP quota values as ulongs instead of uints for GMail compatibility.
  (issue [#1602](https://github.com/jstedfast/MailKit/issues/1602))
* Added support for decoding SMTP DATA to the SmtpDataFilter.
  (issue [#1607](https://github.com/jstedfast/MailKit/issues/1607))
* Added a Pop3Client.Size property. (issue [#1623](https://github.com/jstedfast/MailKit/issues/1623))
* Refactored more ImapClient commands to split sync/async implementations in order to improve
  performance and reduce GC pressure. (issue [#1335](https://github.com/jstedfast/MailKit/issues/1335))
* Added new IMailFolder.GetStream() methods that just take a uid/index and a BodyPart.
* Added IMailFolder.GetStream/Async() methods that just take a uid or index.
* Improved initial `List<IMessageSummary>` capacity estimation for `Fetch (IList<UniqueId>, ...)`.
* Fixed ByteArrayBuilder.TrimNewLine() to check array bounds properly.
  (issue [#1634](https://github.com/jstedfast/MailKit/issues/1634))
* Bumped MimeKit dependency to 4.2.0.

## MailKit 4.1.0 (2023-06-17)

* Fixed queueing logic for pipelining SMTP and POP3 commands.
  (issue [#1568](https://github.com/jstedfast/MailKit/issues/1568))
* Improve SslHandshakeException diagnostic messages.
  (issue [#1554](https://github.com/jstedfast/MailKit/issues/1554))
* Bumped System.Formats.Asn1 dependency to 7.0.0.
* Bumped MimeKit dependency to 4.1.0.

## MailKit 4.0.0 (2023-04-15)

* Marked the AccessRight and UniqueId structs as readonly.
* Fixed POP3 client logic to calculate the needed bytes before converting commands into into the output buffer.
* Ported to MimeKit v4.0 and BouncyCastle v2.1.1.

## MailKit 3.6.0 (2023-03-04)

* Decrement ImapFolder.Count when ImapClient receives an untagged EXPUNGE notification and emit a CountChanged event.
  (issue [#1509](https://github.com/jstedfast/MailKit/issues/1509))
* Avoid using the NAMESPACE command for Exchange 2003.
  (issue [#1512](https://github.com/jstedfast/MailKit/issues/1512))
* Added support for rfc8970 (IMAP4 Extension: Message Preview Generation).

## MailKit 3.5.0 (2023-01-27)

* Fixed bitmasking logic in SmtpClient.cs for deciding whether to use the BDAT command.
* Fixed HttpProxyClient to call GetConnectCommand() *before* connecting a socket to prevent memory leaks when
  connecting fails.
* Improved the IMAP BODYSTRUCTURE parser to better handle broken responses.
* Fixed bug in Envelope.Parse/TryParse when given `(NIL NIL "" "localhost")`
  (issue [#1471](https://github.com/jstedfast/MailKit/issues/1471))
* Fixed SMTP client logic to calculate the needed bytes before converting commands into into the output buffer.
  (issue [#1498](https://github.com/jstedfast/MailKit/issues/1498))
* Fixed SmtpClient to replace _'s with -'s in the default LocalDomain string (used in HELO/EHLO commands).
  (issue [#1501](https://github.com/jstedfast/MailKit/issues/1501))

## MailKit 3.4.3 (2022-11-25)

* Fixed potential memory leaks in Pop3Client.
* Reverted SMTP pipelining of the DATA command. (issue [#1459](https://github.com/jstedfast/MailKit/issues/1459))
* Fixed ImapFolder.Rename() to disallow renaming a folder to be a child of itself.
* Fixed SmtpStream.ReadResponse/Async() to handle buffers that do not contain a complete line.
  (issue [#1467](https://github.com/jstedfast/MailKit/issues/1467))

## MailKit 3.4.2 (2022-10-24)

* Fixed fetching of MessageSummaryItems.PreviewText if the octet count of the message body is 0.
  (issue [#1430](https://github.com/jstedfast/MailKit/issues/1430))
* Modified ImapFolder.Search(SearchOptions.None, query) work the same as ImapFolder.Search(query).
  (issue [#1437](https://github.com/jstedfast/MailKit/issues/1437))
* Improved performance of SmtpClient by reducing memory allocations and pipelining the DATA command when the PIPELINING
  extension is available.
* Refactored sync and async SmtpClient APIs such that the synchronous APIs no longer call methods marked with async in order
  to reduce AsyncMethodBuilder state machines/allocations.
* Modified SmtpClient to only send the ORCPT argument to RCPT TO if NOTIFY is specified.
* Improved performance of Pop3Client by reducing memory allocations.
* Refactored sync and async Pop3Client APIs such that the synchronous APIs no longer call methods marked with async in order
  to reduce AsyncMethodBuilder state machines/allocations.
* Improved IMAP's BODY/BODYSTRUCTURE parser to be able to scan ahead multiple tokens in order to better handle syntactically
  incorrect responses in a more graceful way.
  (issue [#1446](https://github.com/jstedfast/MailKit/issues/1446))
* Improved IMAP's ENVELOPE parser to handle ("Microsoft Exchange Server" NIL NIL ".MISSING-HOST-NAME.") in a more graceful way.
  (issue [#1451](https://github.com/jstedfast/MailKit/issues/1451))

## MailKit 3.4.1 (2022-09-12)

* Reverted the socket connection change to allow Socket.Connect() to do DNS lookups for us. Turns out, Socket.Connect()
  doesn't iterate over all returned IP addresses until it finds an IP address that it can successfully connect to
  for a given hostname which is what we need to do.

## MailKit 3.4.0 (2022-09-05)

* Fixed a bug that caused ImapFolder.Fetch/FetchAsync to throw TaskCanceledException instead of allowing
  the correct exception to bubble up. (issue [#1415](https://github.com/jstedfast/MailKit/issues/1415))
* Simplified socket connection logic to allow Socket.Connect() to do DNS lookups for us.
* Updated common mail server SSL certificates.
* Dropped net5.0 support.

## MailKit 3.3.0 (2022-06-11)

* Added work-around for IMAP BODYSTRUCTURE responses that have a NIL multipart body.
  (issue [#1393](https://github.com/jstedfast/MailKit/issues/1393))
* Considerably reduced memory overhead from compiler-generated async/await Tasks allocations in the IMAP
  implementation (mostly focused on FETCH commands/responses).
  (issue [#1335](https://github.com/jstedfast/MailKit/issues/1335))
* Optimized FETCH response processing for the common case where FETCH responses are returned in sorted order.
* Fixed the IMAP Literal string reader to use UTF-8 with fallback to iso-8859-1 (previously just used iso-8859-1).
* Modified the IMAP ENVELOPE parser to combine ENVELOPE mailbox tokens if there are more than 4.
  (issue [#1369](https://github.com/jstedfast/MailKit/issues/1369))
* Prevent TypeLoadExceptions in the SmtpClient static .ctor by catching NotSupportedExceptions thrown by
  IPGlobalProperties.GetIPGlobalProperties() on platforms like WASM.
  (issue [#1381](https://github.com/jstedfast/MailKit/issues/1381))
* Updated Google, GMX, and Yahoo! Mail SSL certificates.
* Dropped support for net452 and net461.
* Added support for net462.

## MailKit 3.2.0 (2022-03-26)

* Do not use ApplicationProtocols with SSL. (issue [#1352](https://github.com/jstedfast/MailKit/issues/1352))
* Updated GMail, Yahoo, and Outlook.com certificates.
* Lazy-initialize MessageSummary.Keywords. This reduces memory usage when the client isn't requesting Flags/Keywords.
* Hard-cache some IMAP FETCH-related tokens in order to relieve GC pressure for commands like FETCH where there can
  be a LOT of responses containing the same tokens over and over again.
* Converted some IMAP async Task methods to use ValueTask to reduce GC pressure.
* Reduced string allocations in the IMAP logic by avoiding use of ToUpperInvariant().
* Added non-async implementations for ImapStream APIs to be used by the synchronous public APIs to avoid some async overhead.
* Reduce MemoryStream (and thus byte[]) allocations by using a new ByteArrayBuilder.
* Rewrote the IMAP CAPABILITY parser to avoid allocating strings.
* Fixed some cases where IMAP NIL tokens were not compared case insensitively.
* Always include the VERSION block in NTLM messages. (issue [#1340](https://github.com/jstedfast/MailKit/issues/1340))
* Target .NET Framework v4.6.1 instead of v4.6 to match the changes in MimeKit.
* Capture the Socket timeout value in Read/WriteAsync() to have it in case of exceptions.
  (issue [#1327](https://github.com/jstedfast/MailKit/issues/1327))

## MailKit 3.1.1 (2022-01-30)

* Reduced string allocations in Pop3Engine's capability parser.
* Updated GMail and Outlook.com SSL certificates.
* Modified SmtpClient to try and use the system hostname in EHLO/HELO commands.
  (issue [#1314](https://github.com/jstedfast/MailKit/issues/1314))

## MailKit 3.1.0 (2022-01-14)

* Fixed NTLM to always prefer the supplied domain over the TargetName or TargetInfo.DomainName.
  (issue [#582](https://github.com/jstedfast/MailKit/issues/582))
* Updated GMail and Outlook.com SSL certificate info.
* Added a new SslCipherSuite property to each client that allows developers to get information
  about the SSL/TLS cipher suite that was negotiated with the server.
  (pull [#1312](https://github.com/jstedfast/MailKit/pull/1312))
* Reduced string allocations in SmtpClient's EHLO capability parsing logic.
* Default ProtocolLogger.RedactSecrets to true for added added security.
* Added work-around for parsing malformed GMail ENVELOPE responses that reverse the name and address components
  of the Sender address. (pull [#1319](https://github.com/jstedfast/MailKit/pull/1319))
* Added net6.0 to the list of TargetFrameworks.

## MailKit 3.0.0 (2021-12-11)

* Removed APIs marked as \[Obsolete\] in 2.x.
* Simplify Fetch()/FetchAsync() APIs by using a new IFetchRequest parameter instead. Made previous APIs into
  extension methods to aid in porting from 2.x.
* Replaced Add/Remove/SetFlags() APIs with Store()/StoreAsync() and simplified the APIs by using a new
  IStoreFlagsRequest parameter. Made previous APIs into extension methods to aid in porting from 2.x.
* Replaced Add/Remove/SetLabels() APIs with Store()/StoreAsync() and simplified the APIs by using a new
  IStoreLabelsRequest parameter. Made previous APIs into extension methods to aid in porting from 2.x.
* Simplify Append()/AppendAsync() APIs by using a new IAppendRequest parameter instead. Made previous APIs into
  extension methods to aid in porting from 2.x.
* Simplify Replace()/ReplaceAsync() APIs by using a new IReplaceRequest parameter instead. Made previous APIs into
  extension methods to aid in porting from 2.x.
* Updated SmtpClient.Send()/SendAsync() methods to return a string.
  (issue [#1161](https://github.com/jstedfast/MailKit/issues/1161))
* Added support for the SCRAM-SHA*-PLUS SASL mechanisms.
  (issue [#950](https://github.com/jstedfast/MailKit/issues/950))
* Added authzid support for SCRAM SASL mechanisms.
* Added support for the ANONYMOUS SASL mechanism.
* Added support for an HttpsProxyClient. (issue [#1251](https://github.com/jstedfast/MailKit/issues/1251))
* Added AcceptedKeywords and PermanentKeywords to IMailFolder.
  (issue [#1256](https://github.com/jstedfast/MailKit/issues/1256))
* Rewrote NTLM support based on official specs. Now supports channel-binding and using the default system credentials.
* Modified ImapFolder.Fetch(int, int, ...) to shortcut if ImapFolder.Count == 0.
* Updated SmtpClient to append an ORCPT arg to RCPT TO commands and to hex-encode the ENVID parameter value.
* Improved/simplified logic for ranking SASL authentication mechanisms for each client.
* Added SaslMechanism.ChallengeAsync() to facilitate future SASL mechanisms that may need to make network requests
  such as Kerberos/GSSAPI and perhaps even future/custom OAuth2 implementations.
* Always set SearchResults.Count/Min/Max properties if we can.
* Throw TimeoutException is case of a network time out.
  (issue [#1269](https://github.com/jstedfast/MailKit/issues/1269))
* Fixed parsing of IMAP flag lists to handle lowercase flag names.
  (issue [#1277](https://github.com/jstedfast/MailKit/issues/1277))
* Use OrdinalIgnoreCase when comparing "EARLIER" atom token.
* Avoid unnecessary string copies. (issue [#1292](https://github.com/jstedfast/MailKit/pull/1292))
* Drop support for .NET 4.5 and replace it with .NET 4.5.2
* Simplified event emissions based on EXISTS and EXPUNGED notifications. A CountChanged event is now *always*
  emitted when the server sends an EXISTS notification.
  (issue [#1288](https://github.com/jstedfast/MailKit/issues/1288))

## MailKit 2.15.0 (2021-08-18)

* Use DebugType=full for .NET Framework v4.x. (issue [#1239](https://github.com/jstedfast/MailKit/issues/1239))
* Updated GMail SSL certificate serial numbers and fingerprints.
* Small NTLM code improvements.

## MailKit 2.14.0 (2021-07-28)

* Added support for logging timestamps in the `ProtocolLogger` (see the `LogTimestamps` and `TimestampFormat`
  properties on `ProtocolLogger`).
* Added support for automatically redacting user credentials in protocol logs. To enable this, set the
  `ProtocolLogger.RedactSecrets` property to `true`. (issue [#1174](https://github.com/jstedfast/MailKit/issues/1174))
* Added the GetMessageSizeAsync() method to the IMailSpool interface.
  (issue [#1233](https://github.com/jstedfast/MailKit/issues/1233))
* Added a work-around to the IMAP INTERNALDATE parser to handle invalid dates such as "00-Jan-0000 00:00:00 +0000"
  which appears in Domino IMAP server responses, likely when the INTERNALDATE value is uninitialized in the database.
  (issue [#1236](https://github.com/jstedfast/MailKit/issues/1236))
* Make sure to dispose X509Certificates in .NET >= 4.6.
* Re-added NTLM as one of the default supported SASL mechanisms.
* Updated GMail SSL certificate serial numbers and fingerprints.

## MailKit 2.13.0 (2021-06-12)

* Added new properties to all clients to get SSL cipher/hash/protocol/key-exchange info.
  (issue [#1175](https://github.com/jstedfast/MailKit/issues/1175))
* Added support for GMail's WEBALERT resp-code.
  (issue [#1214](https://github.com/jstedfast/MailKit/issues/1214))
* Updated GMail SSL certificate serial numbers and fingerprints.

## MailKit 2.12.0 (2021-05-12)

* Fixed the .NET 5.0 build to include .NET 5.0-specific features. Previous releases incorrectly used
  #if NET50 instead of #if NET5_0. (issue [#1140](https://github.com/jstedfast/MailKit/issues/1140))
* Added support for NETStandard 2.1. (issue [#1181](https://github.com/jstedfast/MailKit/issues/1181))
* .NETStandard 2.1 and .NET 5.0 versions of MailKit now use the newer SslStream.AuthenticateAsClientAsync()
  methods that take SslClientAuthenticationOptions and CancellationToken arguments. In theory, this should
  make upgrading a TCP/IP connection to SSL/TLS cancellable. Older .NET frameworks remain uncancellable for
  this operation.
* Fixed a NullReferenceException bug in the NTLM SASL mechanism logic.
* Updated hard-coded SSL certificate serial numbers and fingerprints for common mail servers.

## MailKit 2.11.1 (2021-03-16)

* Added work-around for IMAP servers that do not correctly handle the ESEARCH `RETURN ()` syntax
  the same as `RETURN (ALL)`. (issue [#1177](https://github.com/jstedfast/MailKit/issues/1177))

## MailKit 2.11.0 (2021-03-12)

* Handle BAD responses to the NAMESPACE command for Exchange.
  (issue [#1135](https://github.com/jstedfast/MailKit/issues/1135))
* Added support for configuring SSL/TLS cipher algorithms (only available in the .NET 5.0 API).
  (issue [#1140](https://github.com/jstedfast/MailKit/issues/1140))
* Updated GMail and Yahoo! Mail SSL certificate info.
* Protect against NREs in NTLM authentication of no OSVersion is set.
  (issue [#1148](https://github.com/jstedfast/MailKit/issues/1148))
* Added work-around for hMailServer bug that doesn't accept seq-ranges in descending order.
  (issue [#1150](https://github.com/jstedfast/MailKit/issues/1150))
* Properly escape IPv6 addresses for Uri in order to allow Connect/Async methods to work with IPv6 addresses.
  (issue [#1165](https://github.com/jstedfast/MailKit/issues/1165))
* Added IsEncrypted and IsSigned properties to IMailService.
  (issue [#1175](https://github.com/jstedfast/MailKit/issues/1175))

## MailKit 2.10.1 (2021-01-02)

* A few NTLM improvements that I hope are correct.

## MailKit 2.10.0 (2020-11-20)

* Don't enable support for TLS v1.1 by default anymore.
  (issue [#1077](https://github.com/jstedfast/MailKit/issues/1077))
* Added support for the SCRAM-SHA-512 SASL mechanism.
  (issue [#1097](https://github.com/jstedfast/MailKit/issues/1097))
* Added support for the OAUTHBEARER SASL mechanism.
* Updated SSL certificate info for the common mail servers (GMail, outlook.com, Yahoo! Mail, etc).
* Improved the SslHandshakeException error message to report common mistakes like trying to initiate
  an SSL connection on a non-SSL port.
* Improved IMAP's "Unexpected token" exception messages a bit
* Updated code to use ArrayPools from System.Buffers.

## MailKit 2.9.0 (2020-09-12)

* Refactored Connect/ConnectAsync() logic to set timeouts *before* calling SslStream.AuthenticateAsClient()
  when connecting to an SSL-wrapped service.
  (issue [#1059](https://github.com/jstedfast/MailKit/issues/1059))
* Hardcode the value of SslProtocols.Tls13 for frameworks that do not support it and add it to the
  client's default SslProtocols. This adds TLS v1.3 support, by default, for apps using .NETStandard2.0
  where the app project is built against a version of .NETCore that supports TLS v1.3.
  (issue [#1058](https://github.com/jstedfast/MailKit/issues/1058))
* Initialize IMAP SearchResults with the UIDVALIDITY value.
  (issue [#1060](https://github.com/jstedfast/MailKit/issues/1060))
* Make sure the ImapStream is not null (can be null if user calls Disconnect() causing IDLE to abort).
  (issue [#1025](https://github.com/jstedfast/MailKit/issues/1025))
* Case-insensitively match IMAP folder attribute flags (e.g. \HasNoChildren and \NoSelect).
* Added support for the IMAP SAVEDATE extension.
* Added support for detecting SMTP's REQUIRETLS extension.

## MailKit 2.8.0 (2020-07-11)

* Make sure to use the InvariantCulture when converting port values to a string.
  (issue [#1040](https://github.com/jstedfast/MailKit/issues/1040))
* Fixed other instances of string formatting for integer values to always use
  CultureInfo.InvariantCulture.
* Added a work-around for broken IMAP servers that allow NIL message flags.
  (issue [#1042](https://github.com/jstedfast/MailKit/issues/1042))

## MailKit 2.7.0 (2020-05-30)

* Added a MessageSummary.Folder property and MessageThread.Message property
  to allow developers to thread messages from multiple IMAP folders and be
  able to figure out which folder each message belongs to.
* Added a work-around for IMAP servers that send a UIDNEXT response with a
  value of '0'. (issue [#1010](https://github.com/jstedfast/MailKit/issues/1010))
* Added an IMailFolder.Supports(FolderFeature) method so that developers can check
  whether a feature is supported by the folder without needing a reference to the
  corresponding ImapClient object in order to check the Capabilities.
* Fixed the HTTP proxy client to accept "200 OK" with an empty body as a successful
  connection. (issue [#1015](https://github.com/jstedfast/MailKit/issues/1015))
* Fixed the SOCKS5 proxy client to correctly send an authentication request.
  (issue [#1019](https://github.com/jstedfast/MailKit/issues/1019))
* Added support for customizable ProtocolLogger client/server prefixes.
  (issue [#1024](https://github.com/jstedfast/MailKit/issues/1024))
* Fixed an NRE in SslHandshakeException.Create() when running on Mono/Linux.
* Modified the SmtpClient to take advantage of the SMTPUTF8 extension for the
  `MAIL FROM` and `RCPT TO` commands even if a `options.International` is not
  explicitly set to `true` if any of the mailbox addresses are international
  addresses.
  (issue [#1026](https://github.com/jstedfast/MailKit/issues/1026))
* Added support for a new Important SpecialFolder ([rfc8457](https://tools.ietf.org/html/rfc8457)).
* Added support for the IMAP REPLACE extension ([rfc8508](https://tools.ietf.org/html/rfc8508)).
* NuGet packages now include the portable pdb's.

## MailKit 2.6.0 (2020-04-03)

* Properly handle connection drops in SmtpClient.NoOp() and NoOpAsync()
  methods.
* Improved default SSL certificate validation logic to be more secure
  and to recognize the most commonly used mail servers even if their
  Root CA Certificates are not available on the system.
* SslHandshakeException's Message has been improved to be based on the
  errors reported in the ServerCertificateValidationCallback and also
  now has 2 new X509Certificate properties which represent the
  ServerCertificate and the RootCertificateAuthority in order to help
  developers diagnose problems.
  (issue [#1002](https://github.com/jstedfast/MailKit/issues/1002))
* Improved the IMAP PreviewText to extract text from HTML bodies.
  (issue [#1001](https://github.com/jstedfast/MailKit/issues/1001))
* Renamed MessageSummaryItems.Id to MessageSummaryItems.EmailId to
  better map to the property name used in the IMAP OBJECTID
  specification.
* Updated NetworkStream.ReadAsync() and WriteAsync() methods to make use of
  timeouts. (issue [#827](https://github.com/jstedfast/MailKit/issues/827))

## MailKit 2.5.2 (2020-03-14)

* Added work-around for ENVELOPE responses with a NIL address token in an address-list.
  (issue [#991](https://github.com/jstedfast/MailKit/issues/991))

## MailKit 2.5.1 (2020-02-15)

* Fixed the IMAP ENVELOPE parser to have a more lenient fallback if it fails to be able to
  parse the Message-Id token value.
  (issue [#976](https://github.com/jstedfast/MailKit/issues/976))
* Fixed MailService.DefaultServerCertificateValidationCallback() to compare certificates by
  their hashes rather than via Object.Equals().
  (issue [#977](https://github.com/jstedfast/MailKit/issues/977))
* Added work-around for IMAP servers that send `-1` as a line count or octet count in the
  BODYSTRUCTURE response.

## MailKit 2.5.0 (2020-01-18)

* Ignore NIL tokens in the body-fld-lang token list.
  (issue [#953](https://github.com/jstedfast/MailKit/issues/953))
* Added logic to handle unexpected `<CR><LF>` in untagged FETCH responses.
  (issue [#954](https://github.com/jstedfast/MailKit/issues/954))
* Added a way to override SmtpClient's preference for using BDAT vs DATA
  via a new PreferSendAsBinaryData virtual property.
* Update SslHandshakeException message to mention the possibility of SSL/TLS
  version mismatch.
  (issue [#957](https://github.com/jstedfast/MailKit/issues/957))
* Fixed ImapFolder.GetStreamsAsync() to use an async callback delegate.
  (issue [#958](https://github.com/jstedfast/MailKit/issues/958))
* Added protocol-specific interfaces that inherit from IMailFolder,
  IMailStore, etc.
  (issue [#960](https://github.com/jstedfast/MailKit/issues/960))
* Maintain the STARTTLS capability bit flag after a STARTTLS command.
* Don't send the optional ANNOTATE parameter to SELECT/EXAMINE for
  SUN IMAP servers (such as Apple's IMAP servers).
  (issue [#970](https://github.com/jstedfast/MailKit/issues/970))

Note: Developers using ImapFolder.GetStreamsAsync() will need to update their code as
this release breaks API/ABI.

## MailKit 2.4.1 (2019-11-10)

* Don't use PublicSign on non-Windows NT machines when building.
* Work-around broken BODYSTRUCTUREs with `()` as a message/rfc822 body token.
  (issue [#944](https://github.com/jstedfast/MailKit/issues/944))
* Added work-around for an Exchange bug that forgets to quote folder names containing tabs.
  (issue [#945](https://github.com/jstedfast/MailKit/issues/945))
* Moved the SmtpDataFilter into the public API and updated the FAQ to show how to
  use it when writing messages into an IIS "pickup directory".
  (issue [#948](https://github.com/jstedfast/MailKit/issues/948))

## MailKit 2.4.0 (2019-11-02)

* Added work-around for IMAP ENVELOPE responses that do not include an In-Reply-To token.
  (issue [#932](https://github.com/jstedfast/MailKit/issues/932))
* Dropped support for WindowsPhone/Universal v8.1.
* Added a net48 assembly to the NuGet package which supports TLS v1.3.
* Added work-around for Yandex IMAP servers to disconnect immediately upon `* BYE`.
  (issue [#938](https://github.com/jstedfast/MailKit/issues/938))
* Fixed ImapClient.Idle() and IdleAsync().
  (issue [#942](https://github.com/jstedfast/MailKit/issues/942))
* Added work-around for Lotus Domino where it adds extra ()'s around some FETCH items.
  (issue [#943](https://github.com/jstedfast/MailKit/issues/943))

## MailKit 2.3.2 (2019-10-12)

* Fixed trimming delimiters from the end of IMAP folder names.
* Fixed fetching of IMAP PreviewText when message bodies do not contain any text parts.
* Fixed Pop3Client to never emit Authenticated events w/ null messages.
* Dropped SslProtocols.Tls (aka TLSv1.0) from the default SslProtocols used by IMAP, POP3
  and SMTP clients. To override this behavior, use the client.SslProtocols property
  to set the preferred SslProtocol(s).
* Fixed ImapFolder.Search(string query) to properly encode the query string when the query
  contains unicode characters.
* If an IMAP SEARCH fails due to BADCHARSET, retry the search query after flattening the
  query strings into US-ASCII. This *may* fix issues such as
  issue [#808](https://github.com/jstedfast/MailKit/issues/808).
* Added work-arounds for Exchange IMAP bugs causing it to send mal-formed body-fld-dsp
  parameters. (issue [#919](https://github.com/jstedfast/MailKit/issues/919))
* Go back to only using the BDAT command when the user is sending BINARYMIME in the SmtpClient.
  (issue [#921](https://github.com/jstedfast/MailKit/issues/921))

## MailKit 2.3.1 (2019-09-08)

* Fixed SmtpClient.Send*() to make sure never to add an extra CRLF sequence to the end of
  messages when sending via the DATA command.
  (issue [#895](https://github.com/jstedfast/MailKit/issues/895))
* Added assemblies for net46 and net47 to the NuGet package.

## MailKit 2.3.0 (2019-08-24)

* Improved the default SSL/TLS certificate validation logic.
* Improved exception messages for the POP3 LIST and STAT commands.
* Modified Pop3Client to accept negative values for the 'octets' value in the STAT response.
  (issue [#872](https://github.com/jstedfast/MailKit/issues/872))
* Added work-around for IMAP BODYSTRUCTURE responses that treat multiparts as basic parts.
  (issue [#878](https://github.com/jstedfast/MailKit/issues/878))
* Added check to make sure that MD5 is supported by the runtime and automatically disable
  support for CRAM-MD5 and DIGEST-MD5 SASL mechanisms when MD5 is not supported.
* Added a Stream property to ProtocolLogger.
* Fixed fetching of PreviewText items if the body's ContentTransferEncoding is NIL.
  (issue [#881](https://github.com/jstedfast/MailKit/issues/881))
* Improved processing of pipelined SMTP commands to provide better exception messages.
  (issue [#883](https://github.com/jstedfast/MailKit/issues/883))
* Modified SmtpClient.Send*() to not call MimeMessage.Prepare() if any DKIM or ARC headers
  are present in order to avoid the potential risk of altering the message and breaking
  the signatures within those headers.
* Added SmtpClient.SendCommand() and SendCommandAsync() to allow custom subclasses the
  ability to send custom commands to the SMTP server.
  (issue [#891](https://github.com/jstedfast/MailKit/issues/891))
* Allow SmtpClient subclasses to override message preparation by overriding a new
  SmtpClient.Prepare() method.
  (issue [#891](https://github.com/jstedfast/MailKit/issues/891))
* Improved ImapFolder's ModSeqChanged event to set the UniqueId property if available
  in unsolicited FETCH notifications including a MODSEQ and UID value.
* Fixed the IMAP client logic to properly handle lower or mixed case IMAP tokens.
  (issue [#893](https://github.com/jstedfast/MailKit/issues/893))
* Added support for IMAP's ANNOTATE-EXPERIMENT-1 extension.
  (issue [#818](https://github.com/jstedfast/MailKit/issues/818))
* Always use the SMTP BDAT command instead of DATA if CHUNKING is supported.
  (issue [#896](https://github.com/jstedfast/MailKit/issues/896))
* Improved SmtpClient to include a SIZE= parameter in the MAIL FROM command if the
  SIZE extension is supported. Progress reporting will now always have the expected
  message size available as well.

## MailKit 2.2.0 (2019-06-11)

* Optimized MailKit's logic for breaking apart long IMAP commands for
  GMail, Dovecot, and Yahoo! Mail.
* Fixed the IMAP stream tokenizer to properly handle UTF8 atom tokens.
  (issue [#859](https://github.com/jstedfast/MailKit/issues/859))
* Fixed IMAP search code to always handle untagged SEARCH responses even when
  the response SHOULD be an untagged ESEARCH response.
  (issue [#863](https://github.com/jstedfast/MailKit/issues/863))
* Replaced SearchQuery.SentAfter with SentSince to be more consistent with IMAP
  terminology.

## MailKit 2.1.5 (2019-05-13)

* Bumped the System.Net.Security dependency for security fixes (CVE-2017-0249).
* Reduced explicit nuget dependencies.
* Added a work-around for Microsoft Exchange IMAP servers that sometimes erroneously
  respond with unneeded continuation responses.
  (issue [#852](https://github.com/jstedfast/MailKit/issues/852))
* Fixed the ImapClient to Stop looping over SASL mechanisms if the server disconnects us.
  (issue [#851](https://github.com/jstedfast/MailKit/issues/851))
* Added support for HTTP proxies. (issue [#847](https://github.com/jstedfast/MailKit/issues/847))
* Fixed IMAP to properly handle EXPUNGE notifications during a FETCH request.
  (issue [#850](https://github.com/jstedfast/MailKit/issues/850))

## MailKit 2.1.4 (2019-04-13)

* Fixed ImapUtils.GetUniqueHeaders() to accept all valid header field name characters.
  (issue [#806](https://github.com/jstedfast/MailKit/issues/806))
* Catch all exceptions thrown in IdleComplete().
  (issue [#825](https://github.com/jstedfast/MailKit/issues/825))
* Improved cancellability of IMAP, POP3 and SMTP clients when sending commands to the server.
  (issue [#827](https://github.com/jstedfast/MailKit/issues/827))
* Break apart IMAP commands with really long uid-sets.
  (issue [#834](https://github.com/jstedfast/MailKit/issues/834))
* Rewrote Connect logic to use Socket.Connect (IPAddress, int) instead of Connect (string, int)
  in an attempt to fix [StackOverflow 87117](https://stackoverflow.com/q/55382267/87117)
* Fixed SmtpStream.ReadAheadAsync() to preserve remaining input.
  (issue [#842](https://github.com/jstedfast/MailKit/issues/842))

## MailKit 2.1.3 (2019-02-24)

* Fixed IMAP GetFolder() methods to match LIST responses case-insensitively.
  (issue [#803](https://github.com/jstedfast/MailKit/issues/803))
* Added a work-around to SmtpClient for a .NET 4.5.2 bug on Windows 7 SP1.
  (issue [#814](https://github.com/jstedfast/MailKit/issues/814))
* Added DeliveryStatusNotificationType and a property to SmtpClient to allow
  developers to specify the `RET` parameter value to the `MAIL FROM` command.
* Fixed a number of locations in the code to clear password buffers after using
  them.
* SmtpClient.Send() and SendAsync() methods that accept a FormatOptions argument
  will no longer hide Bcc, Resent-Bcc, nor Content-Length headers when uploading
  the raw message to the SMTP server. It is now up to callers to add these values
  to their custom FormatOptions.HiddenHeaders property.
  (issue [#360](https://github.com/jstedfast/MailKit/issues/360))

## MailKit 2.1.2 (2018-12-30)

* Fixed a bug in SmtpDataFilter. (issue [#788](https://github.com/jstedfast/MailKit/issues/788))
* Fixed ImapFolder.Sort() to always return the UIDs in the correct order.
  (issue [#789](https://github.com/jstedfast/MailKit/issues/789))
* Fixed *Client.ConnectAsync() to more reliably abort when the cancellation token is cancelled.
  (issue [#798](https://github.com/jstedfast/MailKit/issues/798))

## MailKit 2.1.1 (2018-12-16)

* Fixed ImapFolder.CopyTo() and ImapFolder.MoveTo() for IMAP servers that do not support UIDPLUS.
  (issue [#787](https://github.com/jstedfast/MailKit/issues/787))
* Fixed ImapClient.Connect() to capture authenticated state *before* calling OnConnected() so that
  developers that call Authenticate() inside of the Connected event handler do not receive 2 Authenticated
  events. (issue [#784](https://github.com/jstedfast/MailKit/issues/784))

## MailKit 2.1.0 (2018-12-01)

* A number of fixes to bugs exposed in new unit tests for NTLM authentication.
* Made SmtpClient, Pop3Client, and ImapClient's Connect() methods truly cancellable as well
  as made the underlying socket.Connect() call adhere to any specified client.Timeout value.
* Added support for connecting via a SOCKS4, SOCKS4a, or SOCKS5 proxy server.
* Fixed ImapClient's OnAuthenticated() method to protect against throwing an ArgumentNullException
  when trying to emit the Authenticated event if the server did not supply any resp-code-text in
  the OK response to the AUTHENTICATE command. (issue [#774](https://github.com/jstedfast/MailKit/issues/774))
* Modified ImapFolder.Create() to handle [ALREADYEXISTS] resp-codes.
* Fixed ImapFolder.Create() for GMail when the isMessageFolder parameter is false (GMail doesn't handle
  it when the client attempts to create a folder ending with a directory separator).
* Optimized ImapFolder's fallback for UID COPY command when UIDPLUS is not supported.
* Reduced string allocations in the Connect(Uri) wrapper.
* Added new ConnectedEventArgs and DisconnectedEventArgs that are used with the Connected and
  Disconnected events to provide developers with even more useful information about what
  server, port and SecureSocketOptions were used when connecting the client.
* Fixed SmtpClient to immediately throw stream reading exceptions instead of ignoring them.
  (issue [#776](https://github.com/jstedfast/MailKit/issues/776))
* Fixed ImapClient.GetFoldersAsync() to call ImapFolder.StatusAsync() instead of Status()
  when StatusItems are specified.
* Changed ImapFolder.GetSubfolders() to return IList&lt;IMailFolder&gt; instead of IEnumerable&lt;IMailFolder&gt;.
* Fixed ImapClient's NAMESPACE parser - it had Shared and Other namespace ordering reversed.
* Fixed ImapFolder.Create() (for special-use) to only use unique uses if any were specified multiple times.
* Modified ImapFolder.Open() to allow devs to re-Open() a folder with the same access in case they
  need to do this to work around an IMAP server bug(?).
* Fixed adding/removing/setting of GMail labels to use UTF-8 when enabled.
* Added support for the IMAP STATUS=SIZE extension which now provides a ImapFolder.Size property
  that specifies how large a folder is (in bytes). Clients can request this information using the
  StatusItems.Size enum with either ImapFolder.GetSubfolders() or ImapFolder.Status().
* Added support for the IMAP OBJECTID extension. ImapFolder and IMessageSummary now both have
  an Id property which is a globally unique identifier. IMessageSummary also now has a ThreadId
  property which is a unique identifier for the message thread/conversation that the message
  belongs to. This information can be retrieved for ImapFolders using ImapFolder.Status() with the
  new StatusItems.MailboxId enum value. The IMessageSummary.Id and ThreadId properties have
  the corresponding MessageSummaryItems enum values of Id and ThreadId, respectively.
* Added another work-around for bad GMail IMAP BODYSTRUCTURE responses.
  (issue [#777](https://github.com/jstedfast/MailKit/issues/777))
* Fixed all integer TryParse methods to use NumberStyles.None and CultureInfo.InvariantCulture.
* Added Connect() and ConnectAsync() overloads which accept a Stream instead of a Socket.
* All ImapFolder.MessageFlagsChanged, ModSeqChanged, and LabelsChanged events will now also be
  followed by a MessageSummaryFetched event containing the combined information of those events.
* Added support for IMAP's NOTIFY extension. Many thanks to [Steffen Kieß](https://github.com/steffen-kiess)
  for getting the ball rolling on this feature by implementing the necessary ImapEvent, ImapEventGroup,
  and ImapMailboxFilter classes as well as the initial support.

API Changes Since 2.0.x:

* Obsoleted SearchQuery.HasCustomFlags() and SearchQuery.DoesNotHaveCustomFlags(). These are
  now SearchQuery.HasKeywords() and SearchQuery.NotKeywords(), respectively.
* Obsoleted SearchQuery.DoesNotHaveFlags() in favor of SearchQuery.NotFlags().
* Obsoleted the IMessageSummary.UserFlags property in favor of IMessageSummary.Keywords.
* Obsoleted the MessageFlagsChangedEventArgs.UserFlags property in favor of
  MessageFlagsChangedEventArgs.Keywords.
* All IMailFolder.Fetch and IMailFolder.FetchAsync methods that took a HashSet&lt;string&gt; userFlags
  argument now take an IEnumerable&lt;string&gt; keywords argument. Note: this only affects you if your
  code used named method parameters (e.g. userFlags: myUserFlags).

## MailKit 2.0.7 (2018-10-28)

* Added a work-around for Exchange IMAP servers that send broken multipart BODYSTRUCTURE responses
  without a `body-fld-dsp` token.
* Added support for detecting (but not using) the UNAUTHENTICATE IMAP extension.
* Reintroduced the Pop3Client.GetMessageCount() and GetMessageCountAsync() methods to allow developers
  to poll POP3 servers for new messages. (issue [#762](https://github.com/jstedfast/MailKit/issues/762))
* Fixed SmtpClient's status code logic to handle more than the expected error codes for the
  `MAIL FROM` and `RCPT TO` commands. (issue [#764](https://github.com/jstedfast/MailKit/issues/764))
* Added a work-around for IMAP servers that quote FLAGS responses.
  (issue [#771](https://github.com/jstedfast/MailKit/issues/771))
* Optimized SmtpClient's logic for byte-stuffing the message when writing it to the socket during
  the `DATA` command.
* Added an `SslProtocols` property to IMailService (was already in MailService).
* Fixed the DIGEST-MD5 charset handling.
* Fixed a bug in the BodyPart.TryParse() method that could be used when serializing and deserializing
  FETCH'd responses from an IMAP server.
* Fixed BodyPartCollection.IndexOf(Uri).
* Fixed Envelope.ToString() and TryParse() to properly deal with the rfc822 group address syntax.
* Fixed the ImapClient logic to properly handle parsing nested group addresses (not likely that
  anyone would hit this).
* Improved ImapClient's state tracking so that it is possible to re-connect the ImapClient in the
  Disconnected event handler. (issue [#770](https://github.com/jstedfast/MailKit/issues/770))
* Fixed IMAP API's that take IList of UIDs or indexes to accept 0 UIDs/indexes.
* Fixed ImapClient's BODYSTRUCTURE parser to properly handle multiple body-extensions tokens.
* Fixed ImapClient to properly handle the `* PREAUTH` greeting when connecting to an IMAP server.

## MailKit 2.0.6 (2018-08-04)

* Fixed ImapFolder.GetSubfolders (StatusItems) to make sure that the child folders exist before
  calling STATUS on them when the server does not support the LIST-STATUS command.
* Catch ArgumentExceptions when calling Encoding.GetEncoding(string).
  (issue [#740](https://github.com/jstedfast/MailKit/issues/740))
* Fixed parsing of IMAP threads where the root of a subtree is empty.
  (issue [#739](https://github.com/jstedfast/MailKit/issues/739))
* Added AuthorizationId property for PLAIN and DIGEST-MD5 SASL mechanisms.
* Added MessageSummaryItems.Headers enum to fetch all headers.
  (issue [#738](https://github.com/jstedfast/MailKit/issues/738))

## MailKit 2.0.5 (2018-07-07)

* When throwing AuthenticationException within SmtpClient, add an SmtpCommandException as the
  InnerException property to help consumers diagnose authentication problems.
  (issue [#717](https://github.com/jstedfast/MailKit/issues/717))
* Added support for the authzid to the SASL PLAIN mechanism.
* Modified ProtocolLogger file constructor to support Shared Read and an Append/Overwrite option.
  (issue [#730](https://github.com/jstedfast/MailKit/issues/730))

## MailKit 2.0.4 (2018-05-21)

* Fixed SmtpClient to use the IPv4 literal if the socket is IPv4 address mapped to IPv6.
  (issue [#704](https://github.com/jstedfast/MailKit/issues/704))
* Updated SmtpClient and ImapFolder.Append to use FormatOptions.EnsureNewLine.
  (MimeKit issue [#251](https://github.com/jstedfast/MimeKit/issues/251))

## MailKit 2.0.3 (2018-04-15)

* Fixed IMAP IDLE support.
* Ignore unknown tokens in IMAP untagged FETCH responses such as XAOL.SPAM.REASON.

## MailKit 2.0.2 (2018-03-18)

* Added work-around for ProtonMail's IMAP server. (issue [#674](https://github.com/jstedfast/MailKit/issues/674))
* Added work-around for IMAP servers that do not include msgid in the ENVELOPE response.
  (issue [#669](https://github.com/jstedfast/MailKit/issues/669))
* Added MessageSummaryItems.PreviewText to allow fetching a small preview of the message.
  (issue [#650](https://github.com/jstedfast/MailKit/issues/650))
* Added support for batch fetching IMAP message streams.
  (issue [#650](https://github.com/jstedfast/MailKit/issues/650))

## MailKit 2.0.1 (2018-01-06)

* Obsoleted all SaslMechanism constructors that took a Uri argument and replaced them
  with variants that no longer require the Uri and instead take a NetworkCredential
  or a set of strings for the user name and password. This simplifies authenticating
  with OAuth 2.0:

```csharp
var oauth2 = new SaslMechanismOAuth2 (username, auth_token);

client.Authenticate (oauth2);
```

## MailKit 2.0.0 (2017-12-22)

* Updated MailKit to fully support async IO instead of using Task.Run() wrappers.
* Fixed a resource leak when fetching IMAP body parts gets an exception.
* Fixed each of the Client.Connect() implementations to catch exceptions thrown by
  IProtocolLogger.LogConnect().
* Removed the ImapFolder.MessagesArrived event.
* Added new Authenticate() methods that take a SaslMechanism to avoid the need to
  manipulate Client.AuthenticationMechanisms in order to tweak which SASL mechanisms
  you'd like the client to use in Authenticate().
* Added new SslHandshakeException with a helpful error message that can be thrown by
  the Connect() methods. This replaces the obscure SocketExceptions previously thrown
  by SslStream.
* Fixed support for the IMAP UTF8=ACCEPT extension.
* Improved ImapFolder.CommitStream() API to provide section, offset and length.
* Treat the SMTP X-EXPS capability in an EHLO response the same as AUTH.
  (issue [#603](https://github.com/jstedfast/MailKit/issues/603))
* Dropped support for .NET 4.0.

Note: As of 2.0, XOAUTH2 is no longer in the list of SASL mechanisms that is tried
when using the Authenticate() methods that have existed pre-MailKit 2.0.
Instead, you must now use Authenticate(SaslMechanism, CancellationToken).

An example usage might look like this:

```csharp
// Note: The Uri isn't used except with ICredentials.GetCredential (Uri) so unless
// you implemented your own ICredentials class, the Uri is a dummy argument.
var uri = new Uri ("imap://imap.gmail.com");
var oauth2 = new SaslMechanismOAuth2 (uri, username, auth_token);

client.Authenticate (oauth2);
```

## MailKit 1.22.0 (2017-11-24)

* Enable TLSv1.1 and 1.2 for .NETStandard.
* Read any remaining literal data after parsing headers. Fixes an issue when requesting
  specific headers in an ImapFolder.Fetch() request if the server sends an extra newline.

## MailKit 1.20.0 (2017-10-28)

* Fixed UniqueIdRange.ToString() to always output a string in the form ${start}:${end} even if
  start == end. (issue [#572](https://github.com/jstedfast/MailKit/issues/572))

## MailKit 1.18.1 (2017-09-03)

* Gracefully handle IMAP COPYUID resp-codes without src or dest uid-set tokens.
  (issue [#555](https://github.com/jstedfast/MailKit/issues/555))
* Be more lenient with unquoted IMAP folder names containing ']'.
  (issue [#557](https://github.com/jstedfast/MailKit/issues/557))

## MailKit 1.18.0 (2017-08-07)

* Improved logic for cached FolderAttributes on ImapFolder objects.
* If/when the \NonExistent flag is present, reset ImapFolder state as it probably means
  another client has deleted the folder.
* Added work-around for home.pl which sends an untagged `* [COPYUID ...]` response
  without an `OK` (technically, the COPYUID resp-code should only appear in the tagged
  response, but accept it anyway).

## MailKit 1.16.2 (2017-07-01)

* Added a leaveOpen param to the ProtocolLogger .ctor.
  (issue [#506](https://github.com/jstedfast/MailKit/issues/506))
* Added a CheckCertificateRevocation property on MailService.
  (issue [#520](https://github.com/jstedfast/MailKit/issues/520))
* Fixed ImapFolder to update the Count property and emit CountChanged when the IMAP server sends
  an untagged VANISHED response. (issue [#521](https://github.com/jstedfast/MailKit/issues/521))
* Fixed ImapEngine to properly handle converting character tokens into strings.
  (issue [#522](https://github.com/jstedfast/MailKit/issues/522))
* Fixed SmtpClient to properly handle DIGEST-MD5 auth errors in order to fall back to the next
  authentication mechanism.
* Fixed Pop3Client to properly detect APOP tokens after arbitrary text.
  (issue [#529](https://github.com/jstedfast/MailKit/issues/529))
* Disabled NTLM authentication since it often doesn't work properly.
  (issue [#532](https://github.com/jstedfast/MailKit/issues/532))

## MailKit 1.16.1 (2017-05-05)

* Properly handle a NIL body-fld-params token for body-part-mpart.
  (issue [#503](https://github.com/jstedfast/MailKit/issues/503))

## MailKit 1.16.0 (2017-04-21)

* Improved IMAP ENVELOPE parser to prevent exceptions when parsing invalid mailbox addresses.
  (issue [#494](https://github.com/jstedfast/MailKit/issues/494))
* Fixed UniqueId and UniqueIdRange to prevent developers from creating invalid UIDs and ranges.
* Fixed ImapFolder.FetchStream() to properly emit MODSEQ changes if the server sends them.
* Fixed SmtpClient to call OnNoRecipientsAccepted even in the non-PIPELINE case.
  (issue [#491](https://github.com/jstedfast/MailKit/issues/491))

## MailKit 1.14.0 (2017-04-09)

* Improved IMAP's BODYSTRUCTURE parser to sanitize the Content-Disposition values.
  (issue [#486](https://github.com/jstedfast/MailKit/issues/486))
* Improved robustness of IMAP's BODYSTRUCTURE parser in cases where qstring tokens have unescaped
  quotes. (issue [#485](https://github.com/jstedfast/MailKit/issues/485))
* Fixed IMAP to properly handle NIL as a folder name in LIST, LSUB and STATUS responses.
  (issue [#482](https://github.com/jstedfast/MailKit/issues/482))
* Added ImapFolder.GetHeaders() to allow developers to download the entire set of message headers.
* Added SMTP support for International Domain Names in email addresses used in the MAIL FROM and
  RCPT TO commands.
* Modified SmtpClient to no longer throw a NotSupportedException when trying to send messages to
  a recipient with a unicode local-part in the email address when the SMTP server does not support
  the SMTPUTF8 extension. Instead, the local-part is passed through as UTF-8, leaving it up to the
  server to reject either the command or the message. This seems to provide the best interoperability.

## MailKit 1.12.0 (2017-03-12)

* Allow an empty string text argument for SearchQuery.ContainsHeader().
  (issue [#451](https://github.com/jstedfast/MailKit/issues/451))
* Fixed SaslMechanism.IsProhibited() logic to properly use logical ands. Thanks to
  Stefan Seering for this fix.

## MailKit 1.10.2 (2017-01-28)

* Added an IsAuthenticated property to IMailService.
* Fixed the ImapFolder.Quota class to not be public.

## MailKit 1.10.1 (2016-12-04)

* Modified the ImapClient to always LIST the INBOX even if it is a namespace in order to get any
  flags set on it.
* Fixed ImapFolder to handle Quota Roots that do not match an existing folder.
  (issue [#433](https://github.com/jstedfast/MailKit/issues/433))
* Added work-around for Courier-IMAP sending "* 0 FETCH ..." on flag changes.
  (issue [#428](https://github.com/jstedfast/MailKit/issues/428))
* Updated MessageSorter to be smarter about validating arguments such that it will only
  check for IMessageSummary fields that it will *actually* need in order to perform
  the specified sort.
* Fixed SmtpClient.Authenticate() to throw an AuthenticationException with a message
  from the SMTP server if available.

## MailKit 1.10.0 (2016-10-31)

* Added SearchQuery.Uids() to allow more powerful search expressions involving sets of uids.
* Changed ImapClient.GetFolders() to return IList instead of IEnumerable.
* Fixed a bug in MessageThreader.
* Fixed bugs in Envelope.ToString() and Envelope.TryParse().
* Fixed NTLM's Type2Message.Encode() logic to properly handle a null TargetInfo field.
* Obsoleted some ImapFolder.Search() methods and replaced them with an equivalent ImapFolder.Sort()
  method.
* Added a ResponseText property to ImapCommandException.
* Fixed ImapFolder to emit a HighestModSeqChanged event when we get untagged FETCH responses with
  a higher MODSEQ value.
* Improved SearchQuery optimization for IMAP.
* Added SearchOptions.None.

## MailKit 1.8.1 (2016-09-26)

* Fixed the NuGet packages to reference MimeKit 1.8.0.
* Added an SmtpClient.QueryCapabilitiesAfterAuthenticating property to work around broken SMTP servers
  where sending EHLO after a successful AUTH command incorrectly resets their authenticated state.

## MailKit 1.8.0 (2016-09-26)

* Added a new Search()/SearchAsync() to ImapFolder that take a raw query string.
* Implemented support for the IMAP FILTERS extension and improved support for the METADATA extension.
* Fixed NTLM authentication support to use NTLMv2. (issue [#397](https://github.com/jstedfast/MailKit/issues/397))
* Added support for IMAP's SEARCH=FUZZY relevancy scores.
* Added an IMailFolder.ModSeqChanged event.
* Added UniqueIdRange.All for convenience.

## MailKit 1.6.0 (2016-09-11)

* Added support for the new IMAP LITERAL- extension.
* Added support for the new IMAP APPENDLIMIT extension.
* Fixed APOP authentication in the Pop3Client. (issue [#395](https://github.com/jstedfast/MailKit/issues/395))
* Reset the SmtpClient's Capabilities after disconnecting.
* Modified ImapFolder.Search() to return a UniqueIdSet for IMAP servers that do not support
  the ESEARCH extension (which already returns a UniqueIdSet).
* Added mail.shaw.ca to the list of SMTP servers that break when sending EHLO after AUTH.
  (issue [#393](https://github.com/jstedfast/MailKit/issues/393))
* Work around broken POP3 servers that reply "+OK" instead of "+" in SASL negotiations.
  (issue [#391](https://github.com/jstedfast/MailKit/issues/391))
* Modified the IMAP parser to properly allow "[" to appear within flag tokens.
  (issue [#390](https://github.com/jstedfast/MailKit/issues/390))

## MailKit 1.4.2.1 (2016-08-16)

* Fixed a regression in 1.4.2 where using a bad password in ImapClient.Authenticate() did not properly
  throw an exception when using a SASL mechanism. (issue [#383](https://github.com/jstedfast/MailKit/issues/383))

## MailKit 1.4.2 (2016-08-14)

* Properly initialize the private Uri fields in Connect() for Windows Universal 8.1.
  (issue [#381, #382](https://github.com/jstedfast/MailKit/issues/381, #382))
* Added SecuritySafeCritical attributes to try and match base Exception in case that matters.
* Added missing GetObjectData() implementation to Pop3CommandException.
* Strong-name the .NET Core assemblies.
* Make sure to process Alert resp-codes in ImapClient.
  (issue [#377](https://github.com/jstedfast/MailKit/issues/377))

## MailKit 1.4.1 (2016-07-17)

* Updated the NTLM SASL mechanism to include a Windows OS version in the response if the server
  requests it (apparently this should only happen if the server is in debug mode).
* Updated the IMAP BODYSTRUCTURE parser to try and work around BODYSTRUCTURE responses that
  do not properly encode the mime-type of a part where it only provides the media-subtype token
  instead of both the media-type and media-subtype tokens.
  (issue [#371](https://github.com/jstedfast/MailKit/issues/371))
* Added smtp.dm.aliyun.com to the list of broken SMTP servers that failed to read the SMTP
  specifications and improperly reset their state after sending an EHLO command after
  authenticating (which the specifications explicitly state the clients SHOULD do).
  (issue [#370](https://github.com/jstedfast/MailKit/issues/370))

## MailKit 1.4.0 (2016-07-01)

* Added support for .NET Core 1.0

## MailKit 1.2.24 (2016-06-16)

* Fixed logic for constructing the HELO command on WP8. (issue [#351](https://github.com/jstedfast/MailKit/issues/351))
* Modified ImapFolder.Search() to not send the optional CHARSET search param if the charset
  is US-ASCII. This way work around some broken IMAP servers that do not properly implement
  support for the CHARSET parameter. (issue [#348](https://github.com/jstedfast/MailKit/issues/348))
* Added more MailService methods to IMailService.

## MailKit 1.2.23 (2016-05-22)

* Properly apply SecurityCriticalAttribute to GetObjectData() on custom Exceptions.
  (issue [#340](https://github.com/jstedfast/MailKit/issues/340))

## MailKit 1.2.22 (2016-05-07)

* Updated IMAP BODY parser to handle a NIL media type by treating it as "application".
* Updated IMAP SEARCH response parser to work around search-return-data pairs within parens.
* Added a missing SmtpStatusCode enum value for code 555.
  (issue [#327](https://github.com/jstedfast/MailKit/issues/327))
* Opened up more of the SearchQuery API to make it possible to serialize/deserialize via JSON.
  (issue [#331](https://github.com/jstedfast/MailKit/issues/331))
* Updated to reference BouncyCastle via NuGet.org packages rather than via project references.

## MailKit 1.2.21 (2016-03-13)

* Replaced SmtpClient's virtual ProcessRcptToResponse() method with OnRecipientAccepted()
  and OnRecipientNotAccepted(). (issue [#309](https://github.com/jstedfast/MailKit/issues/309))
* Added MailService.DefaultServerCertificateValidationCallback() which accepts all
  self-signed certificates (a common operation that consumers want).
* Fixed encoding and decoding of IMAP folder names that include surrogate pairs.
* Fixed IMAP SEARCH logic for X-GM-LABELS.

## MailKit 1.2.20 (2016-02-28)

* Added a work-around for GoDaddy's ASP.NET web host which does not support the iso-8859-1
  System.Text.Encoding (used as a fallback encoding within MailKit) by falling back to
  Windows-1252 instead.
* Improved NTLM support.

## MailKit 1.2.19 (2016-02-13)

* Added support for the SMTP VRFY and EXPN commands.

## MailKit 1.2.18 (2016-01-29)

* If the IMAP server sends a `* ID NIL` response, return null for ImapClient.Identify().
* Allow developers to override the charset used when authenticating.
  (issue [#292](https://github.com/jstedfast/MailKit/issues/292))

## MailKit 1.2.17 (2016-01-24)

* Exposed MailKit.Search.OrderByType and MailKit.Search.SortOrder to the public API.
* Modified IMailFolder.CopyTo() and MoveTo() to return a UniqueIdMap instead of a UniqueIdSet.
* Improved ImapProtocolException error messages to be more informative.
* Added an IsSecure property to ImapClient, Pop3Client and SmtpClient.
* Fixed support for the IMAP COMPRESS=DEFLATE extension to work properly.
* Modified UniqueId.Id and .Validity to be properties instead of fields.
* Reduced memory usage for UniqueIdRange (-33%) and UniqueIdSet (-50%).
* Vastly improved the performance of UniqueIdSet (~2x).
* Added an ImapClient.GetFolders() overload that also requests the status of each folder.
* Modified the headersOnly parameter to the various Pop3Client.GetStream() methods to default to
  false instead of forcing developers to pass in a value.
* Updated the IMAP, POP3 and SMTP clients to be stricter with validating SSL certificates.

## MailKit 1.2.16 (2016-01-01)

* Added support for the SCRAM-SHA-256 SASL mechanism.
* Added support for the CREATE-SPECIAL-USE IMAP extension.
* Added support for the METADATA IMAP extension.
* Added support for the LIST-STATUS IMAP extension.

## MailKit 1.2.15 (2015-11-29)

* Be more forgiving during SASL auth when a POP3 server sends unexpected text after a + response.
  (issue [#268](https://github.com/jstedfast/MailKit/issues/268))

## MailKit 1.2.14 (2015-11-22)

* Fixed ImapFolder.Search() to not capitalize the date strings in date queries.
  (issue [#252](https://github.com/jstedfast/MailKit/issues/252))
* Fixed filtering logic in ImapFolder.GetSubfolders() to not filter out subfolders named Inbox.
  (issue [#255](https://github.com/jstedfast/MailKit/issues/255))
* Exposed SmtpClient.ProcessRcptToResponse() as virtual protected to allow subclasses to override
  error handling. (issue [#256](https://github.com/jstedfast/MailKit/issues/256))
* Modified SmtpCommandException .ctors to be public and fixed serialization logic.
  (issue [#257](https://github.com/jstedfast/MailKit/issues/257))
* Added workaround for broken smtp.sina.com mail server.
* Throw a custom ImapProtocolException on "* BYE" during connection instead of "unexpected token".
  (issue [#262](https://github.com/jstedfast/MailKit/issues/262))

## MailKit 1.2.13 (2015-10-18)

* Fixed SmtpClient to not double dispose the socket.
* Added a BodyPartVisitor class.
* Fixed ImapFolder to allow NIL tokens for body parts. (issue [#244](https://github.com/jstedfast/MailKit/issues/244))

## MailKit 1.2.12 (2015-09-20)

* Allow developers to specify a local IPEndPoint to use for connecting to remote servers.
  (issue [#247](https://github.com/jstedfast/MailKit/issues/247))
* Added support for NIL GMail labels. (issue [#244](https://github.com/jstedfast/MailKit/issues/244))

## MailKit 1.2.11.1 (2015-09-08)

* Fixed ImapFolder.GetSubfolders() to work with Yahoo! Mail and other IMAP servers that
  do not use the canonical INBOX naming convention for the INBOX folder.
  (issue [#242](https://github.com/jstedfast/MailKit/issues/242))

## MailKit 1.2.11 (2015-09-06)

* Fixed SmtpStream logic for determining if a call to ReadAhead() is needed.
  (issue [#232](https://github.com/jstedfast/MailKit/issues/232))
* Fixed ImapFolder.Close() to change the state to Closed even if the IMAP server does not
  support the UNSELECT command.
* Allow the UIDVALIDITY argument to the COPYUID and APPENDUID resp-codes to be 0 even though
  that value is illegal. Improves compatibility with SmarterMail.
  (issue [#240](https://github.com/jstedfast/MailKit/issues/240))

## MailKit 1.2.10 (2015-08-16)

* Added an SslProtocols property to ImapClient, Pop3Client, and SmtpClient to allow
  developers to override which SSL protocols are to be allowed for SSL connections.
  (issue [#229](https://github.com/jstedfast/MailKit/issues/229))
* Added a work-around for GMail IMAP (and other IMAP servers) that sometimes send an
  illegal MODSEQ value of 0. (issue [#228](https://github.com/jstedfast/MailKit/issues/228))

## MailKit 1.2.9 (2015-08-08)

* Fixed ImapFolder.Append() methods to make sure to encode the message with `<CR><LF>`
  line endings.
* Added UniqueId.Invalid that can be used for error conditions.
* Added UniqueId.IsValid property to check that the UniqueId is valid.
* Added Opened and Closed events to IMailFolder.
* Fixed the QRESYNC version of the IMailFolder.Open() method to take a uint uidValidity
  instead of a UniqueId uidValidity argument for consistency.
* Updated MessageSorter.Sort() to be an extension method and added a List&lt;T&gt; overload.
* Updated MessageThreader.Thread() to be extension methods (required reordering of args).
* Merged ISortable and IThreadable interfaces into IMessageSummary in order to
  remove duplicated properties and simplify things.
* Renamed IMessageSummary.MessageSize to IMessageSummary.Size.
* Modified IMessageSummary.UniqueId to no longer be nullable.
* Added TextBody, HtmlBody, BodyParts and Attachments properties to IMessageSummary.
* Modified the IMAP parser to allow NIL for the Content-Type and subtype strings in
  BODY and BODYSTRUCTURE values even though it is illegal. (issue [#226](https://github.com/jstedfast/MailKit/issues/226))
* Modified the IMAP parser to properly handle Message-Id tokens that are not properly
  encapsulated within angle brackets. (issue [#224](https://github.com/jstedfast/MailKit/issues/224))
* Fixed IMAP to properly deal with folder names that contained unescaped square brackets.
  (issue [#222](https://github.com/jstedfast/MailKit/issues/222))

## MailKit 1.2.8 (2015-07-19)

* Fixed ImapFolder to dispose the temporary streams used in GetMessage and GetBodyPart.
* Added a MessageNotFoundException.
* Added an ImapCommandResponse property to ImapCommandException.
* Fixed SmtpClient to filter out duplicate recipient addresses in RCPT TO.
* Modified MessageSorter/Threader to take IList&lt;OrderBy&gt; arguments instead of OrderBy[].
* Added support for parsing group addresses in IMAP ENVELOPE responses.
* Disable SASL-IR support for the LOGIN mechanism. (issue [#216](https://github.com/jstedfast/MailKit/issues/216))
* Capture whether or not the IMAP server supports the I18NLEVEL and LANGUAGE extensions.

## MailKit 1.2.7 (2015-07-06)

* Fixed ImapFolder.Rename() to properly emit the Renamed event for child folders as well.
* Fixed ImapFolder.Fetch() to always fill in the Headers property when requesting specific
  headers even if the server replies with an empty list. (issue [#210](https://github.com/jstedfast/MailKit/issues/210))

## MailKit 1.2.6 (2015-06-25)

* Fixed UniqueIdSet.CopyTo() to work properly (also fixes LINQ usage).
* Fixed ImapFolder.Status() where StatusItems.HighestModSeq is used.

## MailKit 1.2.5 (2015-06-22)

* Added support for extended IMAP search options (see the SearchOptions flags).
* Added TryParse() convenience methods for UniqueIdSet, UniqueIdRange, and UniqueId.
* Added a workaround for a GMail IMAP BODYSTRUCTURE bug. (issue [#205](https://github.com/jstedfast/MailKit/issues/205))
* Added a ProtocolLogger property for ImapClient, Pop3Client, and SmtpClient.
* Fixed the ImapFolder.GetStream() methods that take a BodyPart to call the
  proper overload.

## MailKit 1.2.4 (2015-06-14)

* Updated SmtpClient to use MimeMessage.Prepare() instead of implementing its own logic.
* Added a new ITransferProgress interface and updated IMAP, POP3 and SMTP methods to
  take an optional ITransferProgress parameter to allow for progress reporting.
* Implemented client-side UID EXPUNGE for IMAP servers that do not support the UIDPLUS
  extension.
* Improved API documentation.

## MailKit 1.2.3 (2015-06-01)

* Fixed ImapFolder.AddFlags() to throw FolderNotOpenException if the folder is not
  opened in read-write mode. (issue [#202](https://github.com/jstedfast/MailKit/issues/202))
* Fixed ImapFolder.GetMessage/BodyPart/Stream() to not modify a dictionary while
  looping over it. (issue [#201](https://github.com/jstedfast/MailKit/issues/201))
* Fixed ImapFolder to throw FolderNotFoundException instead of ArgumentException
  when the command fails due to the folder not existing.

## MailKit 1.2.2 (2015-05-31)

* Added ImapClient.GetFolders(FolderNamespace, ...) to allow getting the full
  (recursive) list of folders for a particular namespace.
* Added a FolderAttributes.Inbox flag that gets set on the Inbox folder.
* Fixed the IMAP code to properly treat the INBOX folder name case-insensitively.
* Added ServiceNotConnectedException, ServiceNotAuthenticatedException, and
  FolderNotOpenException as a more specific errors than InvalidOperationException.
  (Note: they all subclass InvalidOperationException so old code continues to work).
* Added Pop3Client.GetStream() to allow fetching messages or headers as an unparsed
  stream. (issue [#198](https://github.com/jstedfast/MailKit/issues/198))
* Fixed usage of Socket.Poll() to not loop 1000 times per second.
* Added more ImapFolder.GetStream() overloads.
* Added ImapFolder.CreateStream() and CommitStream() protected methods which are meant
  for subclasses that intend to implement caching.

## MailKit 1.2.1 (2015-05-26)

* Added hooks to allow subclassing ImapFolder.

## MailKit 1.2.0 (2015-05-24)

* Added new ImapFolder.GetStream() overloads that allow fetching only the TEXT
  stream.
* Fixed ImapFolder.Search() to always treat the search results as UIDs even
  when the server (such as AOL) does not include the required UID tag in the
  ESEARCH response. (issue [#191](https://github.com/jstedfast/MailKit/issues/191))
* Fixed ImapClient to set the engine.Uri even for Windows*81 profiles (fixes
  a NullReferenceException for the various Windows*81 profiles). (issue [#192](https://github.com/jstedfast/MailKit/issues/192))
* Work around a GMail bug where it does not quote flags containing []'s.
  (issue [#193](https://github.com/jstedfast/MailKit/issues/193))
* Fixed the IMAP code to accept GMail label names that start with a '+'.
  (issue [#195](https://github.com/jstedfast/MailKit/issues/195))
* Delay throwing ProtocolException due to an unexpected disconnect when reading
  responses to PIPELINE'd SMTP commands in case one of the responses to those
  commands contains an error code that might hint at why the server disconnected.
  (issue [#194](https://github.com/jstedfast/MailKit/issues/194))

## MailKit 1.0.17 (2015-05-12)

* Fixed a STARTTLS regression in SmtpClient that was introduced in 1.0.15.
  (issue [#187](https://github.com/jstedfast/MailKit/issues/187))

## MailKit 1.0.16 (2015-05-10)

* Modified the Pop3Client to immediately query for the message count once the
  client is authenticated. This allows the Pop3Client to now have a Count
  property that replaces the need for calling GetMessageCount(). (issue [#184](https://github.com/jstedfast/MailKit/issues/184))

## MailKit 1.0.15 (2015-05-09)

* Added SearchQuery.HeaderContains() and obsoleted SearchQuery.Header() for
  API consistency.
* Added workaround for GMail's broken FETCH command parser that does not accept
  aliases. (issue [#183](https://github.com/jstedfast/MailKit/issues/183))

## MailKit 1.0.14 (2015-04-11)

* Added a ServerCertificateValidationCallback property to all clients so that
  it is not necessary to set the global
  System.Net.ServicePointManager.ServerCertificateValidationCallback property.
* Fixed MailService.Connect(Uri) to properly handle Uri's with Port value that
  had not been explicitly set. (issue [#170](https://github.com/jstedfast/MailKit/issues/170))
* Added logic to properly handle MODSEQ-based search responses.
  (issue [#166 and issue #173](https://github.com/jstedfast/MailKit/issues/166 and issue #173))
* When an ImapClient gets disconnected, if an ImapFolder was in an opened state,
  update its state to closed to prevent confusion once the ImapClient is
  reconnected.
* Fixed a bug in Pop3Client.Authenticate() for servers that just reply with
  "+OK\r\n" to the SASL challenge. (issue [#171](https://github.com/jstedfast/MailKit/issues/171))
* Clear the POP3 capability flags if the POP3 server responds with -ERR at
  any time. Some servers will reply with a list of capabilities until the
  client is authenticated, and then reply with -ERR meaning that the client
  should not attempt to use previously listed capabilities. (issue [#174](https://github.com/jstedfast/MailKit/issues/174))

## MailKit 1.0.13 (2015-03-29)

* Added a FileName convenience property to BodyPartBasic which works the same
  way as the MimeKit.MimePart.FileName property.
* Added a MessageSummaryFetched event to IMailFolder to better enable developers
  to both provide progress feedback to their users as well as enable them to
  better recover from exceptions (such as a dropped connection) occurring during
  the fetching of message summaries.
* Added support for the IMAP SORT=DISPLAY extension.
* Added a work-around for Cyrus IMAP 2.4.16 sending untagged SEARCH responses
  when untagged ESEARCH responses are expected.

## MailKit 1.0.12 (2015-03-21)

* Fixed ImapFolder.GetMessage(), GetBodyPart() and GetStream() to throw an
  ImapCommandException rather than returning null if the server did not
  response with the message data.
* Added new, much more usable, Connect() methods to ImapClient, Pop3Client,
  and SmtpClient that take a hostname, port, and SecureSocketOptions.
* Added a workaround for smtp.strato.de's blatant disregard for standards.
  (issue [#162](https://github.com/jstedfast/MailKit/issues/162))
* Fixed ImapFolder.Close() to require ReadWrite access if expunge is true.
* Fixed IMAP SORT queries to inject "RETURN" before the orderBy param.
  (issue [#164](https://github.com/jstedfast/MailKit/issues/164))
* Implemented support for the IMAP ACL extension.

## MailKit 1.0.11 (2015-03-14)

* Make sure that the IMAP stream supports timeouts before using them (fixes a
  regression introduced in 1.0.10).
* Added BodyParts and Attachments convenience properties to MessageSummary.
* Added TextBody and HtmlBody convenience properties to MessageSummary.
* Added ImapClient.IsAuthenticated, Pop3Client.IsAuthenticated and
  SmtpClient.IsAuthenticated properties.
* Changed the ImapClient.Inbox property to throw InvalidOperationException if
  you try to access it before authenticating instead of returning null.
* Added an ImapClient.IsIdle property to check if the ImapClient is currently
  in the IDLE state.

## MailKit 1.0.10 (2015-03-08)

* Added support for the IMAP ID extension.

## MailKit 1.0.9 (2015-03-02)

* Modified UniqueId to contain a Validity value. This allows ImapFolder.Append(),
  CopyTo(), and MoveTo() to provide the caller with a way to make sure that the
  UIDs are (still) valid in the destination folder at a future point in time.
* Modified ImapFolder.UidValidity to be a uint instead of a UniqueId which not
  only makes more sense but also simplifies comparison.
* Fixed GMail Label APIs to use the modified UTF-7 encoding logic meant for
  folder names as it appears that GMail wants label names to be encoded in this
  way. (issue [#154](https://github.com/jstedfast/MailKit/issues/154))

## MailKit 1.0.8 (2015-02-19)

* Fixed the SMTP BINARYMIME extension support to work properly. (issue [#151](https://github.com/jstedfast/MailKit/issues/151))
* Fixed ImapFolder.Open() to not set the PermanentFlags to None if another
  folder was open (preventing SetFlags/AddFlags/RemoveFlags from functioning
  properly). (issue [#153](https://github.com/jstedfast/MailKit/issues/153))

## MailKit 1.0.7 (2015-02-17)

* Marked Pop3Client methods that take UIDs as [Obsolete]. It is suggested that
  the equivalent methods that take indexes be used instead and that UID-to-index
  mapping is done by the developer. This takes the burden off of the Pop3Client
  to maintain a mapping of UIDs to indexes that it cannot easily maintain.
* Fixed SmtpCommandException to only serialize the Mailbox property when it is
  non-null. (issue [#148](https://github.com/jstedfast/MailKit/issues/148))
* Fixed IMAP support to accept a UIDVALIDITY value of 0 (even though it is
  technically illegal) to work around a bug in SmarterMail 13.0. (issue [#150](https://github.com/jstedfast/MailKit/issues/150))
* Fixed ImapFolder.GetSubfolders() to filter out non-child folders from the list
  that it returns (once again, a work-around for a SmarterMail 13.0 bug).
  (issue [#149](https://github.com/jstedfast/MailKit/issues/149))

## MailKit 1.0.6 (2015-01-18)

* Fixed some issues revealed by source analysis.
* Migrated the iOS assemblies to Xamarin.iOS Unified API for 64-bit support.

Note: If you are not yet ready to port your iOS application to the Unified API,
      you will need to stick with the 1.0.5 release. The Classic MonoTouch API
      is no longer supported.

## MailKit 1.0.5 (2015-01-08)

* Added Connect() overloads which takes a Socket argument (issue [#128](https://github.com/jstedfast/MailKit/issues/128)).
* Added support for SMTP Delivery Status Notifications (issue [#136](https://github.com/jstedfast/MailKit/issues/136)).
* Modified the ImapFolder logic such that if the IMAP server does not
  send a PERMANENTFLAGS resp-code when SELECTing the folder, then it
  will assume that all flags are permanent (issue [#140](https://github.com/jstedfast/MailKit/issues/140)).

## MailKit 1.0.4 (2014-12-13)

* Modified the IMAP BODYSTRUCTURE parser to allow NIL tokens for
  Content-Type and Content-Disposition parameter values. (issue [#124](https://github.com/jstedfast/MailKit/issues/124))
* Added ImapFolder.GetBodyPart() overrides to allow fetching body parts
  based on a part specifier string. (issue [#130](https://github.com/jstedfast/MailKit/issues/130))

## MailKit 1.0.3 (2014-12-05)

* Added a new ImapFolder.Fetch() overload that takes a HashSet&lt;string&gt;
  of header fields to fetch instead of a HashSet&lt;HeaderId&gt; for
  developers that need the ability to request custom headers not
  defined in the HeaderId enum.
* Added an SmtpClient.MessageSent event and an OnMessageSent() method
  that can be overridden.

## MailKit 1.0.2 (2014-11-23)

* Modified ProtocolLogger to flush the stream at the end of each Log().
* Fixed IMAP SEARCH queries with empty string arguments.
* Fixed the IMAP FETCH parser to accept qstrings and literals for
  header field names.
* Improved documentation.

## MailKit 1.0.1 (2014-10-27)

* Fixed Pop3Client.GetMessages (int startIndex, int count, ...) to use
  1-based sequence numbers.
* Fixed POP3 PIPELINING support to work as intended (issue [#114](https://github.com/jstedfast/MailKit/issues/114)).
* Added a work-around for Office365.com IMAP to avoid
  ImapProtocolExceptions about unexpected '[' tokens when moving or
  copying messages between folders (issue [#115](https://github.com/jstedfast/MailKit/issues/115)).
* Disabled SSLv3 for security reasons (POODLE), opting instead to use TLS.
