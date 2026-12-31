//
// OfflineImapAccount.Query.cs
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
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using MailKit.Search;

namespace MailKit.Net.Imap.Offline {
	public partial class OfflineImapAccount
	{
		OfflineImapDatabase HeaderIndexStore (Guid folderKey, uint uidValidity, string policyId, CancellationToken cancellationToken)
		{
			RequiredKey (folderKey);

			if (uidValidity == 0)
				throw new ArgumentOutOfRangeException (nameof (uidValidity));

			if (string.IsNullOrWhiteSpace (policyId))
				throw new ArgumentException ("A header index policy identifier is required.", nameof (policyId));

			ThrowIfDisposed ();
			cancellationToken.ThrowIfCancellationRequested ();

			if (database is not OfflineImapDatabase store)
				throw new NotSupportedException ("Header indexes require a SQLite cache.");

			var folder = store.FindFolder (folderKey) ?? throw new KeyNotFoundException ("Unknown mailbox.");

			if (folder.UidValidity != uidValidity)
				throw new FolderIdentityException ();

			return store;
		}

		/// <summary>
		/// Gets the coverage of an application-defined header index in the SQLite cache.
		/// </summary>
		/// <remarks>
		/// The token survives additions and restarts but changes when an indexed membership or
		/// its cached header values are lost. Only reuse a verified UID inventory with the same
		/// token. The count alone does not establish which UIDs are present.
		/// </remarks>
		/// <param name="folderKey">The cached mailbox key.</param>
		/// <param name="uidValidity">The expected nonzero mailbox generation.</param>
		/// <param name="policyId">Stable identifier for the field set and projection, including its version.</param>
		/// <param name="cancellationToken">Cancels before reading the index.</param>
		/// <returns>The loss token and count of indexed UIDs, including checked nonmatches.</returns>
		/// <exception cref="ArgumentException">The key, generation or policy identifier is invalid.</exception>
		/// <exception cref="KeyNotFoundException">The mailbox is unknown.</exception>
		/// <exception cref="InvalidOperationException">The generation changed.</exception>
		/// <exception cref="NotSupportedException">The account does not use SQLite.</exception>
		/// <exception cref="ObjectDisposedException">The account was disposed.</exception>
		/// <exception cref="OperationCanceledException">The operation was canceled.</exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">The index could not be opened.</exception>
		public (Guid Token, int Count) GetHeaderIndexCoverage (Guid folderKey, uint uidValidity, string policyId, CancellationToken cancellationToken = default)
		{
			lock (loadLock) {
				var store = HeaderIndexStore (folderKey, uidValidity, policyId, cancellationToken);
				var index = store.GetHeaderIndex (folderKey, uidValidity, policyId);

				return (index.Token, index.Count);
			}
		}

		/// <summary>
		/// Indexes a batch of cached header values without contacting the server.
		/// </summary>
		/// <remarks>
		/// Only unindexed UIDs with all requested fields checked are projected. An absent
		/// field is complete if the server returned no values for it. Cancellation rolls
		/// back this batch without discarding earlier batches. Only the projected key is
		/// stored in the index; do not return sensitive values as keys.
		/// </remarks>
		/// <param name="folderKey">The cached mailbox key.</param>
		/// <param name="uids">Distinct server UIDs from one nonzero generation, up to <see cref="MembershipSeedBatchSize"/>.</param>
		/// <param name="policyId">Stable identifier; change it if the fields or selector change.</param>
		/// <param name="fields">Required header names.</param>
		/// <param name="selector">Deterministic projection of these fields, or null for a nonmatch. Must not access the account.</param>
		/// <param name="cancellationToken">Cancels the batch.</param>
		/// <returns>UIDs whose membership or requested headers are missing.</returns>
		/// <exception cref="ArgumentNullException">The UIDs, fields or selector are null.</exception>
		/// <exception cref="ArgumentException">The key, batch, policy identifier or fields are invalid.</exception>
		/// <exception cref="KeyNotFoundException">The mailbox is unknown.</exception>
		/// <exception cref="InvalidOperationException">The generation changed.</exception>
		/// <exception cref="NotSupportedException">The account does not use SQLite.</exception>
		/// <exception cref="ObjectDisposedException">The account was disposed.</exception>
		/// <exception cref="OperationCanceledException">The operation was canceled.</exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">The index could not be updated.</exception>
		public IList<UniqueId> IndexCachedHeaders (Guid folderKey, UniqueId[] uids, string policyId, HeaderSet fields,
			Func<MimeKit.HeaderList, string?> selector, CancellationToken cancellationToken = default)
		{
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			if (fields == null)
				throw new ArgumentNullException (nameof (fields));

			if (selector == null)
				throw new ArgumentNullException (nameof (selector));

			if (fields.Count == 0 || fields.Exclude)
				throw new ArgumentException ("Expected a nonempty set of included headers.", nameof (fields));

			if (uids.Length == 0 || uids.Length > MembershipSeedBatchSize || uids.Any (uid => !uid.IsValid || uid.Validity != uids[0].Validity) ||
				uids.Distinct ().Count () != uids.Length)
				throw new ArgumentException ("Expected a batch of distinct UIDs from one generation.", nameof (uids));

			lock (loadLock) {
				var store = HeaderIndexStore (folderKey, uids[0].Validity, policyId, cancellationToken);
				var index = store.GetHeaderIndex (folderKey, uids[0].Validity, policyId);

				return store.IndexHeaders (index.Id, folderKey, uids, fields, selector, cancellationToken);
			}
		}

		/// <summary>
		/// Finds server UIDs with an exact, case-sensitive projected header key.
		/// </summary>
		/// <remarks>
		/// This only searches indexed memberships. Verify coverage separately and read
		/// current summaries for flags and pending local changes before acting on hits.
		/// </remarks>
		/// <param name="folderKey">The cached mailbox key.</param>
		/// <param name="uidValidity">The expected nonzero mailbox generation.</param>
		/// <param name="policyId">Versioned identifier used to index the headers.</param>
		/// <param name="value">The projected key to match.</param>
		/// <param name="cancellationToken">Cancels reading the index.</param>
		/// <returns>Matching generation-qualified UIDs in ascending order.</returns>
		/// <exception cref="ArgumentNullException">The value is null.</exception>
		/// <exception cref="ArgumentException">The key, generation or policy identifier is invalid.</exception>
		/// <exception cref="KeyNotFoundException">The mailbox is unknown.</exception>
		/// <exception cref="InvalidOperationException">The generation changed.</exception>
		/// <exception cref="NotSupportedException">The account does not use SQLite.</exception>
		/// <exception cref="ObjectDisposedException">The account was disposed.</exception>
		/// <exception cref="OperationCanceledException">The operation was canceled.</exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">The index could not be read.</exception>
		public UniqueId[] FindIndexedHeaders (Guid folderKey, uint uidValidity, string policyId, string value, CancellationToken cancellationToken = default)
		{
			if (value == null)
				throw new ArgumentNullException (nameof (value));

			lock (loadLock) {
				var store = HeaderIndexStore (folderKey, uidValidity, policyId, cancellationToken);
				var index = store.GetHeaderIndex (folderKey, uidValidity, policyId);

				return store.FindHeaderKeys (index.Id, uidValidity, value, cancellationToken);
			}
		}

		/// <summary>
		/// Collect the cached server UIDs of a mailbox generation, excluding local-only memberships.
		/// </summary>
		/// <remarks>
		/// SQLite reads only the membership index and releases the cache lock between pages.
		/// Concurrent additions may be omitted. To reconcile removals, collect candidates before
		/// asking the server which UIDs are present.
		/// </remarks>
		/// <param name="folderKey">Local mailbox key.</param>
		/// <param name="uidValidity">Expected nonzero mailbox generation.</param>
		/// <param name="cancellationToken">Cancels collection without changing the cache.</param>
		/// <returns>Generation-qualified UIDs in ascending order.</returns>
		/// <exception cref="ArgumentException">The mailbox key is empty or the generation is zero.</exception>
		/// <exception cref="KeyNotFoundException">The mailbox is unknown.</exception>
		/// <exception cref="InvalidOperationException">The cached generation changed.</exception>
		/// <exception cref="OperationCanceledException">Collection was canceled.</exception>
		/// <exception cref="ObjectDisposedException">The account was disposed.</exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">The cache could not be read.</exception>
		public UniqueIdSet GetCachedServerUids (Guid folderKey, uint uidValidity, CancellationToken cancellationToken = default)
		{
			RequiredKey (folderKey);

			if (uidValidity == 0)
				throw new ArgumentOutOfRangeException (nameof (uidValidity));

			var ids = new UniqueIdSet (uidValidity, SortOrder.Ascending);
			const int limit = 2048;
			uint after = 0;

			while (true) {
				lock (loadLock) {
					ThrowIfDisposed ();

					cancellationToken.ThrowIfCancellationRequested ();

					var store = database as OfflineImapDatabase;
					var folder = store != null ? store.FindFolder (folderKey) ?? throw new KeyNotFoundException ("Unknown mailbox.") : GetQueryFolder (folderKey);

					if (folder.UidValidity != uidValidity)
						throw new FolderIdentityException ();

					if (store == null) {
						foreach (var item in state.Messages) {
							cancellationToken.ThrowIfCancellationRequested ();

							if (item.FolderKey == folderKey && item.Uid != 0)
								ids.Add (new UniqueId (uidValidity, item.Uid));
						}

						return ids;
					}

					if (store.ReadServerUids (folderKey, uidValidity, ref after, ids, limit, cancellationToken) < limit)
						return ids;
				}
			}
		}

		/// <summary>
		/// Remove cached source memberships after a confirmed UID MOVE or expunge.
		/// </summary>
		/// <remarks>
		/// This is a local operation. Pass only UIDs confirmed absent in the specified mailbox,
		/// never messages merely marked for deletion or the targets of an interrupted command.
		/// Other folders, shared content, and pending journal operations are retained.
		/// </remarks>
		/// <param name="folderKey">Local key of the source mailbox.</param>
		/// <param name="uids">Expunged UIDs qualified with the source mailbox generation.</param>
		/// <param name="cancellationToken">Cancels before the batch is committed.</param>
		/// <exception cref="ArgumentNullException">
		/// The UID list is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The folder key is empty or the UIDs do not share one nonzero generation.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The cached generation does not match the removed UIDs.
		/// </exception>
		public void RemoveExpungedUids (Guid folderKey, IList<UniqueId> uids, CancellationToken cancellationToken = default)
		{
			RequiredKey (folderKey);
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			var removed = new UniqueIdSet (SortOrder.Ascending);
			uint validity = uids.Count > 0 ? uids[0].Validity : 0;

			foreach (var uid in uids) {
				if (!uid.IsValid || validity == 0 || uid.Validity != validity)
					throw new ArgumentException ("Expected generation-qualified UIDs from one mailbox.", nameof (uids));

				removed.Add (uid);
			}

			gate.Wait (cancellationToken);

			try {
				lock (loadLock) {
					var folder = GetQueryFolder (folderKey).Clone ();

					if (removed.Count == 0)
						return;

					if (folder.UidValidity != validity)
						throw new FolderIdentityException ();

					folder.SynchronizedCount = null;
					folder.SynchronizedUidNext = null;

					if (database is OfflineImapDatabase store) {
						store.CommitDelta (folder, removed, cancellationToken, applyStaged: false);
						OpenJournal (store, loadedState?.Operations ?? deferredJournal, recover: false);
						PublishChange (new[] { folderKey });
					} else {
						var next = CloneState ();

						next.Folders[next.Folders.FindIndex (offlineFolder => offlineFolder.Key == folderKey)] = folder;
						next.Messages.RemoveAll (offlineMessage => offlineMessage.FolderKey == folderKey && offlineMessage.Uid != 0 && removed.Contains (new UniqueId (offlineMessage.Uid)));

						cancellationToken.ThrowIfCancellationRequested ();

						Commit (next);
					}
				}
			} finally {
				gate.Release ();
			}
		}

		OfflineImapFolder GetQueryFolder (Guid folderKey)
		{
			ThrowIfDisposed ();

			return GetServerFolders ().FirstOrDefault (f => f.Key == folderKey) ?? throw new KeyNotFoundException ("Unknown mailbox.");
		}

		/// <summary>
		/// Open the remote mailbox identified by a cached folder key for reading.
		/// </summary>
		/// <remarks>
		/// Use this when collecting UIDs for an application-defined ordering. The client must
		/// have discovered the folder and remain exclusively owned while the caller uses it.
		/// The encoded mailbox name, encoding mode, and any known mailbox ID and generation
		/// are checked before the folder is returned.
		/// If the cached generation is unknown, the verified generation can be used immediately
		/// with <see cref="SeedMessageUids"/> on this account.
		/// </remarks>
		/// <param name="client">An authenticated client for this account.</param>
		/// <param name="folderKey">The cached server folder key.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The verified folder, open for read-only access.</returns>
		/// <exception cref="ArgumentNullException">
		/// The client is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The folder key is empty.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The mailbox is unknown.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder cannot be selected or its identity cannot be verified.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account or client has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server rejected the command.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The cache could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public async Task<IMailFolder> OpenReadOnlyFolderAsync (ImapClient client, Guid folderKey, CancellationToken cancellationToken = default)
		{
			RequiredKey (folderKey);

			if (client == null)
				throw new ArgumentNullException (nameof (client));

			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				var folder = GetQueryFolder (folderKey);

				CheckImapClient (client);

				return await OpenPageFolderAsync (client, folder, cancellationToken).ConfigureAwait (false);
			} finally {
				gate.Release ();
			}
		}

		/// <summary>Get the maximum number of local membership keys that can be seeded in one transaction.</summary>
		/// <remarks>This local operation does not determine the size of IMAP FETCH commands.</remarks>
		/// <value>The maximum number of UIDs per seed transaction.</value>
		public static int MembershipSeedBatchSize => 1024;

		/// <summary>
		/// Get or create stable cached membership keys for a batch of server UIDs without fetching summaries.
		/// </summary>
		/// <remarks>
		/// Pass UIDs observed in the specified mailbox generation. When the cache has not yet recorded
		/// a generation, first call <see cref="OpenReadOnlyFolderAsync"/> on this account and seed before
		/// opening another mailbox or changing the cache. The first nonempty batch persists the verified
		/// generation. Existing baseline and optimistic flags, envelopes and journal entries are untouched.
		/// A key hidden by a pending edit remains hidden. Cancellation before commit leaves no partial batch.
		/// </remarks>
		/// <param name="folderKey">The cached server folder key.</param>
		/// <param name="uidValidity">The nonzero UIDVALIDITY observed for this batch.</param>
		/// <param name="uids">At most <see cref="MembershipSeedBatchSize"/> valid UIDs. Unqualified UIDs are bound to this generation.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The local membership keys in input order, including repeated keys for repeated UIDs.</returns>
		/// <exception cref="ArgumentNullException">
		/// The UID list is null.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The generation is zero or the batch exceeds the maximum size.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The folder key is empty or a UID is invalid or qualified with another generation.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The server folder is unknown.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder is not selectable or its generation cannot be verified.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default metadata store could not read or write the batch.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public IList<Guid> SeedMessageUids (Guid folderKey, uint uidValidity, IList<UniqueId> uids, CancellationToken cancellationToken = default)
		{
			RequiredKey (folderKey);

			if (uidValidity == 0)
				throw new ArgumentOutOfRangeException (nameof (uidValidity));

			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			if (uids.Count > MembershipSeedBatchSize)
				throw new ArgumentOutOfRangeException (nameof (uids));

			var batch = uids.ToArray ();

			foreach (var uid in batch) {
				if (!uid.IsValid || (uid.Validity != 0 && uid.Validity != uidValidity))
					throw new ArgumentException ("Expected valid UIDs from the specified generation.", nameof (uids));
			}

			gate.Wait (cancellationToken);

			try {
				lock (loadLock) {
					ThrowIfDisposed ();

					var store = database as OfflineImapDatabase;
					var folder = (store != null ? store.FindFolder (folderKey) : state.Folders.Find (f => f.Key == folderKey)) ??
						throw new KeyNotFoundException ("Unknown mailbox.");

					if ((folder.Attributes & Unselectable) != 0 || (folder.UidValidity != uidValidity &&
						(folder.UidValidity != 0 || verifiedGeneration != (folderKey, uidValidity, Revision))))
						throw new FolderIdentityException ();

					var keys = store != null ? store.GetMembershipKeys (folderKey, batch) : summaryIndex.GetMembershipKeys (folderKey, batch);
					var added = new List<OfflineImapMessage> ();
					var result = new Guid[batch.Length];

					for (int i = 0; i < batch.Length; i++) {
						uint uid = batch[i].Id;

						if (!keys.TryGetValue (uid, out var key)) {
							keys.Add (uid, key = Guid.NewGuid ());
							added.Add (new OfflineImapMessage { Key = key, FolderKey = folderKey, Uid = uid, Fields = MessageSummaryItems.UniqueId });
						}

						result[i] = key;
					}

					cancellationToken.ThrowIfCancellationRequested ();

					if (added.Count == 0 && (batch.Length == 0 || folder.UidValidity != 0))
						return result;

					bool folderChanged = folder.UidValidity == 0 || folder.SynchronizedCount.HasValue || folder.SynchronizedUidNext.HasValue;

					folder = folder.Clone ();
					folder.UidValidity = uidValidity;
					folder.SynchronizedCount = null;
					folder.SynchronizedUidNext = null;

					if (store != null) {
						store.SavePage (folder, added, cancellationToken);

						if (ReplayStore == null || (folderChanged && journalView?.Folders.Any (f => f.Key == folderKey) == true))
							OpenJournal (store, loadedState?.Operations ?? deferredJournal, recover: false);

						PublishChange (new[] { folderKey });
					} else {
						var next = new OfflineImapState {
							Folders = state.Folders.Select (f => f.Key == folderKey ? folder : f).ToList (),
							Messages = new List<OfflineImapMessage> (state.Messages),
							Operations = state.Operations
						};

						next.Messages.AddRange (added);

						cancellationToken.ThrowIfCancellationRequested ();

						Commit (next);
					}

					return result;
				}
			} finally {
				gate.Release ();
			}
		}

		/// <summary>Freeze a caller-supplied ordering without issuing an IMAP command.</summary>
		/// <remarks>The caller is responsible for matching and ordering the UIDs within this mailbox.
		/// The list is copied. Unqualified UIDs are bound to the supplied generation; qualified UIDs must match it.
		/// Remote identity is checked when reading a page, including for empty snapshots.</remarks>
		/// <param name="folderKey">The cached server folder key.</param>
		/// <param name="uidValidity">The nonzero mailbox generation observed when obtaining the UIDs.</param>
		/// <param name="orderedUids">Distinct valid server UIDs, in display order.</param>
		/// <returns>An immutable snapshot of those identities.</returns>
		/// <exception cref="ArgumentNullException">
		/// The UID list is null.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// UIDVALIDITY is zero.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The folder key is empty or a UID is invalid, repeated, or from another generation.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The mailbox is unknown.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The cached mailbox is not selectable or its generation differs.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The cache could not be read.
		/// </exception>
		public OfflineImapQuerySnapshot CreateQuerySnapshot (Guid folderKey, uint uidValidity, IList<UniqueId> orderedUids)
		{
			RequiredKey (folderKey);

			if (uidValidity == 0)
				throw new ArgumentOutOfRangeException (nameof (uidValidity));

			if (orderedUids == null)
				throw new ArgumentNullException (nameof (orderedUids));

			lock (loadLock) {
				var folder = GetQueryFolder (folderKey);

				if ((folder.Attributes & Unselectable) != 0 || (folder.UidValidity != 0 && folder.UidValidity != uidValidity))
					throw new FolderIdentityException ();
			}

			var uids = orderedUids.ToArray ();
			var seen = new HashSet<uint> ();

			for (int i = 0; i < uids.Length; i++) {
				var uid = uids[i];

				if (!uid.IsValid || (uid.Validity != 0 && uid.Validity != uidValidity) || !seen.Add (uid.Id))
					throw new ArgumentException ("Expected distinct valid UIDs from the specified generation.", nameof (orderedUids));

				uids[i] = new UniqueId (uidValidity, uid.Id);
			}

			return new OfflineImapQuerySnapshot (this, folderKey, uidValidity, uids);
		}

		static async Task<UniqueId[]> SortQueryLocallyAsync (ImapFolder remote, uint validity, SearchQuery query, OrderBy[] orderBy, CancellationToken cancellationToken)
		{
			if (orderBy.Any (o => o.Type == OrderByType.Annotation || o.Type == OrderByType.Index))
				throw new NotSupportedException ("Metadata fallback does not support annotations or a secondary index key.");

			var fields = MessageSorter.GetMessageSummaryItems (orderBy) | MessageSummaryItems.UniqueId;

			if (orderBy.Any (o => o.Type == OrderByType.Date))
				fields |= MessageSummaryItems.InternalDate;

			var matches = await remote.SearchAsync (query, cancellationToken).ConfigureAwait (false);
			var summaries = new List<IMessageSummary> (matches.Count);
			var batch = new List<UniqueId> (WorkerFetchBatchSize);
			var request = new FetchRequest (fields);

			using (var it = matches.GetEnumerator ()) {
				do {
					if (remote.UidValidity != validity)
						throw new FolderIdentityException ();

					batch.Clear ();

					while (batch.Count < WorkerFetchBatchSize && it.MoveNext ())
						batch.Add (it.Current);

					if (batch.Count == 0)
						break;

					var wanted = new HashSet<UniqueId> (batch);

					foreach (var row in await remote.FetchAsync (batch, request, cancellationToken).ConfigureAwait (false)) {
						if (!wanted.Remove (row.UniqueId))
							continue;

						if ((row.Fields & fields) != fields)
							throw new ImapProtocolException ("The server omitted a requested sort key.");

						summaries.Add (row);
					}
				} while (batch.Count == WorkerFetchBatchSize);
			}

			cancellationToken.ThrowIfCancellationRequested ();

			var comparer = new MessageSorter.MessageComparer<IMessageSummary> (orderBy);

			summaries.Sort ((x, y) => {
				int cmp = comparer.Compare (x, y);
				return cmp != 0 ? cmp : x.UniqueId.Id.CompareTo (y.UniqueId.Id);
			});

			return summaries.Select (s => s.UniqueId).ToArray ();
		}

		/// <summary>Search a known server mailbox and freeze its matching UIDs in the requested order.</summary>
		/// <remarks>Index ordering uses SEARCH and does not require SORT. Other orders use server SORT
		/// when available. Without SORT, opting into FetchMetadata fetches only sort fields in batches;
		/// local comparison uses MailKit's message sorter, not server collation, and breaks ties by UID.
		/// Messages lost before their sort metadata arrives cannot be included. Opening a snapshot does not
		/// advance a folder checkpoint or include pending local appends.</remarks>
		/// <param name="client">An exclusively owned authenticated client for this account.</param>
		/// <param name="folderKey">The cached server folder key.</param>
		/// <param name="query">The server search filter.</param>
		/// <param name="orderBy">Sort criteria, most significant first.</param>
		/// <param name="fallback">Whether to fetch metadata for all matches on servers without SORT.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>A snapshot that supports random access without repeating the search.</returns>
		/// <exception cref="ArgumentNullException">
		/// The client, query or order is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The key is empty or the order is empty or invalid.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The fallback is invalid.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The filter or order is not supported.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The mailbox is unknown.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The mailbox is not selectable or its identity could not be verified.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account or client has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// An IMAP command failed.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The cache could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public async Task<OfflineImapQuerySnapshot> OpenQueryAsync (ImapClient client, Guid folderKey, SearchQuery query, IList<OrderBy> orderBy,
			OfflineImapSortFallback fallback = OfflineImapSortFallback.None, CancellationToken cancellationToken = default)
		{
			RequiredKey (folderKey);

			if (client == null)
				throw new ArgumentNullException (nameof (client));

			if (query == null)
				throw new ArgumentNullException (nameof (query));

			if (fallback != OfflineImapSortFallback.None && fallback != OfflineImapSortFallback.FetchMetadata)
				throw new ArgumentOutOfRangeException (nameof (fallback));

			var criteria = CopySortOrder (orderBy);

			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				var folder = GetQueryFolder (folderKey);

				CheckImapClient (client);

				var remote = await OpenPageFolderAsync (client, folder, cancellationToken).ConfigureAwait (false);
				uint validity = remote.UidValidity;
				UniqueId[] uids;

				if (criteria[0].Type == OrderByType.Index || remote.Supports (FolderFeature.Sorting)) {
					var matches = await remote.SortAsync (query, criteria, cancellationToken).ConfigureAwait (false);

					uids = matches.ToArray ();
				} else if (fallback == OfflineImapSortFallback.FetchMetadata) {
					uids = await SortQueryLocallyAsync (remote, validity, query, criteria, cancellationToken).ConfigureAwait (false);
				} else {
					throw new NotSupportedException ("This order requires SORT or the FetchMetadata fallback.");
				}

				if (remote.UidValidity != validity)
					throw new FolderIdentityException ();

				cancellationToken.ThrowIfCancellationRequested ();

				return new OfflineImapQuerySnapshot (this, folderKey, validity, uids);
			} finally {
				gate.Release ();
			}
		}

		internal IList<UniqueId> GetMissingEnvelopeUids (Guid folderKey, uint validity, UniqueId[] uids, CancellationToken cancellationToken)
		{
			lock (loadLock) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (ReplayStore is OfflineImapDatabase store && hiddenMessages.Count == 0 && deferredEdits.Count == 0) {
					var folder = GetQueryFolder (folderKey);

					if (folder.UidValidity == 0)
						return uids.ToList ();

					if (folder.UidValidity != validity)
						throw new FolderIdentityException ();

					return store.GetMissingEnvelopeUids (folderKey, uids, cancellationToken);
				}

				// Use the optimistic view when journal edits can override persisted membership.
				var cached = ReadCachedQueryPage (folderKey, validity, uids, 0, uids.Length, cancellationToken);

				return uids.Except (cached.Rows.Where (r => r.Summary.Envelope != null).Select (r => r.Summary.UniqueId)).ToList ();
			}
		}

		internal OfflineImapQueryPage ReadCachedQueryPage (Guid folderKey, uint validity, UniqueId[] uids, int start, int count, CancellationToken cancellationToken)
		{
			int end = start + Math.Min (count, uids.Length - start);
			var rows = new List<OfflineImapQueryRow> ();

			lock (loadLock) {
				cancellationToken.ThrowIfCancellationRequested ();

				var folder = GetQueryFolder (folderKey);

				if (folder.UidValidity == 0)
					return new OfflineImapQueryPage (rows);

				if (folder.UidValidity != validity)
					throw new FolderIdentityException ();

				if (ReplayStore is OfflineImapDatabase store) {
					while (start < end) {
						cancellationToken.ThrowIfCancellationRequested ();

						var batch = new ArraySegment<UniqueId> (uids, start, Math.Min (WorkerFetchBatchSize, end - start));
						var cached = store.GetPageMessages (folderKey, batch);

						for (int i = 0; i < batch.Count; i++) {
							uint uid = uids[start + i].Id;

							if (!cached.TryGetValue (uid, out var item) || hiddenMessages.Contains (item.Key))
								continue;

							if (deferredEdits.TryGetValue (item.Key, out var edit))
								item = edit;

							if (item.FolderKey == folderKey && item.Uid == uid)
								rows.Add (new OfflineImapQueryRow (start + i, new OfflineImapMessageSummary (item, validity, i)));
						}

						start += batch.Count;
					}
				} else {
					var wanted = new Dictionary<uint, int> ();

					for (int i = start; i < end; i++)
						wanted.Add (uids[i].Id, i);

					for (int offset = 0; wanted.Count > 0; offset += WorkerFetchBatchSize) {
						cancellationToken.ThrowIfCancellationRequested ();

						var page = GetSummaries (folderKey, offset, WorkerFetchBatchSize, SortOrder.Ascending);

						foreach (var summary in page) {
							if (wanted.TryGetValue (summary.UniqueId.Id, out int index)) {
								rows.Add (new OfflineImapQueryRow (index, summary));
								wanted.Remove (summary.UniqueId.Id);
							}
						}

						if (page.Count < WorkerFetchBatchSize)
							break;
					}

					rows.Sort ((x, y) => x.ResultIndex.CompareTo (y.ResultIndex));
				}
			}

			return new OfflineImapQueryPage (rows);
		}

		internal async Task<OfflineImapQueryPage> ReadQueryPageAsync (ImapClient client, Guid folderKey, uint validity, UniqueId[] uids,
			int start, int count, CancellationToken cancellationToken)
		{
			int end = start + Math.Min (count, uids.Length - start);
			var rows = new List<OfflineImapQueryRow> ();

			// Even an empty window must verify the selected folder's generation.
			do {
				var batch = new UniqueId[Math.Min (WorkerFetchBatchSize, end - start)];

				Array.Copy (uids, start, batch, 0, batch.Length);

				var summaries = await RefreshPageAsync (client, folderKey, new[] { OrderBy.Index }, Math.Max (1, batch.Length),
					null, cancellationToken, batch, expectedValidity: validity).ConfigureAwait (false);
				int i = 0;

				foreach (var summary in summaries) {
					while (batch[i].Id != summary.UniqueId.Id)
						i++;

					rows.Add (new OfflineImapQueryRow (start + i++, summary));
				}

				start += batch.Length;
			} while (start < end);

			return new OfflineImapQueryPage (rows);
		}
	}
}
