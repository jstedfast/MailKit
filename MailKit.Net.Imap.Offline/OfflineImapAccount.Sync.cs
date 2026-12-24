//
// OfflineImapAccount.Sync.cs
//
// Author: Jeffrey Stedfast <jestedfa@microsoft.com>
//
// Copyright (c) 2013-2026 .NET Foundation and Contributors
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.
//

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Collections.Generic;

using MimeKit;

using MailKit.Search;

namespace MailKit.Net.Imap.Offline {
	public sealed partial class OfflineImapAccount
	{
		readonly Dictionary<(Guid Message, string? Section), List<TaskCompletionSource<bool>>> contentWaiters = new ();
		readonly object notificationLock = new object ();

		TaskCompletionSource<long> contentRequested = CreateNotification ();
		TaskCompletionSource<long> notification = CreateNotification ();

		sealed class WorkerSearch
		{
			public Func<ImapClient, CancellationToken, Task> Run = null!;
			public Action<Exception?> Fail = null!;

			public WorkerSearch ()
			{
			}
		}

		readonly LinkedList<WorkerSearch> searches = new ();
		(Guid Folder, UniqueId[] Uids)? requestedPage;
		IProgress<Exception>? pageErrors;

		// Guard the selection and its signal with loadLock: looking up a folder may read SQLite.
		TaskCompletionSource<long> watchChanged = CreateNotification ();
		Guid? watchedFolderKey;
		int worker;

		static TaskCompletionSource<long> CreateNotification ()
		{
			return new TaskCompletionSource<long> (TaskCreationOptions.RunContinuationsAsynchronously);
		}

		void PublishChange (IEnumerable<Guid>? changedFolders = null)
		{
			lock (notificationLock) {
				var previous = notification;

				notification = CreateNotification ();

				var version = Interlocked.Increment (ref revision);

				if (changedFolders == null) {
					globalSearchVersion = version;
					folderSearchVersions.Clear ();
				} else {
					foreach (var folder in changedFolders)
						folderSearchVersions[folder] = version;
				}

				previous.TrySetResult (version);
			}
		}

		/// <summary>
		/// Select the folder that the synchronization worker should refresh and watch.
		/// </summary>
		/// <remarks>
		/// The selection applies to this account instance. Changing it wakes a waiting
		/// worker without reconnecting. If the selected folder disappears during
		/// reconciliation, the worker watches INBOX instead.
		/// </remarks>
		/// <param name="folderKey">A synchronized folder key, or <see langword="null"/> for INBOX.</param>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder has not been synchronized with the server.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder is not selectable.
		/// </exception>
		public void SetWatchedFolder (Guid? folderKey)
		{
			lock (loadLock) {
				ThrowIfDisposed ();

				if (folderKey.HasValue) {
					var folder = GetServerFolders ().FirstOrDefault (folder => folder.Key == folderKey.Value) ?? throw new KeyNotFoundException ("Unknown mailbox.");

					if ((folder.Attributes & Unselectable) != 0)
						throw new InvalidOperationException ("The mailbox is not selectable.");
				}

				if (folderKey == watchedFolderKey)
					return;

				watchedFolderKey = folderKey;
				watchChanged.TrySetResult (0);
				watchChanged = CreateNotification ();
			}
		}

		bool HasPendingReplay ()
		{
			lock (loadLock)
				return (ReplayStore != null ? deferredJournal : state.Operations).FirstOrDefault ()?.Status == OfflineImapOperationStatus.Pending;
		}

		OfflineImapFolder? GetWatchedFolder (ImapClient client, out Task selectionChanged)
		{
			lock (loadLock) {
				selectionChanged = watchChanged.Task;

				var folders = GetServerFolders ();

				if (watchedFolderKey.HasValue) {
					var folder = folders.FirstOrDefault (folder => folder.Key == watchedFolderKey.Value);

					if (folder != null && (folder.Attributes & Unselectable) == 0)
						return folder;

					watchedFolderKey = null;
				}

				return folders.FirstOrDefault (folder => string.Equals (folder.EncodedName, "INBOX", StringComparison.OrdinalIgnoreCase));
			}
		}

		/// <summary>
		/// Wait for a revision newer than the one the caller has displayed, coalescing changes.
		/// </summary>
		/// <remarks>
		/// Several commits may produce a single wake-up. Read a fresh snapshot rather than treating
		/// revisions as individual message events.
		/// </remarks>
		/// <param name="lastRevision">The last account revision observed by the caller.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>A task whose result is the current revision when a change is observed.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public async Task<long> WaitForChangeAsync (long lastRevision, CancellationToken cancellationToken = default)
		{
			Task<long> changed;

			lock (notificationLock) {
				ThrowIfDisposed ();

				if (lastRevision != Revision)
					return Revision;

				changed = notification.Task;
			}

			var canceled = CreateNotification ();

			using (cancellationToken.Register (() => canceled.TrySetCanceled ())) {
				var completed = await Task.WhenAny (changed, canceled.Task).ConfigureAwait (false);

				return await completed.ConfigureAwait (false);
			}
		}

		/// <summary>
		/// Ensure that a message's MIME content is available to open locally.
		/// </summary>
		/// <remarks>
		/// Cached content needs no connection. On a cache miss the running worker downloads
		/// the message on its own connection. Cancel the previous selection's wait when
		/// switching messages. Other waiters and an already started download are not canceled.
		/// Worker failures propagate to pending requests.
		/// </remarks>
		/// <param name="messageKey">The local message key.</param>
		/// <param name="cancellationToken">The cancellation token for this caller's wait.</param>
		/// <returns>A task that completes when the message content is cached.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The account was disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The body is not cached and the worker is not running.</para>
		/// <para>-or-</para>
		/// <para>The server message or mailbox identity could not be verified.</para>
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// The message was not found.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox was not found.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server rejected the download.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// The cache could not be written.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The wait or the worker was canceled.
		/// </exception>
		public Task EnsureContentAsync (Guid messageKey, CancellationToken cancellationToken = default)
		{
			return EnsureContentAsync ((messageKey, null), cancellationToken);
		}

		async Task EnsureContentAsync ((Guid Message, string? Section) key, CancellationToken cancellationToken)
		{
			var partPath = key.Section == null ? null : PartPath (key.Message, key.Section);
			TaskCompletionSource<bool> waiter;

			lock (notificationLock) {
				ThrowIfDisposed ();

				cancellationToken.ThrowIfCancellationRequested ();

				if (File.Exists (ContentPath (key.Message)) || (partPath != null && File.Exists (partPath)))
					return;

				if (worker == 0)
					throw new InvalidOperationException ("Uncached content requires a running synchronization worker.");

				if (!contentWaiters.TryGetValue (key, out var waiters))
					contentWaiters.Add (key, waiters = new List<TaskCompletionSource<bool>> ());

				waiter = new TaskCompletionSource<bool> (TaskCreationOptions.RunContinuationsAsynchronously);
				waiters.Add (waiter);

				contentRequested.TrySetResult (0);
			}

			using (cancellationToken.Register (() => CancelContentWait (key, waiter, cancellationToken)))
				await waiter.Task.ConfigureAwait (false);
		}

		/// <summary>
		/// Get a complete MIME message by its local key.
		/// </summary>
		/// <remarks>
		/// Parses the cached original, requesting it from the worker only on a cache miss.
		/// Automatically downloaded originals move to the regular cache when opened.
		/// Use <see cref="OpenContent"/> for a cache-only read of the original bytes.
		/// </remarks>
		/// <param name="messageKey">The local message key.</param>
		/// <param name="cancellationToken">The cancellation token for waiting and parsing.</param>
		/// <returns>The parsed message, owned by the caller.</returns>
		/// <exception cref="ArgumentException">
		/// The message key is empty.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account was disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The message is not cached and no worker is running, or its identity could not be verified.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// The server message was not found.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox was not found.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server rejected the download.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The cached content reference is invalid.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the cache was denied.
		/// </exception>
		/// <exception cref="FormatException">
		/// The cached content could not be parsed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public async Task<MimeMessage> GetMessageAsync (Guid messageKey, CancellationToken cancellationToken = default)
		{
			await EnsureContentAsync (RequiredKey (messageKey), cancellationToken).ConfigureAwait (false);

			using var stream = OpenRetainedContent (messageKey, cancellationToken);

			return await MimeMessage.LoadAsync (stream, cancellationToken).ConfigureAwait (false);
		}

		static string GetSection (BodyPart part)
		{
			if (part == null)
				throw new ArgumentNullException (nameof (part));

			// The ImapClient code computes this for server-derived parts, but callers can set
			// PartSpecifier themselves. Validate it before using it as an IMAP section.
			var section = part.PartSpecifier;

			if (section == string.Empty && part is not BodyPartMultipart)
				return "1";

			if (string.IsNullOrEmpty (section))
				throw new ArgumentException ("Select a numbered part, not the top-level multipart container.", nameof (part));

			bool first = true;

			foreach (var c in section) {
				if (c == '.' && !first) {
					first = true;
				} else if (c >= (first ? '1' : '0') && c <= '9') {
					first = false;
				} else {
					throw new ArgumentException ("Invalid MIME part specifier.", nameof (part));
				}
			}

			if (first)
				throw new ArgumentException ("Invalid MIME part specifier.", nameof (part));

			return section;
		}

		/// <summary>
		/// Get one numbered MIME entity without downloading the rest of the message.
		/// </summary>
		/// <remarks>
		/// Uses a cached original or previously requested part, even offline. On a miss the
		/// worker fetches just the selected MIME section and its headers. A multipart section includes its children.
		/// </remarks>
		/// <param name="messageKey">The local key of the message.</param>
		/// <param name="part">The part selected from that message's body structure.</param>
		/// <param name="cancellationToken">The cancellation token for waiting and parsing.</param>
		/// <returns>The requested MIME entity, owned by the caller.</returns>
		/// <exception cref="ArgumentNullException">
		/// The part is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The message key is empty or the part is not addressable.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account was disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The part is not cached and no worker is running, or the mailbox identity changed.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// The message or section does not exist.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox was not found.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server rejected the download.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the cache was denied.
		/// </exception>
		/// <exception cref="FormatException">
		/// The cached entity could not be parsed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public async Task<MimeEntity> GetBodyPartAsync (Guid messageKey, BodyPart part, CancellationToken cancellationToken = default)
		{
			var section = GetSection (part);

			await EnsureContentAsync ((RequiredKey (messageKey), section), cancellationToken).ConfigureAwait (false);

			return await ReadCachedPartAsync (messageKey, section, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Read a MIME entity locally without requesting it from the worker.
		/// </summary>
		/// <remarks>
		/// A cached original can satisfy this request without creating a separate part entry.
		/// </remarks>
		/// <param name="messageKey">The local key of the message.</param>
		/// <param name="part">The part selected from its body structure.</param>
		/// <param name="cancellationToken">The cancellation token for parsing.</param>
		/// <returns>The entity, including one with empty content, or null if neither it nor its original is cached.</returns>
		/// <exception cref="ArgumentNullException">
		/// The part is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The key is empty or the part is not addressable.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account was disposed.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// The section does not exist in the cached original.
		/// </exception>
		/// <exception cref="IOException">
		/// A cache file could not be read.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference is invalid.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the cache was denied.
		/// </exception>
		/// <exception cref="FormatException">
		/// The cached entity could not be parsed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public async Task<MimeEntity?> GetCachedBodyPartAsync (Guid messageKey, BodyPart part, CancellationToken cancellationToken = default)
		{
			ThrowIfDisposed ();

			cancellationToken.ThrowIfCancellationRequested ();

			var section = GetSection (part);

			if (!File.Exists (ContentPath (RequiredKey (messageKey))) && !File.Exists (PartPath (messageKey, section)))
				return null;

			return await ReadCachedPartAsync (messageKey, section, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Gets a complete text part for searching, without requesting missing content.
		/// </summary>
		/// <remarks>
		/// Prefers the original message or a downloaded MIME section. A complete fallback preview
		/// can supply the text and character set but not the original MIME headers or transfer encoding.
		/// Use <see cref="GetCachedBodyPartAsync"/> when those headers are required.
		/// </remarks>
		/// <param name="messageKey">The local membership key.</param>
		/// <param name="part">A text part from the cached body structure.</param>
		/// <param name="cancellationToken">Cancels reading the cached entity.</param>
		/// <returns>A caller-owned text part, or null when complete text is unavailable.</returns>
		/// <exception cref="ArgumentNullException">
		/// The part is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The key is empty or the section is invalid.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account is disposed.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// The cached original does not contain this section.
		/// </exception>
		/// <exception cref="IOException">
		/// A cache file could not be read.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to a cache file was denied.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference is invalid.
		/// </exception>
		/// <exception cref="FormatException">
		/// A cached entity could not be parsed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Cancellation was requested.
		/// </exception>
		public async Task<TextPart?> GetCachedSearchTextAsync (Guid messageKey, BodyPartText part, CancellationToken cancellationToken = default)
		{
			var entity = await GetCachedBodyPartAsync (messageKey, part, cancellationToken).ConfigureAwait (false);

			if (entity == null) {
				var path = PartPath (messageKey, "preview." + GetSection (part));

				if (!File.Exists (path))
					return null;

				using var stream = OpenCachedStream (path);
				entity = await MimeEntity.LoadAsync (stream, cancellationToken).ConfigureAwait (false);
			}

			if (entity is TextPart text)
				return text;

			entity.Dispose ();
			return null;
		}

		async Task<MimeEntity> ReadCachedPartAsync (Guid messageKey, string section, CancellationToken cancellationToken)
		{
			if (File.Exists (ContentPath (messageKey))) {
				using var stream = OpenContent (messageKey);
				using var message = await MimeMessage.LoadAsync (stream, cancellationToken).ConfigureAwait (false);
				using var iter = new MimeIterator (message);

				while (iter.MoveNext ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (iter.PathSpecifier != section)
						continue;

					// Detach ownership before disposing the rest of the parsed tree.
					var entity = iter.Current;

					if (iter.Parent is Multipart parent)
						parent.Remove (entity);
					else if (iter.Parent is MessagePart embedded)
						embedded.Message!.Body = null;
					else
						message.Body = null;

					return entity;
				}

				throw new MessageNotFoundException ("No such section in the cached message.");
			}

			using var cached = OpenCachedStream (PartPath (messageKey, section));

			return await MimeEntity.LoadAsync (cached, cancellationToken).ConfigureAwait (false);
		}

		void CancelContentWait ((Guid Message, string? Section) key, TaskCompletionSource<bool> waiter, CancellationToken cancellationToken)
		{
			lock (notificationLock) {
				if (contentWaiters.TryGetValue (key, out var waiters) && waiters.Remove (waiter)) {
					waiter.TrySetCanceled (cancellationToken);

					if (waiters.Count == 0)
						RemoveContentWaiters (key);
				}
			}
		}

		void RemoveContentWaiters ((Guid Message, string? Section) key)
		{
			contentWaiters.Remove (key);

			if (contentWaiters.Count == 0 && searches.Count == 0 && !requestedPage.HasValue)
				contentRequested = CreateNotification ();
		}

		/// <summary>
		/// Request missing previews and named headers for a displayed page of cached messages.
		/// </summary>
		/// <remarks>
		/// The synchronization worker processes this hint asynchronously. A new hint replaces
		/// any page not yet being fetched. A stale mailbox generation or missing membership is
		/// skipped. Observe <see cref="Revision"/> and read the cached page again after it changes.
		/// Passing an empty list clears the pending hint.
		/// </remarks>
		/// <param name="folderKey">The cached mailbox containing the page.</param>
		/// <param name="uids">Server UIDs from the displayed summaries, including their common UIDVALIDITY.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="uids"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The mailbox key is empty, or a UID is invalid, missing UIDVALIDITY, or from a different generation.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		public void RequestSummaryPage (Guid folderKey, IList<UniqueId> uids)
		{
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			if (folderKey == Guid.Empty)
				throw new ArgumentException ("Expected a cached mailbox key.", nameof (folderKey));

			var page = uids.ToArray ();

			if (page.Any (uid => !uid.IsValid || uid.Validity == 0 || uid.Validity != page[0].Validity))
				throw new ArgumentException ("Expected UIDs from one known mailbox generation.", nameof (uids));

			lock (notificationLock) {
				ThrowIfDisposed ();

				requestedPage = page.Length > 0 ? (folderKey, page) : null;

				if (requestedPage.HasValue)
					contentRequested.TrySetResult (0);
				else if (contentWaiters.Count == 0 && searches.Count == 0 && contentRequested.Task.IsCompleted)
					contentRequested = CreateNotification ();
			}
		}

		Task GetContentSignal ()
		{
			lock (notificationLock)
				return contentRequested.Task;
		}

		bool IsCurrentPage (IList<UniqueId> page)
		{
			lock (notificationLock)
				return ReferenceEquals (requestedPage?.Uids, page);
		}

		async Task DownloadWorkerContentAsync (ImapClient client, (Guid Message, string? Section) key, CancellationToken cancellationToken, bool gateHeld = false)
		{
			Exception? error = null;

			try {
				await DownloadContentAsync (client, key.Message, key.Section, cancellationToken, gateHeld).ConfigureAwait (false);
			} catch (Exception ex) when (ex is MessageNotFoundException || ex is FolderNotFoundException ||
				ex is ImapCommandException || (ex is InvalidOperationException && client.IsAuthenticated)) {
				error = ex;
			}

			// Another caller may have joined the request while FETCH was in flight.
			lock (notificationLock) {
				if (contentWaiters.TryGetValue (key, out var waiters)) {
					foreach (var waiter in waiters) {
						if (error == null)
							waiter.TrySetResult (true);
						else
							waiter.TrySetException (error);
					}

					RemoveContentWaiters (key);
				}
			}
		}

		async Task ServeSearchReaderAsync (ImapClient client, CancellationToken cancellationToken)
		{
			(Guid Message, string? Section) key;

			lock (notificationLock) {
				if (contentWaiters.Count == 0)
					return;

				key = contentWaiters.First ().Key;
			}

			// One foreground request per boundary: neither the reader nor SEARCH
			// can starve the other. The search already owns the account gate.
			await DownloadWorkerContentAsync (client, key, cancellationToken, gateHeld: true).ConfigureAwait (false);
		}

		async Task ProcessContentRequestsAsync (ImapClient client, CancellationToken cancellationToken)
		{
			while (true) {
				(Guid Message, string? Section) key;
				(Guid Folder, UniqueId[] Uids)? page;
				WorkerSearch? search;

				lock (notificationLock) {
					search = contentWaiters.Count == 0 ? searches.First?.Value : null;

					if (search != null)
						searches.RemoveFirst ();

					page = contentWaiters.Count == 0 && search == null ? requestedPage : null;

					if (contentWaiters.Count == 0 && !page.HasValue && search == null)
						return;

					key = contentWaiters.Count == 0 ? default : contentWaiters.First ().Key;
				}

				if (search != null) {
					try {
						await search.Run (client, cancellationToken).ConfigureAwait (false);
					} catch (OperationCanceledException ex) {
						search.Fail (ex);
						cancellationToken.ThrowIfCancellationRequested ();
					} catch (Exception ex) {
						search.Fail (ex);

						if (!(ex is ImapCommandException || ex is KeyNotFoundException || ex is NotSupportedException ||
							(ex is InvalidOperationException && client.IsAuthenticated)))
							throw;
					} finally {
						lock (notificationLock) {
							if (searches.Count == 0 && contentWaiters.Count == 0 && !requestedPage.HasValue)
								contentRequested = CreateNotification ();
						}
					}

					continue;
				}

				if (!page.HasValue) {
					await DownloadWorkerContentAsync (client, key, cancellationToken).ConfigureAwait (false);
					continue;
				}

				try {
					await RefreshCachedPageAsync (client, page.Value.Folder, page.Value.Uids, cancellationToken).ConfigureAwait (false);
				} catch (Exception ex) when (ex is FolderIdentityException || ex is FolderNotFoundException || ex is ImapCommandException) {
					pageErrors?.Report (ex);
				}

				lock (notificationLock) {
					if (requestedPage?.Uids == page.Value.Uids) {
						requestedPage = null;

						if (contentWaiters.Count == 0 && searches.Count == 0)
							contentRequested = CreateNotification ();
					}
				}
			}
		}

		enum SyncWakeReason
		{
			Poll,
			WatchedFolder,
			Local
		}

		async Task<SyncWakeReason> WaitForSyncAsync (ImapClient client, OfflineImapFolder? folder, Task selectionChanged,
			bool useIdle, long last, TimeSpan interval, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			timeout.CancelAfter (interval);

			var content = GetContentSignal ();

			if (!useIdle || folder == null || !client.Capabilities.Contains (ImapCapability.Idle)) {
				try {
					var localChange = WaitForChangeAsync (last, timeout.Token);

					await Task.WhenAny (localChange, selectionChanged, content).ConfigureAwait (false);

					if (selectionChanged.IsCompleted)
						return SyncWakeReason.WatchedFolder;

					if (content.IsCompleted)
						return SyncWakeReason.Local;

					await localChange.ConfigureAwait (false);
				} catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested) {
					return SyncWakeReason.Poll;
				} finally {
					timeout.Cancel ();
				}

				return SyncWakeReason.Local;
			}

			var remote = ResolveFolder (client, folder);

			if (!remote.IsOpen)
				await remote.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

			bool folderChanged = false;
			EventHandler<EventArgs> changed = (sender, args) => {
				folderChanged = true;
				timeout.Cancel ();
			};

			remote.CountChanged += changed;
			remote.MessageFlagsChanged += changed.Invoke;
			remote.MessagesVanished += changed.Invoke;

			try {
				// Stop IDLE with its done token, not by aborting the IMAP connection.
				var localChange = WaitForChangeAsync (last, timeout.Token);
				var idle = client.IdleAsync (timeout.Token, cancellationToken);

				await Task.WhenAny (localChange, idle, selectionChanged, content).ConfigureAwait (false);

				bool timedOut = timeout.IsCancellationRequested && !folderChanged;
				timeout.Cancel ();

				await idle.ConfigureAwait (false);

				cancellationToken.ThrowIfCancellationRequested ();

				if (folderChanged || selectionChanged.IsCompleted)
					return SyncWakeReason.WatchedFolder;

				if (timedOut)
					return SyncWakeReason.Poll;

				return content.IsCompleted || Revision != last ? SyncWakeReason.Local : SyncWakeReason.WatchedFolder;
			} finally {
				timeout.Cancel ();

				remote.CountChanged -= changed;
				remote.MessageFlagsChanged -= changed.Invoke;
				remote.MessagesVanished -= changed.Invoke;
			}
		}

		async Task<(OfflineImapFolder?, Task)> RefreshScheduledFoldersAsync (ImapClient client, bool discovered,
			OrderBy[]? firstPageOrder, int pageSize, CancellationToken cancellationToken)
		{
			var pending = new Dictionary<Guid, FolderRefreshWork> ();

			try {
				return await RefreshScheduledFoldersAsync (client, discovered, firstPageOrder, pageSize, pending, cancellationToken).ConfigureAwait (false);
			} finally {
				foreach (var work in pending.Values)
					DiscardSavedDelta (work);
			}
		}

		async Task<(OfflineImapFolder?, Task)> RefreshScheduledFoldersAsync (ImapClient client, bool discovered,
			OrderBy[]? firstPageOrder, int pageSize, Dictionary<Guid, FolderRefreshWork> pending, CancellationToken cancellationToken)
		{
			var queue = new Queue<Guid> ();

			if (discovered) {
				foreach (var folder in GetServerFolders ().Where (folder => (folder.Attributes & Unselectable) == 0)) {
					pending.Add (folder.Key, new FolderRefreshWork ());
					queue.Enqueue (folder.Key);
				}
			}

			OfflineImapFolder? watched;
			Guid? lastWatched = null;
			Task selectionChanged;

			do {
				cancellationToken.ThrowIfCancellationRequested ();
				await ProcessContentRequestsAsync (client, cancellationToken).ConfigureAwait (false);

				watched = GetWatchedFolder (client, out selectionChanged);

				if (watched != null && watched.Key != lastWatched) {
					if (!pending.ContainsKey (watched.Key)) {
						pending.Add (watched.Key, new FolderRefreshWork ());
						queue.Enqueue (watched.Key);
					}

					if (firstPageOrder != null) {
						try {
							await RefreshFirstPageAsync (client, watched.Key, firstPageOrder, pageSize, cancellationToken).ConfigureAwait (false);
						} catch (FolderIdentityException) when (discovered) {
							// Only the folder refresh after discovery can reconcile a generation reset.
						}
					}
				}

				lastWatched = watched?.Key;

				if (selectionChanged.IsCompleted || GetContentSignal ().IsCompleted)
					continue;

				while (queue.Count > 0 && !pending.ContainsKey (queue.Peek ()))
					queue.Dequeue ();

				if (queue.Count == 0)
					break;

				var key = watched != null && pending.ContainsKey (watched.Key) ? watched.Key : queue.Peek ();

				if (await RefreshOneFolderAsync (client, key, !discovered, cancellationToken, pending[key], selectionChanged).ConfigureAwait (false)) {
					DiscardSavedDelta (pending[key]);
					pending.Remove (key);
				}
			} while (pending.Count > 0);

			return (watched, selectionChanged);
		}

		/// <summary>
		/// Run a serialized background connection until canceled. Authentication failures propagate to
		/// the caller; network failures reconnect with backoff. Stop the worker before disposing the account.
		/// </summary>
		/// <remarks>
		/// The worker owns its connection. Local edits remain available when the connection is
		/// lost.
		/// </remarks>
		/// <param name="options">The connection factory and synchronization settings.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>A task representing the lifetime of the synchronization worker.</returns>
		/// <exception cref="ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null"/>.</para>
		/// <para>-or-</para>
		/// <para>The connection factory returned <see langword="null"/>.</para>
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <para>The poll interval is outside the range of 1 to 2,147,483,647 milliseconds.</para>
		/// <para>-or-</para>
		/// <para>The maximum retry delay is outside the range of 1 to 2,147,483,647 milliseconds.</para>
		/// <para>-or-</para>
		/// <para>A first-page order was specified with a page size less than one.</para>
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>Another worker is already running.</para>
		/// <para>-or-</para>
		/// <para>A mailbox identity could not be verified.</para>
		/// </exception>
		/// <exception cref="MailKit.Security.AuthenticationException">
		/// The connection factory failed to authenticate with the server.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox no longer exists.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// A message selected for download no longer exists.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// An IMAP command failed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred that was not handled by reconnecting.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public async Task RunAsync (OfflineImapSyncOptions options, CancellationToken cancellationToken)
		{
			if (options == null)
				throw new ArgumentNullException (nameof (options));

			var poll = options.PollInterval;
			var max = options.MaxRetryDelay;
			int pageSize = options.FirstPageSize;
			var firstPageOrder = options.FirstPageOrder?.ToArray ();

			if (firstPageOrder != null && pageSize < 1)
				throw new ArgumentOutOfRangeException (nameof (options));

			if (poll.TotalMilliseconds < 1 || poll.TotalMilliseconds > int.MaxValue || max.TotalMilliseconds < 1 || max.TotalMilliseconds > int.MaxValue)
				throw new ArgumentOutOfRangeException (nameof (options));

			if (Interlocked.CompareExchange (ref worker, 1, 0) != 0)
				throw new InvalidOperationException ("The account already has an active worker.");

			Exception? workerError = null;

			try {
				pageErrors = options.ConnectionErrors;
				var retry = Math.Min (1000, max.TotalMilliseconds);

				while (true) {
					ThrowIfDisposed ();

					cancellationToken.ThrowIfCancellationRequested ();

					try {
						using var client = await options.ConnectAsync (cancellationToken).ConfigureAwait (false);
						var sinceDiscovery = new Stopwatch ();
						var reason = SyncWakeReason.Poll;

						while (true) {
							var watched = GetWatchedFolder (client, out var selectionChanged);

							if (reason == SyncWakeReason.WatchedFolder && sinceDiscovery.Elapsed < poll) {
								if (watched == null) {
									reason = SyncWakeReason.Poll;
								} else {
									try {
										(watched, selectionChanged) = await RefreshScheduledFoldersAsync (client, false, firstPageOrder, pageSize, cancellationToken).ConfigureAwait (false);
									} catch (FolderIdentityException) {
										reason = SyncWakeReason.Poll;
									} catch (FolderNotFoundException) {
										reason = SyncWakeReason.Poll;
									}
								}
							}

							if (reason == SyncWakeReason.Poll || sinceDiscovery.Elapsed >= poll) {
								await DiscoverFoldersAsync (client, cancellationToken).ConfigureAwait (false);

								(watched, selectionChanged) = await RefreshScheduledFoldersAsync (client, true, firstPageOrder, pageSize, cancellationToken).ConfigureAwait (false);

								sinceDiscovery.Restart ();
							}

							await ProcessContentRequestsAsync (client, cancellationToken).ConfigureAwait (false);
							await ReplayAsync (client, true, cancellationToken).ConfigureAwait (false);

							retry = Math.Min (1000, max.TotalMilliseconds);

							long last = Revision;
							var remaining = poll - sinceDiscovery.Elapsed;

							if (remaining <= TimeSpan.Zero)
								reason = SyncWakeReason.Poll;
							else if (selectionChanged.IsCompleted)
								reason = SyncWakeReason.WatchedFolder;
							else if (HasPendingReplay ())
								reason = SyncWakeReason.Local;
							else
								reason = await WaitForSyncAsync (client, watched, selectionChanged, options.UseIdle, last, remaining, cancellationToken).ConfigureAwait (false);
						}

					} catch (Exception ex) when (ex is SocketException || ex is ServiceNotConnectedException || ex is ImapProtocolException || ex is IOException && ex.InnerException is SocketException) {
						cancellationToken.ThrowIfCancellationRequested ();

						options.ConnectionErrors?.Report (ex);

						await Task.Delay (TimeSpan.FromMilliseconds (retry), cancellationToken).ConfigureAwait (false);

						retry = Math.Min (retry * 2, max.TotalMilliseconds);
					}
				}
			} catch (Exception ex) {
				workerError = ex;
				throw;
			} finally {
				lock (notificationLock) {
					foreach (var waiter in contentWaiters.Values.SelectMany (list => list)) {
						if (workerError is OperationCanceledException || workerError == null)
							waiter.TrySetCanceled ();
						else
							waiter.TrySetException (workerError);
					}

					contentWaiters.Clear ();

					foreach (var request in searches)
						request.Fail (workerError);

					searches.Clear ();
					pageErrors = null;
					requestedPage = null;
					contentRequested = CreateNotification ();

					Interlocked.Exchange (ref worker, 0);
				}
			}
		}

		void GetContentPins (out HashSet<Guid> messages, out HashSet<Guid> parts)
		{
			lock (loadLock) {
				var store = ReplayStore;
				var operations = store != null ? deferredJournal : state.Operations;
				var keys = new HashSet<Guid> ();

				foreach (var op in operations)
					IncludeMessageKeys (keys, op);

				messages = keys;
				parts = new HashSet<Guid> (keys);

				if (keys.Count == 0)
					return;

				// Use the baseline, not the projection: a move may already hide its
				// source, and a previous, confirmed copy may own no part files itself.
				var rows = store != null ? keys.Select (store.FindMessage) : state.Messages.Where (m => keys.Contains (m.Key));

				foreach (var row in rows) {
					if (row != null && row.PartCacheKey != Guid.Empty)
						parts.Add (row.PartCacheKey);
				}
			}
		}

		static bool IsPinned (FileInfo link, HashSet<Guid> messages, HashSet<Guid> parts)
		{
			int dot = link.Name.IndexOf ('.');

			return dot != -1 && Guid.TryParseExact (link.Name.Substring (0, dot), "N", out var key) &&
				(link.Extension == ".part" ? parts : messages).Contains (key);
		}

		/// <summary>
		/// Remove least recently accessed downloaded bodies until they fit in the given byte budget.
		/// Content involved in pending, uncertain or conflicted operations is never evicted.
		/// </summary>
		/// <remarks>
		/// The remaining content may exceed the requested budget if journal entries still need it
		/// for replay. Evicting a blob also removes its search terms, including those shared by copies.
		/// </remarks>
		/// <param name="byteBudget">The target maximum number of bytes of cached message content.</param>
		/// <returns>The number of bytes of cached content remaining after trimming.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="byteBudget"/> is negative.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference does not contain a valid digest.
		/// </exception>
		/// <exception cref="FormatException">
		/// A content reference file name does not contain a valid message key.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		public long TrimContent (long byteBudget)
		{
			if (byteBudget < 0)
				throw new ArgumentOutOfRangeException (nameof (byteBudget));

			gate.Wait ();

			try {
				ThrowIfDisposed ();

				GetContentPins (out var messages, out var parts);

				var directory = new DirectoryInfo (bodies);
				var references = directory.GetFiles ("*.ref").Concat (directory.GetFiles ("*.part")).ToLookup (file => BlobPath (file.FullName), StringComparer.Ordinal);
				var files = directory.GetFiles ("*.blob").Concat (directory.GetFiles ("*.auto")).OrderBy (file => file.LastAccessTimeUtc).ToArray ();
				var total = files.Sum (file => file.Length);

				foreach (var file in files) {
					if (total <= byteBudget)
						break;

					if (file.Extension == ".auto") {
						if (!IsPinned (file, messages, parts) && database is OfflineImapDatabase { HasPrefetchedContent: true } cache) {
							var size = file.Length;
							RemovePrefetched (cache, Guid.ParseExact (Path.GetFileNameWithoutExtension (file.Name), "N"));
							total -= size;
						}
						continue;
					}

					var links = references[file.FullName];

					if (!links.Any (link => IsPinned (link, messages, parts))) {
						var length = file.Length;

						foreach (var link in links) {
							link.Delete ();
							RecordContentChange (link.Name);
						}

						file.Delete ();
						total -= length;

						if (database is OfflineImapDatabase store) {
							lock (loadLock)
								store.RemoveIndexedContent (file.Name);
						}
					}
				}

				return total;
			} finally {
				gate.Release ();
			}
		}
	}
}
