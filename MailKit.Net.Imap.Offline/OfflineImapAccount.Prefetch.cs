//
// OfflineImapAccount.Prefetch.cs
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
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
// EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
// MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.
// IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY
// CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT,
// TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE
// SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
//

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

using MailKit.Search;

namespace MailKit.Net.Imap.Offline {
	public sealed partial class OfflineImapAccount
	{
		// A speculative original has a single owner. Expiring it must never delete a
		// shared blob, a journal attachment or an original downloaded by the reader.
		string PrefetchPath (Guid key)
		{
			return Path.Combine (bodies, key.ToString ("N") + ".auto");
		}

		void RemovePrefetched (OfflineImapDatabase store, Guid key)
		{
			var path = PrefetchPath (key);

			File.Delete (path);
			RecordContentChange (path);
			lock (loadLock) {
				store.RemoveIndexedContent (Path.GetFileName (path));
				store.ReleasePrefetch (key);
			}
		}

		void RetainPrefetched (Guid key)
		{
			if (database is not OfflineImapDatabase { HasPrefetchedContent: true } store || protector != null)
				return;

			var path = PrefetchPath (key);

			if (!File.Exists (path))
				return;

			using (var stream = OpenBlob (path))
				CacheContent (key, stream);

			RemovePrefetched (store, key);
		}

		/// <summary>
		/// Open an original for the reader, retaining it outside the automatic download budget.
		/// </summary>
		/// <remarks>
		/// This never contacts the server. Ordinary cache trimming can still remove the retained
		/// message. Use <see cref="OpenContent"/> for searches that should not retain results.
		/// </remarks>
		/// <param name="key">The local membership key.</param>
		/// <param name="cancellationToken">Cancels waiting for the cache writer.</param>
		/// <returns>The original MIME stream, owned by the caller.</returns>
		/// <exception cref="ArgumentException">
		/// The local membership key is empty.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account was disposed.
		/// </exception>
		/// <exception cref="FileNotFoundException">
		/// No original is cached.
		/// </exception>
		/// <exception cref="IOException">
		/// The original could not be read or retained.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The cached reference is invalid.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the cache was denied.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The cache budget or index could not be updated.
		/// </exception>
		public Stream OpenRetainedContent (Guid key, CancellationToken cancellationToken = default)
		{
			RequiredKey (key);
			cancellationToken.ThrowIfCancellationRequested ();

			if (database is not OfflineImapDatabase { HasPrefetchedContent: true } || !File.Exists (PrefetchPath (key)))
				return OpenContent (key);

			gate.Wait (cancellationToken);

			try {
				ThrowIfDisposed ();
				RetainPrefetched (key);
				return OpenContent (key);
			} finally {
				gate.Release ();
			}
		}

		bool HasCachedBody (Guid key, BodyPart part)
		{
			if (part is BodyPartMultipart multipart)
				return multipart.BodyParts.Count > 0 && multipart.BodyParts.All (child => HasCachedBody (key, child));

			if (part is not BodyPartText text || text.IsAttachment)
				return false;

			var section = GetSection (text);

			return File.Exists (PartReferencePath (key, section)) || File.Exists (PartReferencePath (key, "preview." + section));
		}

		bool NeedsOriginal (OfflineImapMessageSummary summary)
		{
			if (File.Exists (ContentPath (summary.Key)))
				return false;

			if (summary.Body == null)
				return true;

			var key = GetCachedMembership (summary.Key)?.PartCacheKey;

			return key.HasValue && !HasCachedBody (key.Value == Guid.Empty ? summary.Key : key.Value, summary.Body);
		}

		ImapFolder SelectedPrefetchFolder (ImapClient client, Guid key, uint validity)
		{
			var folder = GetQueryFolder (key);
			var remote = ResolveFolder (client, folder);

			if (!remote.IsOpen || folder.UidValidity != validity || remote.UidValidity != validity ||
				(folder.ServerId != null && remote.Id != folder.ServerId))
				throw new FolderIdentityException ();

			return remote;
		}

		async Task TrimPrefetchedAsync (OfflineImapDatabase store, long budget, CancellationToken cancellationToken)
		{
			const int batchSize = 32;
			var expire = new List<Guid> (batchSize);

			do {
				await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

				try {
					expire.Clear ();
					lock (loadLock) {
						ThrowIfDisposed ();
						long excess = store.PrefetchedBytes () - budget;

						if (excess <= 0)
							return;

						GetContentPins (out var pinned, out _);
						foreach (var item in store.OldestPrefetched ()) {
							cancellationToken.ThrowIfCancellationRequested ();
							if (pinned.Contains (item.Key))
								continue;

							expire.Add (item.Key);
							excess -= item.Size;
							if (excess <= 0 || expire.Count == batchSize)
								break;
						}
					}

					foreach (var key in expire) {
						cancellationToken.ThrowIfCancellationRequested ();
						RemovePrefetched (store, key);
					}
				} finally {
					gate.Release ();
				}
			} while (expire.Count == batchSize);
		}

		List<OfflineImapMessageSummary> PlanPrefetch (OfflineImapDatabase store, IEnumerable<OfflineImapMessageSummary> candidates,
			long available, List<Guid> expire, CancellationToken cancellationToken)
		{
			var selected = new List<OfflineImapMessageSummary> ();
			using var oldest = store.OldestPrefetched ().GetEnumerator ();
			HashSet<Guid>? pinned = null;
			int committed = 0;

			foreach (var summary in candidates) {
				cancellationToken.ThrowIfCancellationRequested ();
				long size = summary.Size!.Value;

				while (size > available && oldest.MoveNext ()) {
					var victim = oldest.Current;

					cancellationToken.ThrowIfCancellationRequested ();
					// A crash between reservation and publication can leave a charge without a file.
					if (victim.Received >= summary.InternalDate!.Value.UtcDateTime.Ticks && File.Exists (PrefetchPath (victim.Key)))
						break;

					if (pinned == null)
						GetContentPins (out pinned, out _);
					if (pinned.Contains (victim.Key))
						continue;

					expire.Add (victim.Key);
					available += victim.Size;
				}

				if (size > available)
					break;

				available -= size;
				committed = expire.Count;
				selected.Add (summary);
			}

			// Never displace existing mail for a candidate that still wouldn't fit.
			expire.RemoveRange (committed, expire.Count - committed);
			return selected;
		}

		void PublishPrefetch (OfflineImapDatabase store, OfflineImapMessageSummary summary, byte[] bytes)
		{
			var path = PrefetchPath (summary.Key);
			var temporary = path + ".tmp";

			try {
				File.WriteAllBytes (temporary, bytes);
				lock (loadLock)
					store.ReservePrefetch (summary.Key, summary.InternalDate!.Value.UtcDateTime.Ticks, bytes.Length);

				File.Move (temporary, path);
				RecordContentChange (path);
				contentIndexer?.QueueReference (path);
			} finally {
				File.Delete (temporary);
			}
		}

		/// <summary>
		/// Fetch one batch of missing small originals without setting the seen flag.
		/// </summary>
		/// <remarks>
		/// Use a dedicated client with the folder already selected. The caller owns the client.
		/// Only cached memberships with a known size and internal date qualify. Older automatic
		/// downloads across this account can expire to admit newer mail. Normal downloads,
		/// journal pins and server mail are never removed. A reduced budget also expires older
		/// copies when every UID in the batch is already cached. The budget counts original MIME
		/// bytes, including attachments, not index or filesystem overhead. Committed files
		/// survive cancellation and restart. Protected and custom stores are skipped.
		/// </remarks>
		/// <param name="client">An authenticated IMAP client for this account.</param>
		/// <param name="folderKey">The selected folder's cache key.</param>
		/// <param name="uids">Distinct UIDs with the same nonzero validity, up to <see cref="SummaryFetchBatchSize"/>.</param>
		/// <param name="maxMessageSize">Maximum original size in bytes.</param>
		/// <param name="byteBudget">Maximum bytes of automatic originals for the account.</param>
		/// <param name="cancellationToken">Cancels the download or remaining cache writes.</param>
		/// <returns>The number of new originals cached.</returns>
		/// <exception cref="ArgumentNullException">
		/// The client or UID list is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The folder key is empty or the UIDs are invalid, duplicated or from different generations.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A limit is not positive or the batch is too large.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The client or account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder is unknown.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The client is not authenticated or the selected mailbox identity has changed.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server rejected the fetch.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server returned an invalid response.
		/// </exception>
		/// <exception cref="IOException">
		/// A network or cache I/O error occurred.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the cache was denied.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The cache could not be read or updated.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public async Task<int> PrefetchMessagesAsync (ImapClient client, Guid folderKey, IList<UniqueId> uids, int maxMessageSize,
			long byteBudget, CancellationToken cancellationToken = default)
		{
			RequiredKey (folderKey);
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));
			if (uids.Count > WorkerFetchBatchSize)
				throw new ArgumentOutOfRangeException (nameof (uids));
			if (maxMessageSize <= 0)
				throw new ArgumentOutOfRangeException (nameof (maxMessageSize));
			if (byteBudget <= 0)
				throw new ArgumentOutOfRangeException (nameof (byteBudget));

			CheckImapClient (client);
			ThrowIfDisposed ();
			cancellationToken.ThrowIfCancellationRequested ();

			if (uids.Count == 0 || protector != null || database is not OfflineImapDatabase store)
				return 0;

			uint validity = uids[0].Validity;
			if (validity == 0 || uids.Any (uid => uid.Validity != validity))
				throw new ArgumentException ("Expected UIDs with the same nonzero UIDVALIDITY.", nameof (uids));

			var snapshot = CreateQuerySnapshot (folderKey, validity, uids);
			var page = snapshot.GetCachedPage (this, 0, snapshot.Count, cancellationToken);
			var candidates = page.Rows.Select (row => row.Summary).Where (item => item.Size is > 0 && item.Size <= maxMessageSize &&
				item.Size <= byteBudget && item.InternalDate.HasValue && (item.Flags & MessageFlags.Deleted) == 0 && NeedsOriginal (item))
				.OrderByDescending (item => item.InternalDate).ToList ();

			ImapFolder remote;
			long available;

			lock (loadLock) {
				remote = SelectedPrefetchFolder (client, folderKey, validity);
				available = byteBudget - store.PrefetchedBytes ();
			}

			if (available < 0) {
				await TrimPrefetchedAsync (store, byteBudget, cancellationToken).ConfigureAwait (false);
				lock (loadLock)
					available = byteBudget - store.PrefetchedBytes ();
			}

			if (candidates.Count == 0 || available < 0)
				return 0;

			List<OfflineImapMessageSummary> planned;

			lock (loadLock)
				planned = PlanPrefetch (store, candidates, available, new List<Guid> (), cancellationToken);

			if (planned.Count == 0)
				return 0;

			// Do not hold the cache writer gate across network I/O. A foreground open,
			// mailbox reset or canceled FETCH must not displace a usable cached original.
			var requested = planned.ToDictionary (item => item.UniqueId.Id);
			var received = new Dictionary<uint, byte[]> ();
			var ids = new UniqueIdSet (planned.Select (item => item.UniqueId), SortOrder.Ascending);

			await remote.GetStreamsAsync (ids, async (_, _, uid, stream, token) => {
				if (uid.Validity != validity || !requested.TryGetValue (uid.Id, out var item) || stream.Length != item.Size ||
					received.ContainsKey (uid.Id))
					return;

				var bytes = new byte[(int) stream.Length];
				using var buffer = new MemoryStream (bytes, true);

				await stream.CopyToAsync (buffer, 81920, token).ConfigureAwait (false);
				if (buffer.Position == item.Size)
					received.Add (uid.Id, bytes);
			}, cancellationToken).ConfigureAwait (false);

			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);
			try {
				var expire = new List<Guid> ();

				lock (loadLock) {
					if (SelectedPrefetchFolder (client, folderKey, validity) != remote)
						throw new FolderIdentityException ();

					var current = planned.Where (item => received.ContainsKey (item.UniqueId.Id) &&
						GetCachedMembership (item.Key) is { } row && row.FolderKey == folderKey && row.Uid == item.UniqueId.Id &&
						(row.Flags & MessageFlags.Deleted) == 0 && NeedsOriginal (item));
					planned = PlanPrefetch (store, current, byteBudget - store.PrefetchedBytes (), expire, cancellationToken);
				}

				foreach (var key in expire) {
					cancellationToken.ThrowIfCancellationRequested ();
					RemovePrefetched (store, key);
				}

				foreach (var item in planned) {
					cancellationToken.ThrowIfCancellationRequested ();
					PublishPrefetch (store, item, received[item.UniqueId.Id]);
				}

				return planned.Count;
			} finally {
				gate.Release ();
			}
		}
	}
}
