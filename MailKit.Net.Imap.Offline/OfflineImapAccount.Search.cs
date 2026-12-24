//
// OfflineImapAccount.Search.cs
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
using System.Threading.Tasks;
using System.Collections.Generic;

using MimeKit;

using MailKit.Search;
using ContentIndex = MailKit.Net.Imap.Offline.OfflineImapDatabase.ContentIndex;
using SearchRow = MailKit.Net.Imap.Offline.OfflineImapDatabase.SearchRow;

namespace MailKit.Net.Imap.Offline {
	public sealed partial class OfflineImapAccount
	{
		const int ConservativeSearchBatchSize = 200;
		const int MetadataSearchBatchSize = 1000;

		readonly (Guid Key, bool Part)[] contentChanges = new (Guid, bool)[256];
		readonly Dictionary<Guid, long> folderSearchVersions = new ();
		long globalSearchVersion;
		long contentRevision;
		ContentIndexer? contentIndexer;

		static IEnumerable<string> BodyText (MimeMessage raw, CancellationToken cancellationToken)
		{
			foreach (var part in raw.BodyParts) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (part is TextPart text && !text.IsAttachment)
					yield return text.Text;
			}
		}

		static string[] IndexOriginal (ContentIndex index, string blob, MimeMessage message, CancellationToken cancellationToken)
		{
			var headers = message.Body == null ? message.Headers : message.Headers.Concat (message.Body.Headers);
			var text = BodyText (message, cancellationToken).ToArray ();

			index.Add (blob, string.Join ("\n", headers.Select (header => header.Value)), string.Join ("\n", text));

			return text;
		}

		long SearchVersion (Guid folder)
		{
			lock (notificationLock)
				return folderSearchVersions.TryGetValue (folder, out var version) ? version : globalSearchVersion;
		}

		[Flags]
		internal enum SearchContent {
			None = 0,
			Original = 1,
			Parts = 2
		}

		static int GetSearchBatchSize (SearchQuery query)
		{
			// Don't assume the server evaluates the cheaper side of AND or OR first.
			if (query is BinarySearchQuery binary)
				return Math.Min (GetSearchBatchSize (binary.Left), GetSearchBatchSize (binary.Right));

			if (query is UnarySearchQuery unary && unary.Term == SearchTerm.Not)
				return GetSearchBatchSize (unary.Operand);

			switch (query.Term) {
			case SearchTerm.All:
			case SearchTerm.Uid:
			case SearchTerm.ModSeq:
			case SearchTerm.LargerThan:
			case SearchTerm.SmallerThan:
			case SearchTerm.Seen:
			case SearchTerm.NotSeen:
			case SearchTerm.Flagged:
			case SearchTerm.NotFlagged:
			case SearchTerm.Answered:
			case SearchTerm.NotAnswered:
			case SearchTerm.Deleted:
			case SearchTerm.NotDeleted:
			case SearchTerm.Draft:
			case SearchTerm.NotDraft:
			case SearchTerm.Recent:
			case SearchTerm.NotRecent:
			case SearchTerm.New:
			case SearchTerm.Keyword:
			case SearchTerm.NotKeyword:
			case SearchTerm.DeliveredAfter:
			case SearchTerm.DeliveredBefore:
			case SearchTerm.DeliveredOn:
			case SearchTerm.SentBefore:
			case SearchTerm.SentSince:
			case SearchTerm.SentOn:
			case SearchTerm.SavedBefore:
			case SearchTerm.SavedSince:
			case SearchTerm.SavedOn:
			case SearchTerm.Older:
			case SearchTerm.Younger:
				return MetadataSearchBatchSize;
			default:
				return ConservativeSearchBatchSize;
			}
		}

		static SearchContent GetSearchContent (SearchQuery query)
		{
			if (query is BinarySearchQuery binary)
				return GetSearchContent (binary.Left) | GetSearchContent (binary.Right);

			if (query is UnarySearchQuery unary)
				return GetSearchContent (unary.Operand);

			if (query is HeaderSearchQuery)
				return SearchContent.Original;

			return query.Term is SearchTerm.BodyContains or SearchTerm.MessageContains ? SearchContent.Original | SearchContent.Parts : SearchContent.None;
		}

		ContentIndex? OpenContentIndex (SearchContent uses, CancellationToken cancellationToken)
		{
			// Never copy text from a caller-protected cache into an unprotected search index.
			if ((uses & SearchContent.Parts) == 0 || protector != null || database is not OfflineImapDatabase store)
				return null;

			return store.OpenContentIndex (cancellationToken);
		}

		static bool CanUseSearchValues (SearchQuery query)
		{
			if (query is BinarySearchQuery binary)
				return CanUseSearchValues (binary.Left) && CanUseSearchValues (binary.Right);

			if (query is UnarySearchQuery unary)
				return CanUseSearchValues (unary.Operand);

			return query.Term is SearchTerm.SubjectContains or SearchTerm.FromContains or SearchTerm.ToContains or
				SearchTerm.CcContains or SearchTerm.BccContains or SearchTerm.SentBefore or SearchTerm.SentOn or
				SearchTerm.SentSince or SearchTerm.Seen or SearchTerm.NotSeen or SearchTerm.Flagged or SearchTerm.NotFlagged or
				SearchTerm.Deleted or SearchTerm.NotDeleted or SearchTerm.Answered or SearchTerm.NotAnswered or
				SearchTerm.Draft or SearchTerm.NotDraft or SearchTerm.Recent or SearchTerm.NotRecent or SearchTerm.New or
				SearchTerm.All or SearchTerm.Uid;
		}

		// Normalize the local needles once, without changing the expression sent to IMAP.
		static SearchQuery NormalizeEnvelopeTerms (SearchQuery query)
		{
			if (query is BinarySearchQuery binary) {
				var left = NormalizeEnvelopeTerms (binary.Left);
				var right = NormalizeEnvelopeTerms (binary.Right);

				return left == binary.Left && right == binary.Right ? query : new BinarySearchQuery (binary.Term, left, right);
			}

			if (query is UnarySearchQuery unary) {
				var operand = NormalizeEnvelopeTerms (unary.Operand);

				return operand == unary.Operand ? query : new UnarySearchQuery (unary.Term, operand);
			}

			if (query is HeaderSearchQuery header) {
				var field = header.Field.ToUpperInvariant ();

				if (field != header.Field)
					return new HeaderSearchQuery (field, header.Value);
			}

			if (query is TextSearchQuery text && text.Term is SearchTerm.SubjectContains or SearchTerm.FromContains or
				SearchTerm.ToContains or SearchTerm.CcContains or SearchTerm.BccContains) {
				var normalized = text.Text.Normalize ();

				if (normalized != text.Text)
					return new TextSearchQuery (text.Term, normalized);
			}

			return query;
		}

		void RecordContentChange (string reference)
		{
			var name = Path.GetFileName (reference);
			var key = Guid.ParseExact (name.Substring (0, name.IndexOf ('.')), "N");

			lock (loadLock)
				contentChanges[++contentRevision % contentChanges.Length] = (key, name.EndsWith (".part", StringComparison.Ordinal));
		}

		bool CanReuseIndex (OfflineImapSearchIndex index)
		{
			if (SearchVersion (index.Folder) != index.Revision)
				return false;

			if (index.Content == SearchContent.None)
				return true;

			lock (loadLock) {
				// Don't retain change history proportional to the lifetime of an account.
				if (contentRevision - index.ContentRevision > contentChanges.Length)
					return false;

				for (long seq = index.ContentRevision + 1; seq <= contentRevision; seq++) {
					var change = contentChanges[seq % contentChanges.Length];

					if (change.Part && (index.Content & SearchContent.Parts) == 0)
						continue;

					if (change.Part && index.SharedParts?.Contains (change.Key) == true)
						return false;

					// Ordinary sections and originals use their membership's key.
					// A shared namespace can outlive that row; aliases were checked above.
					var folder = deferredEdits.TryGetValue (change.Key, out var edit) ? edit.FolderKey :
						ReplayStore is OfflineImapDatabase store ? store.FindMembershipFolder (change.Key) : summaryIndex.FindMessage (change.Key)?.FolderKey;

					if (folder == index.Folder)
						return false;
				}

				return true;
			}
		}

		/// <summary>
		/// Scan a cached folder, reporting incremental matches without retaining message payloads.
		/// </summary>
		/// <remarks>
		/// The callback runs synchronously on the scanning thread. Its arguments are the cumulative
		/// examined count, new matching keys since the last callback, and cumulative undecided count.
		/// Searches may index text from unprotected cached originals and MIME sections in SQLite.
		/// Cancellation retains completed batches but does not publish a partial result.
		/// </remarks>
		/// <param name="folderKey">The cached mailbox key.</param>
		/// <param name="query">The search expression.</param>
		/// <param name="progress">An optional callback for partial results.</param>
		/// <param name="cancellationToken">The token for stopping the scan.</param>
		/// <returns>The completed local search index.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// <paramref name="folderKey"/> does not identify a cached mailbox.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference does not contain a valid digest.
		/// </exception>
		/// <exception cref="FormatException">
		/// A cached message could not be parsed.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		public OfflineImapSearchIndex SearchIndex (Guid folderKey, SearchQuery query, Action<int, IReadOnlyList<Guid>, int>? progress = null, CancellationToken cancellationToken = default)
		{
			if (query == null)
				throw new ArgumentNullException (nameof (query));

			// A change during the scan also invalidates reuse. The SQLite rows themselves
			// come from a consistent read transaction, but MIME files can arrive separately.
			var version = SearchVersion (folderKey);
			var content = Interlocked.Read (ref contentRevision);
			var uses = GetSearchContent (query);
			var local = NormalizeEnvelopeTerms (query);
			using var contentIndex = OpenContentIndex (uses, cancellationToken);
			var matches = new List<Guid> ();
			var unknown = new List<(Guid, uint)> ();
			int examined = 0, published = 0, last = 0;
			HashSet<Guid>? shared = null;

			foreach (var row in GetSearchRows (folderKey, CanUseSearchValues (query), cancellationToken, query: local)) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!row.Excluded) {
					using var evaluation = new CachedSearch (this, row, contentIndex, cancellationToken);

					if ((uses & SearchContent.Parts) != 0 && row.Item.PartCacheKey != Guid.Empty)
						(shared ??= new HashSet<Guid> ()).Add (row.Item.PartCacheKey);

					switch (evaluation.Match (local)) {
					case true: matches.Add (row.Key); break;
					case null: unknown.Add ((row.Key, row.Uid)); break;
					}
				}

				examined++;

				if (progress != null && (matches.Count - published == 50 || examined - last == 256)) {
					progress (examined, matches.GetRange (published, matches.Count - published), unknown.Count);
					published = matches.Count;
					last = examined;
				}
			}

			contentIndex?.Flush ();

			if (last != examined)
				progress?.Invoke (examined, matches.GetRange (published, matches.Count - published), unknown.Count);

			return new OfflineImapSearchIndex (this, folderKey, query, version, content, uses, shared, matches, unknown, examined);
		}

		/// <summary>
		/// Find the server UIDs that definitely match or definitely do not match a cached search.
		/// </summary>
		/// <remarks>
		/// No network connection is used. Intersect these sets with a live UID inventory of the same
		/// mailbox generation. UIDs in neither set are undecided or not cached; only those require
		/// a server search. Local-only memberships have no server UID and are omitted.
		/// Completed batches of unprotected content indexing survive cancellation.
		/// </remarks>
		/// <param name="folderKey">The persistent local mailbox key.</param>
		/// <param name="uidValidity">The expected nonzero UIDVALIDITY of the mailbox.</param>
		/// <param name="query">The expression to evaluate against locally available data.</param>
		/// <param name="cancellationToken">Cancels the scan without returning partial sets.</param>
		/// <returns>Disjoint sets of matching and nonmatching UIDs in ascending order.</returns>
		/// <exception cref="ArgumentException">
		/// The folder key is empty.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The UIDVALIDITY is zero.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The query is null.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The mailbox is unknown.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The mailbox generation does not match.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The scan was canceled.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference is invalid.
		/// </exception>
		/// <exception cref="FormatException">
		/// A cached message could not be parsed.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred while reading or updating the cache.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The cache could not be read or indexed.
		/// </exception>
		public (UniqueIdSet Matches, UniqueIdSet NonMatches) SearchCachedUids (Guid folderKey, uint uidValidity, SearchQuery query,
			CancellationToken cancellationToken = default)
		{
			RequiredKey (folderKey);

			if (uidValidity == 0)
				throw new ArgumentOutOfRangeException (nameof (uidValidity));
			if (query == null)
				throw new ArgumentNullException (nameof (query));

			var matches = new UniqueIdSet (uidValidity, SortOrder.Ascending);
			var nonMatches = new UniqueIdSet (uidValidity, SortOrder.Ascending);
			var local = NormalizeEnvelopeTerms (query);
			using var contentIndex = OpenContentIndex (GetSearchContent (query), cancellationToken);

			foreach (var row in GetSearchRows (folderKey, CanUseSearchValues (query), cancellationToken, query: local, uidValidity: uidValidity)) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (row.Uid == 0)
					continue;

				var uid = new UniqueId (uidValidity, row.Uid);

				if (row.Excluded) {
					nonMatches.Add (uid);
					continue;
				}

				using var evaluation = new CachedSearch (this, row, contentIndex, cancellationToken);

				if (evaluation.Match (local) is bool match)
					(match ? matches : nonMatches).Add (uid);
			}

			contentIndex?.Flush ();

			return (matches, nonMatches);
		}

		/// <summary>
		/// Enumerate decoded attachment filenames in a cached mailbox without fetching message content.
		/// </summary>
		/// <remarks>
		/// Uses the same optimistic mailbox view as <see cref="SearchIndex"/>. A null list means
		/// BODYSTRUCTURE is unavailable. An empty list means no named attachments were found;
		/// the message may still contain unnamed attachments. Filenames are normalized to Unicode
		/// NFC and remain valid after enumeration. Dispose the enumerator to release its snapshot.
		/// </remarks>
		/// <param name="folderKey">The persistent local mailbox key.</param>
		/// <param name="cancellationToken">Cancels enumeration without discarding completed index batches.</param>
		/// <returns>Membership keys (not UIDs) and their known filenames, in cached mailbox order.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The mailbox is unknown.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The cancellation token was canceled.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred while reading or updating the cache.
		/// </exception>
		public IEnumerable<(Guid Key, IReadOnlyList<string>? FileNames)> EnumerateCachedAttachmentNames (Guid folderKey, CancellationToken cancellationToken = default)
		{
			foreach (var row in GetSearchRows (folderKey, true, cancellationToken, filenames: true)) {
				cancellationToken.ThrowIfCancellationRequested ();
				yield return (row.Key, row.FileNames);
			}
		}

		IEnumerable<SearchRow> GetSearchRows (Guid folderKey, bool projected, CancellationToken cancellationToken, bool filenames = false,
			SearchQuery? query = null, uint? uidValidity = null)
		{
			IEnumerator<SearchRow>? rows = null;

			try {
				bool hasRow;

				lock (loadLock) {
					ThrowIfDisposed ();

					cancellationToken.ThrowIfCancellationRequested ();

					if (uidValidity.HasValue && GetQueryFolder (folderKey).UidValidity != uidValidity)
						throw new FolderIdentityException ();

					if (ReplayStore is OfflineImapDatabase store) {
						if (hiddenFolders.Contains (folderKey) || (journalView?.Folders.Find (f => f.Key == folderKey) ?? store.FindFolder (folderKey)) == null)
							throw new KeyNotFoundException ("Unknown mailbox.");

						var edits = deferredEdits.Values.Where (m => m.FolderKey == folderKey).ToDictionary (m => m.Key);
						var tail = pendingMessages.Where (m => m.FolderKey == folderKey).Select (m => edits[m.Key].Clone ()).ToArray ();

						rows = store.ReadSearchRows (folderKey, edits, new HashSet<Guid> (hiddenMessages), projected, cancellationToken, filenames, query)
							.Concat (tail.Select (item => new SearchRow (item))).GetEnumerator ();
					} else {
						rows = summaryIndex.GetSearchRows (folderKey).Select (item => new SearchRow (item)).GetEnumerator ();
					}

					// Establish the SQLite read snapshot before the journal projection can change.
					hasRow = rows.MoveNext ();
				}

				while (hasRow) {
					yield return rows.Current;
					hasRow = rows.MoveNext ();
				}
			} finally {
				rows?.Dispose ();
			}
		}

		/// <summary>
		/// Evaluate a search against the optimistic cached mailbox, reporting incomplete results explicitly.
		/// </summary>
		/// <remarks>
		/// The evaluator does not download content. A match in a cached text section is sufficient
		/// for BODY or TEXT; unavailable content can leave a non-match undecided.
		/// SQLite indexes unprotected cached text as it is searched, retaining completed batches on cancellation.
		/// </remarks>
		/// <param name="folderKey">The local mailbox key.</param>
		/// <param name="query">The search expression to evaluate.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The definite matches and any memberships whose result is unknown.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// <paramref name="folderKey"/> does not identify a cached mailbox.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference does not contain a valid digest.
		/// </exception>
		/// <exception cref="FormatException">
		/// A cached message could not be parsed.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		public OfflineImapSearchResult Search (Guid folderKey, SearchQuery query, CancellationToken cancellationToken = default)
		{
			if (query == null)
				throw new ArgumentNullException (nameof (query));

			var matches = new List<OfflineImapMessage> ();
			var unknown = new List<OfflineImapMessage> ();
			var local = NormalizeEnvelopeTerms (query);
			using var contentIndex = OpenContentIndex (GetSearchContent (query), cancellationToken);

			foreach (var row in GetSearchRows (folderKey, false, cancellationToken, query: local)) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (row.Excluded)
					continue;

				using var evaluation = new CachedSearch (this, row, contentIndex, cancellationToken);

				switch (evaluation.Match (local)) {
				case true: matches.Add (row.Item); break;
				case null: unknown.Add (row.Item); break;
				}
			}

			contentIndex?.Flush ();

			return new OfflineImapSearchResult (matches, unknown);
		}

		/// <summary>
		/// Complete a local search using the server only for undecided messages. Messages with
		/// pending local edits remain undecided if their local state was insufficient to answer.
		/// </summary>
		/// <remarks>
		/// Only undecided messages with usable server UIDs and no pending local edits are
		/// candidates for a server search.
		/// </remarks>
		/// <param name="client">An authenticated IMAP client for this account.</param>
		/// <param name="folderKey">The local mailbox key.</param>
		/// <param name="query">The search expression to evaluate.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>A task whose result contains the definite matches and any remaining undecided memberships.</returns>
		/// <exception cref="ArgumentNullException">
		/// <para><paramref name="client"/> is <see langword="null"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="query"/> is <see langword="null"/>.</para>
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// <paramref name="folderKey"/> does not identify a cached mailbox.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox no longer exists.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The mailbox identity could not be verified.</para>
		/// <para>-or-</para>
		/// <para>The UIDVALIDITY changed during the search.</para>
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The server does not support a search term needed to evaluate an undecided message.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// An IMAP command failed.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference does not contain a valid digest.
		/// </exception>
		/// <exception cref="FormatException">
		/// A cached message could not be parsed.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		public async Task<OfflineImapSearchResult> SearchAsync (ImapClient client, Guid folderKey, SearchQuery query, CancellationToken cancellationToken = default)
		{
			return await SearchFullAsync (client, folderKey, query, cancellationToken, cancellationToken, false).ConfigureAwait (false);
		}

		async Task<OfflineImapSearchResult> SearchFullAsync (ImapClient client, Guid folderKey, SearchQuery query, CancellationToken networkCancellationToken, CancellationToken cancellationToken, bool serveReader)
		{
			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				CheckImapClient (client);

				var local = Search (folderKey, query, cancellationToken);
				var matches = local.Matches.ToList ();
				var unknown = new List<OfflineImapMessage> ();

				await ResolveSearchAsync (client, folderKey, query, local.Unknown, m => m.Key, m => m.Uid, matches, unknown, networkCancellationToken, cancellationToken, serveReader).ConfigureAwait (false);

				return new OfflineImapSearchResult (matches, unknown);
			} finally {
				gate.Release ();
			}
		}

		async Task ResolveSearchAsync<T> (ImapClient client, Guid folderKey, SearchQuery query, IReadOnlyList<T> rows,
			Func<T, Guid> key, Func<T, uint> uid, List<T> matches, List<T> unknown, CancellationToken networkCancellationToken, CancellationToken cancellationToken, bool serveReader,
			Func<IReadOnlyList<Guid>, int, bool>? progress = null)
		{
			var pending = new HashSet<Guid> ();
			OfflineImapFolder? folder;

			lock (loadLock) {
				var store = ReplayStore;

				foreach (var op in store != null ? deferredJournal : state.Operations)
					IncludeMessageKeys (pending, op);

				folder = store != null ? store.FindFolder (folderKey) : state.Folders.Find (f => f.Key == folderKey);
			}

			var batchSize = GetSearchBatchSize (query);
			var batch = new List<T> (Math.Min (batchSize, rows.Count));
			ImapFolder? remote = null;

			for (int i = 0; i < rows.Count;) {
				cancellationToken.ThrowIfCancellationRequested ();
				batch.Clear ();

				while (i < rows.Count && batch.Count < batchSize) {
					cancellationToken.ThrowIfCancellationRequested ();

					var item = rows[i++];

					if (uid (item) != 0 && folder != null && !pending.Contains (key (item)))
						batch.Add (item);
					else
						unknown.Add (item);
				}

				if (batch.Count == 0 || folder == null)
					continue;

				if (remote == null || !remote.IsOpen) {
					remote = ResolveFolder (client, folder);

					await remote.OpenAsync (FolderAccess.ReadOnly, networkCancellationToken).ConfigureAwait (false);
				}

				if (remote.UidValidity != folder.UidValidity || folder.UidValidity == 0 || (folder.ServerId != null && folder.ServerId != remote.Id))
					throw new InvalidOperationException ("The mailbox identity changed. Refresh before searching.");

				cancellationToken.ThrowIfCancellationRequested ();

				var subset = batch.Select (m => new UniqueId (folder.UidValidity, uid (m))).ToList ();
				var result = await remote.SearchAsync (subset, query, networkCancellationToken).ConfigureAwait (false);

				if (remote.UidValidity != folder.UidValidity)
					throw new InvalidOperationException ("UIDVALIDITY changed during search.");

				var hits = progress != null ? new List<Guid> () : null;

				for (int j = 0; j < batch.Count; j++) {
					if (result.Contains (subset[j])) {
						matches.Add (batch[j]);
						hits?.Add (key (batch[j]));
					}
				}

				if (progress != null && !progress (hits!, unknown.Count + (rows.Count - i))) {
					while (i < rows.Count)
						unknown.Add (rows[i++]);
					break;
				}

				if (serveReader && i < rows.Count)
					await ServeSearchReaderAsync (client, networkCancellationToken).ConfigureAwait (false);
			}
		}

		async Task<OfflineImapSearchIndex> CompleteIndexAsync (ImapClient client, OfflineImapSearchIndex index,
			Func<OfflineImapSearchIndex, IReadOnlyList<Guid>, int, bool>? progress, CancellationToken networkCancellationToken, CancellationToken cancellationToken)
		{
			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				CheckImapClient (client);

				if (!CanReuseIndex (index))
					index = SearchIndex (index.Folder, index.Query, cancellationToken: cancellationToken);

				var hits = new List<(Guid Key, uint Uid)> ();
				var unknown = new List<(Guid Key, uint Uid)> ();

				await ResolveSearchAsync (client, index.Folder, index.Query, index.Unknown, m => m.Key, m => m.Uid, hits, unknown, networkCancellationToken, cancellationToken, true,
					progress == null ? null : (keys, remaining) => progress (index, keys, remaining)).ConfigureAwait (false);

				return new OfflineImapSearchIndex (this, index.Folder, index.Query, index.Revision, index.ContentRevision, index.Content, index.SharedParts,
					index.Matches.Concat (hits.Select (m => m.Key)).ToList (), unknown, index.Examined);
			} finally {
				gate.Release ();
			}
		}

		/// <summary>
		/// Complete a mailbox search on the synchronization worker's connection.
		/// </summary>
		/// <remarks>
		/// Uses the same local evaluation and UID checks as the overload accepting an IMAP client.
		/// Cancellation removes a queued search or stops waiting for a search already in progress.
		/// </remarks>
		/// <param name="folderKey">The cached mailbox key.</param>
		/// <param name="query">The search expression.</param>
		/// <param name="cancellationToken">The cancellation token for the wait.</param>
		/// <returns>The matches and remaining undecided memberships.</returns>
		/// <exception cref="InvalidOperationException">
		/// No worker is running or the mailbox identity changed.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// The query is null.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The wait or worker was canceled.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// <paramref name="folderKey"/> does not identify a cached mailbox.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox no longer exists.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The server does not support a search term needed to evaluate an undecided message.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// An IMAP command failed.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference does not contain a valid digest.
		/// </exception>
		/// <exception cref="FormatException">
		/// A cached message could not be parsed.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		public async Task<OfflineImapSearchResult> SearchAsync (Guid folderKey, SearchQuery query, CancellationToken cancellationToken = default)
		{
			if (query == null)
				throw new ArgumentNullException (nameof (query));

			return await QueueSearchAsync ((client, networkCancellationToken, operationCancellationToken) => SearchFullAsync (client, folderKey, query, networkCancellationToken, operationCancellationToken, true), cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Complete a local search index using the worker connection.
		/// </summary>
		/// <remarks>
		/// Reuses an unchanged snapshot, otherwise scans the current cache. Canceling a
		/// running request stops further batches without interrupting an IMAP command.
		/// </remarks>
		/// <param name="index">The completed local index from this account.</param>
		/// <param name="cancellationToken">The cancellation token for this search.</param>
		/// <returns>The completed search index.</returns>
		/// <exception cref="ArgumentException">
		/// The index belongs to a different account instance.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// No worker is running or the mailbox identity changed.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="index"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The wait or worker was canceled.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The indexed mailbox is no longer cached.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox no longer exists.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The server does not support a search term needed to evaluate an undecided message.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// An IMAP command failed.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference does not contain a valid digest.
		/// </exception>
		/// <exception cref="FormatException">
		/// A cached message could not be parsed.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		public Task<OfflineImapSearchIndex> CompleteSearchAsync (OfflineImapSearchIndex index, CancellationToken cancellationToken = default)
		{
			return CompleteSearchAsync (index, null, cancellationToken);
		}

		/// <summary>
		/// Complete a local search index, optionally pausing after a server response.
		/// </summary>
		/// <remarks>
		/// The callback runs on the worker; do not block it waiting for another worker request.
		/// Its first argument is the baseline index (possibly rescanned), not a cumulative snapshot.
		/// Return false to receive a partial index that can be passed back to this method.
		/// Cancellation instead cancels the wait; discard provisional updates on failure.
		/// </remarks>
		/// <param name="index">The local or partially completed index from this account.</param>
		/// <param name="progress">After each verified batch, receives the baseline, new matching keys
		/// and total remaining undecided count. Return true to continue, or false to pause.</param>
		/// <param name="cancellationToken">The cancellation token for this search.</param>
		/// <returns>The completed or paused search index.</returns>
		/// <exception cref="ArgumentException">
		/// The index belongs to a different account instance.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// No worker is running or the mailbox identity changed.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="index"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The wait or worker was canceled.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The indexed mailbox is no longer cached.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox no longer exists.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The server does not support a search term needed to evaluate an undecided message.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// An IMAP command failed.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference does not contain a valid digest.
		/// </exception>
		/// <exception cref="FormatException">
		/// A cached message could not be parsed.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		public Task<OfflineImapSearchIndex> CompleteSearchAsync (OfflineImapSearchIndex index,
			Func<OfflineImapSearchIndex, IReadOnlyList<Guid>, int, bool>? progress, CancellationToken cancellationToken)
		{
			if (index == null)
				throw new ArgumentNullException (nameof (index));

			if (index.Owner != this)
				throw new ArgumentException ("Expected an index from this account.", nameof (index));

			return QueueSearchAsync ((client, networkCancellationToken, operationCancellationToken) => CompleteIndexAsync (client, index, progress, networkCancellationToken, operationCancellationToken), cancellationToken);
		}

		async Task<T> QueueSearchAsync<T> (Func<ImapClient, CancellationToken, CancellationToken, Task<T>> run, CancellationToken cancellationToken)
		{
			var waiter = new TaskCompletionSource<T> (TaskCreationOptions.RunContinuationsAsynchronously);
			var request = new WorkerSearch {
				Run = async (client, networkCancellationToken) => {
					using var stop = CancellationTokenSource.CreateLinkedTokenSource (networkCancellationToken, cancellationToken);
					waiter.TrySetResult (await run (client, networkCancellationToken, stop.Token).ConfigureAwait (false));
				},
				Fail = error => {
					if (error == null || error is OperationCanceledException)
						waiter.TrySetCanceled ();
					else
						waiter.TrySetException (error);
				}
			};
			LinkedListNode<WorkerSearch> node;

			lock (notificationLock) {
				ThrowIfDisposed ();

				cancellationToken.ThrowIfCancellationRequested ();

				if (worker == 0)
					throw new InvalidOperationException ("Server search requires a running synchronization worker.");

				node = searches.AddLast (request);
				contentRequested.TrySetResult (0);
			}

			using (cancellationToken.Register (() => {
				lock (notificationLock) {
					if (node.List != null) {
						searches.Remove (node);

						if (searches.Count == 0 && contentWaiters.Count == 0 && !requestedPage.HasValue)
							contentRequested = CreateNotification ();
					}

					waiter.TrySetCanceled ();
				}
			}))
				return await waiter.Task.ConfigureAwait (false);
		}

		sealed class CachedSearch : IDisposable
		{
			readonly CancellationToken cancellationToken;
			readonly OfflineImapAccount account;
			readonly ContentIndex? index;
			readonly SearchRow row;
			MimeMessage? message;
			string[]? bodyText;
			bool loaded;

			/// <summary>
			/// Evaluates one membership, borrowing the scan's optional content index.
			/// </summary>
			public CachedSearch (OfflineImapAccount account, SearchRow row, ContentIndex? index, CancellationToken cancellationToken)
			{
				this.cancellationToken = cancellationToken;
				this.account = account;
				this.index = index;
				this.row = row;
			}

			OfflineImapMessage Item {
				get { return row.Item; }
			}

			MimeMessage? GetMessage (out bool excluded, TextSearchQuery? term = null)
			{
				excluded = false;

				if (loaded)
					return message;

				var path = account.ContentPath (row.Key);

				if (!File.Exists (path))
					return null;

				try {
					account.ThrowIfDisposed ();
					var blob = account.BlobPath (path);
					var candidate = term != null && index != null ? index.MayMatch (blob, false, term) : true;

					if (candidate == false) {
						// This excludes only the current term. Another branch can still need the original.
						excluded = true;
						return null;
					}

					using var stream = account.OpenBlob (blob);

					message = MimeMessage.Load (stream, cancellationToken);

					if (!candidate.HasValue)
						bodyText = IndexOriginal (index!, blob, message, cancellationToken);
				} catch (FileNotFoundException) {
					// A summary can exist before its body has been downloaded.
				}

				loaded = true;
				return message;
			}

			public void Dispose ()
			{
				message?.Dispose ();
			}

			static bool Contains (string? value, string text)
			{
				return value != null && value.IndexOf (text, StringComparison.OrdinalIgnoreCase) >= 0;
			}

			static bool HeadersContain (HeaderList headers, string? field, string text)
			{
				return headers.Any (header => (field == null || string.Equals (header.Field, field, StringComparison.OrdinalIgnoreCase)) && Contains (header.Value, text));
			}

			static bool HeadersContain (MimeMessage message, string? field, string text)
			{
				return HeadersContain (message.Headers, field, text) || (message.Body != null && HeadersContain (message.Body.Headers, field, text));
			}

			static bool MatchesIdentifier (string? id, string value)
			{
				return id != null && id.Length == value.Length - 2 &&
					string.Compare (id, 0, value, 1, id.Length, StringComparison.OrdinalIgnoreCase) == 0;
			}

			bool? MatchIdentifier (string field, string value)
			{
				// Parsed summary fields cannot rule out arbitrary substrings in comments or folding.
				if (value.Length < 5 || value[0] != '<' || value[value.Length - 1] != '>' ||
					value.IndexOf ('@', 2, value.Length - 4) < 0 ||
					value.IndexOf ('>', 1) != value.Length - 1 || value.IndexOf ('<', 1) >= 0)
					return null;

				switch (field) {
				case "MESSAGE-ID" when row.Decoded != null:
					return MatchesIdentifier (row.Decoded.MessageId, value);
				case "REFERENCES" when Item.References != null:
					foreach (var reference in Item.References) {
						if (MatchesIdentifier (reference, value))
							return true;
					}
					return false;
				case "IN-REPLY-TO" when row.Decoded != null:
					if (MatchesIdentifier (row.Decoded.InReplyTo, value))
						return true;

					if (Item.RawInReplyTo != null)
						return Contains (Item.RawInReplyTo, value);

					// Legacy caches may have discarded additional parents.
					return row.Decoded.InReplyTo == null ? false : (bool?) null;
				default:
					return null;
				}
			}

			bool? MatchCachedBody (BodyPart part, TextSearchQuery term)
			{
				cancellationToken.ThrowIfCancellationRequested ();

				if (part is BodyPartMultipart multipart) {
					bool? match = false;

					foreach (var child in multipart.BodyParts) {
						match |= MatchCachedBody (child, term);
						if (match == true)
							break;
					}

					return match;
				}

				// Don't open attachments just to rule out a match. The server may
				// search parts we haven't examined, so a miss is not definitive.
				if (part is not BodyPartText body || body.IsAttachment)
					return null;

				var key = Item.PartCacheKey == Guid.Empty ? row.Key : Item.PartCacheKey;
				var section = GetSection (body);
				var path = account.PartReferencePath (key, section);

				if (!File.Exists (path))
					path = account.PartReferencePath (key, "preview." + section);

				if (!File.Exists (path))
					return null;

				try {
					account.ThrowIfDisposed ();

					var blob = account.BlobPath (path);
					var candidate = index != null ? index.MayMatch (blob, true, term) : true;

					if (candidate == false)
						return false;

					using var stream = account.OpenBlob (blob);
					using var entity = MimeEntity.Load (stream, cancellationToken);

					if (entity is not TextPart leaf || leaf.IsAttachment)
						return null;

					var text = leaf.Text;

					if (!candidate.HasValue)
						index!.Add (blob, null, text);

					return Contains (text, term.Text);
				} catch (FileNotFoundException) {
					// The section may have been evicted since the reference was checked.
					return null;
				}
			}

			bool? MatchContent (TextSearchQuery term)
			{
				bool headers = term.Term == SearchTerm.MessageContains;
				var raw = GetMessage (out var excluded, term);

				if (excluded)
					return false;

				if (raw != null) {
					if (headers && HeadersContain (raw, null, term.Text))
						return true;

					return (bodyText ?? BodyText (raw, cancellationToken)).Any (text => Contains (text, term.Text));
				}

				if (headers && Item.HeaderValues?.Values.Any (values => values.Any (value => Contains (value, term.Text))) == true)
					return true;

				if (Item.BodyStructure == null || !BodyPart.TryParse (Item.BodyStructure, out var root) || root == null)
					return null;

				var match = MatchCachedBody (root, term);

				// A collection of MIME sections never proves all message headers are cached.
				return headers && match != true ? null : match;
			}

			bool? HasFlag (MessageFlags flag)
			{
				if ((row.Flags & flag) != 0)
					return true;

				return (row.KnownFlags & flag) != 0 ? false : (bool?) null;
			}

			bool? HasKeyword (string keyword)
			{
				if (Item.Keywords.Contains (keyword, StringComparer.OrdinalIgnoreCase))
					return true;

				if (HasFlag (MessageFlags.UserDefined).HasValue || Item.AbsentKeywords?.Contains (keyword, StringComparer.OrdinalIgnoreCase) == true)
					return false;

				return null;
			}

			public bool? Match (SearchQuery query)
			{
				if (query is BinarySearchQuery binary) {
					var left = Match (binary.Left);

					if (binary.Term == SearchTerm.And)
						return left == false ? false : left & Match (binary.Right);

					return left == true ? true : left | Match (binary.Right);
				}

				if (query is UnarySearchQuery unary) {
					var operand = Match (unary.Operand);

					return query.Term == SearchTerm.Not ? !operand : operand == true ? true : (bool?) null;
				}

				if (query is UidSearchQuery uid)
					return row.Uid == 0 ? (bool?) null : uid.Uids.Any (u => u.Id == row.Uid);

				if (query is HeaderSearchQuery header) {
					if (Item.HeaderValues != null && Item.HeaderValues.TryGetValue (header.Field, out var values))
						return values.Any (value => Contains (value, header.Value));

					if (MatchIdentifier (header.Field, header.Value) is bool match)
						return match;

					var raw = GetMessage (out _);

					return raw == null ? (bool?) null : HeadersContain (raw, header.Field, header.Value);
				}

				if (query is TextSearchQuery term) {
					switch (term.Term) {
					case SearchTerm.Keyword: return HasKeyword (term.Text);
					case SearchTerm.NotKeyword: return !HasKeyword (term.Text);
					case SearchTerm.SubjectContains:
					case SearchTerm.FromContains:
					case SearchTerm.ToContains:
					case SearchTerm.CcContains:
					case SearchTerm.BccContains:
						return row.Contains (term);
					case SearchTerm.BodyContains:
					case SearchTerm.MessageContains:
						return MatchContent (term);
					default: return null;
					}
				}

				if (query is DateSearchQuery date) {
					var d = query.Term == SearchTerm.SentBefore || query.Term == SearchTerm.SentOn || query.Term == SearchTerm.SentSince ? row.Sent : Item.InternalDate;

					if (!d.HasValue)
						return null;

					switch (query.Term) {
					case SearchTerm.DeliveredAfter: case SearchTerm.SentSince: return d.Value.Date >= date.Date.Date;
					case SearchTerm.DeliveredBefore: case SearchTerm.SentBefore: return d.Value.Date < date.Date.Date;
					case SearchTerm.DeliveredOn: case SearchTerm.SentOn: return d.Value.Date == date.Date.Date;
					default: return null;
					}
				}

				if (query is NumericSearchQuery number) {
					switch (query.Term) {
					case SearchTerm.ModSeq: return Item.ModSeq.HasValue ? Item.ModSeq.Value >= number.Value : (bool?) null;
					case SearchTerm.LargerThan: return Item.Size.HasValue ? (ulong) Item.Size.Value > number.Value : (bool?) null;
					case SearchTerm.SmallerThan: return Item.Size.HasValue ? (ulong) Item.Size.Value < number.Value : (bool?) null;
					default: return null;
					}
				}

				switch (query.Term) {
				case SearchTerm.All: return true;
				case SearchTerm.Seen: return HasFlag (MessageFlags.Seen);
				case SearchTerm.NotSeen: return !HasFlag (MessageFlags.Seen);
				case SearchTerm.Answered: return HasFlag (MessageFlags.Answered);
				case SearchTerm.NotAnswered: return !HasFlag (MessageFlags.Answered);
				case SearchTerm.Flagged: return HasFlag (MessageFlags.Flagged);
				case SearchTerm.NotFlagged: return !HasFlag (MessageFlags.Flagged);
				case SearchTerm.Draft: return HasFlag (MessageFlags.Draft);
				case SearchTerm.NotDraft: return !HasFlag (MessageFlags.Draft);
				case SearchTerm.Deleted: return HasFlag (MessageFlags.Deleted);
				case SearchTerm.NotDeleted: return !HasFlag (MessageFlags.Deleted);
				case SearchTerm.Recent: return HasFlag (MessageFlags.Recent);
				case SearchTerm.NotRecent: return !HasFlag (MessageFlags.Recent);
				case SearchTerm.New: return HasFlag (MessageFlags.Recent) & !HasFlag (MessageFlags.Seen);
				default: return null;
				}
			}
		}
	}
}
