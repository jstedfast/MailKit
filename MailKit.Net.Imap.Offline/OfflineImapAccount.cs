//
// OfflineImapAccount.cs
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
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Collections.Generic;
using System.Security.Cryptography;

using MailKit.Search;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// A persistent offline view and write journal for one IMAP account.
	/// </summary>
	/// <remarks>
	/// Local reads and queued edits do not require a connection. Synchronization and replay use
	/// an authenticated connection for the same account.
	/// </remarks>
	public sealed partial class OfflineImapAccount : IDisposable
	{
		readonly Dictionary<Guid, OfflineImapSummaryPolicy> summaryPolicies = new Dictionary<Guid, OfflineImapSummaryPolicy> ();
		readonly Dictionary<Guid, OfflineImapMessage> deferredEdits = new Dictionary<Guid, OfflineImapMessage> ();
		readonly SemaphoreSlim gate = new SemaphoreSlim (1, 1);
		readonly IOfflineImapContentProtector? protector;
		readonly IOfflineImapMetadataStore database;
		readonly object loadLock = new object ();
		readonly FileStream ownership;
		readonly string bodies;

		List<OfflineImapOperation> deferredJournal = new List<OfflineImapOperation> ();
		List<OfflineImapMessage> pendingMessages = new List<OfflineImapMessage> ();
		HashSet<Guid> hiddenMessages = new HashSet<Guid> ();
		HashSet<Guid> hiddenFolders = new HashSet<Guid> ();
		OfflineImapState? journalBaseline, journalView;
		volatile OfflineImapState loadedState = null!;
		volatile SummaryIndex loadedIndex = null!;
		volatile OfflineImapDatabase? pageStore;
		bool independentMessages;
		volatile bool disposed;
		long revision;

		internal (string Path, string AccountId) StoreIdentity { get; }

		OfflineImapState state {
			get {
				lock (loadLock) {
					EnsureLoaded ();
					return loadedState;
				}
			}
			set {
				loadedState = value;
			}
		}

		SummaryIndex summaryIndex {
			get {
				lock (loadLock) {
					EnsureLoaded ();
					return loadedIndex;
				}
			}
			set {
				loadedIndex = value;
			}
		}

		/// <summary>
		/// Open or create an account cache in a private directory. Only one owner may open it at a time.
		/// </summary>
		/// <remarks>
		/// The account directory must not be shared with another open account. Use the same account
		/// identifier when reopening the cache.
		/// </remarks>
		/// <param name="directory">A dedicated directory, protected by the application against access by other users.</param>
		/// <param name="accountId">A stable identifier including the server and authenticated user.</param>
		/// <exception cref="ArgumentNullException">
		/// <para><paramref name="directory"/> is <see langword="null"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="accountId"/> is <see langword="null"/>.</para>
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <para><paramref name="directory"/> is not a valid directory path.</para>
		/// <para>-or-</para>
		/// <para><paramref name="accountId"/> is empty or consists only of white space.</para>
		/// </exception>
		/// <exception cref="IOException">
		/// <para>The account directory is already in use.</para>
		/// <para>-or-</para>
		/// <para>An I/O error occurred while opening the cache.</para>
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The cache belongs to another account.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The cache uses an unsupported schema version.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// <para>Required offline cache metadata is missing or unrecognized.</para>
		/// <para>-or-</para>
		/// <para>The cache contains an unknown entry type.</para>
		/// <para>-or-</para>
		/// <para>The cache contains a <see langword="null"/> entry.</para>
		/// </exception>
		/// <exception cref="System.Text.Json.JsonException">
		/// A stored entry could not be deserialized.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// <para>The SQLite database could not be opened.</para>
		/// <para>-or-</para>
		/// <para>The SQLite database could not be read.</para>
		/// <para>-or-</para>
		/// <para>The SQLite database could not be updated.</para>
		/// </exception>
		public OfflineImapAccount (string directory, string accountId) : this (directory, accountId, (path, id) => new OfflineImapDatabase (path, id))
		{
		}

		/// <summary>
		/// Open the default SQLite cache, optionally deferring full metadata loading.
		/// </summary>
		/// <remarks>
		/// Deferred loading overlays the pending journal on SQLite folder lists and summary pages.
		/// The first such open builds a persistent index for existing rows. Full snapshots and
		/// synchronization may still load the entire account.
		/// </remarks>
		/// <param name="directory">The private account cache directory.</param>
		/// <param name="accountId">The stable account identity.</param>
		/// <param name="deferMessageLoad">Whether to defer loading message metadata for browsing.</param>
		/// <exception cref="ArgumentNullException">
		/// The directory or identity is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The directory or identity is invalid.
		/// </exception>
		/// <exception cref="IOException">
		/// The directory is already in use or an I/O error occurred.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the cache was denied.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The cache belongs to another account.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The schema version is unsupported.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// <para>Required offline cache metadata is missing or unrecognized.</para>
		/// <para>-or-</para>
		/// <para>The cache contains an unknown entry type.</para>
		/// <para>-or-</para>
		/// <para>The cache contains a <see langword="null"/> entry.</para>
		/// </exception>
		/// <exception cref="JsonException">
		/// A stored entry could not be deserialized.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The database could not be opened, read or updated.
		/// </exception>
		public OfflineImapAccount (string directory, string accountId, bool deferMessageLoad)
			: this (directory, accountId, (path, id) => new OfflineImapDatabase (path, id, deferMessageLoad))
		{
		}

		/// <summary>
		/// Open the default SQLite cache, optionally deferring full metadata loading.
		/// </summary>
		/// <remarks>
		/// Deferred loading overlays the pending journal on SQLite folder lists and summary pages.
		/// The first such open builds a persistent index for existing rows. Full snapshots and
		/// synchronization may still load the entire account.
		/// </remarks>
		/// <param name="directory">The private account cache directory.</param>
		/// <param name="accountId">The stable account identity.</param>
		/// <param name="deferMessageLoad">Whether to defer loading message metadata for browsing.</param>
		/// <param name="summaryPolicy">The summary fields and first-page enrichment to request.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="directory"/>, <paramref name="accountId"/>, or <paramref name="summaryPolicy"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The directory or identity is invalid.
		/// </exception>
		/// <exception cref="IOException">
		/// The directory is already in use or an I/O error occurred.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the cache was denied.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The cache belongs to another account.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The schema version is unsupported.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// <para>Required offline cache metadata is missing or unrecognized.</para>
		/// <para>-or-</para>
		/// <para>The cache contains an unknown entry type.</para>
		/// <para>-or-</para>
		/// <para>The cache contains a <see langword="null"/> entry.</para>
		/// </exception>
		/// <exception cref="JsonException">
		/// A stored entry could not be deserialized.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The database could not be opened, read or updated.
		/// </exception>
		public OfflineImapAccount (string directory, string accountId, bool deferMessageLoad, OfflineImapSummaryPolicy summaryPolicy)
			: this (directory, accountId, (path, id) => new OfflineImapDatabase (path, id, deferMessageLoad), null, summaryPolicy)
		{
		}

		/// <summary>
		/// The default summary cache policy for folders without an override.
		/// </summary>
		/// <remarks>
		/// Opening a SQLite cache with an explicit policy saves it as the default. Opening without
		/// one reuses the saved default. Changing the policy does not discard cached summaries.
		/// </remarks>
		/// <value>The summary policy used by this account.</value>
		public OfflineImapSummaryPolicy SummaryPolicy { get; }

		/// <summary>
		/// Get the effective summary policy for a folder.
		/// </summary>
		/// <remarks>
		/// Folders without an override inherit <see cref="SummaryPolicy"/>.
		/// </remarks>
		/// <param name="folderKey">The stable local folder key.</param>
		/// <returns>The effective summary policy.</returns>
		/// <exception cref="ArgumentException">
		/// The folder key is empty.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		public OfflineImapSummaryPolicy GetSummaryPolicy (Guid folderKey)
		{
			lock (loadLock) {
				ThrowIfDisposed ();
				return summaryPolicies.TryGetValue (RequiredKey (folderKey), out var policy) ? policy : SummaryPolicy;
			}
		}

		/// <summary>
		/// Save or remove a folder's summary policy.
		/// </summary>
		/// <remarks>
		/// The override follows the local key across renames. It takes effect on subsequent
		/// refreshes or page requests; setting it does not fetch content or invalidate checkpoints.
		/// </remarks>
		/// <param name="folderKey">The stable local folder key.</param>
		/// <param name="policy">The override, or <see langword="null"/> to inherit the account default.</param>
		/// <exception cref="ArgumentException">
		/// The folder key is empty.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The account does not use the SQLite store.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The policy could not be saved.
		/// </exception>
		public void SetSummaryPolicy (Guid folderKey, OfflineImapSummaryPolicy? policy)
		{
			RequiredKey (folderKey);
			gate.Wait ();

			try {
				lock (loadLock) {
					ThrowIfDisposed ();

					if (database is not OfflineImapDatabase sqlite)
						throw new NotSupportedException ("Persistent folder policies require the SQLite store.");

					sqlite.SaveSummaryPolicy (folderKey, policy);

					if (policy == null)
						summaryPolicies.Remove (folderKey);
					else
						summaryPolicies[folderKey] = policy;
				}
			} finally {
				gate.Release ();
			}
		}

		/// <summary>
		/// Open the offline account using a custom metadata and journal store. The account owns the store
		/// returned by the factory. Raw MIME content remains in the private account directory.
		/// </summary>
		/// <remarks>
		/// The account directory must not be shared with another open account. Use the same account
		/// identifier when reopening the cache. Exceptions from the factory or from loading or
		/// recovering the custom store propagate to the caller.
		/// </remarks>
		/// <param name="directory">The private cache directory for this account.</param>
		/// <param name="accountId">The stable identity of the server and authenticated user.</param>
		/// <param name="openStore">The factory that opens the metadata store for this directory and account.</param>
		/// <param name="protector">The content protector, or <see langword="null"/> to store plaintext MIME.</param>
		/// <exception cref="ArgumentNullException">
		/// <para><paramref name="directory"/> is <see langword="null"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="accountId"/> is <see langword="null"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="openStore"/> is <see langword="null"/>.</para>
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <para><paramref name="directory"/> is not a valid directory path.</para>
		/// <para>-or-</para>
		/// <para><paramref name="accountId"/> is empty or consists only of white space.</para>
		/// </exception>
		/// <exception cref="IOException">
		/// <para>The account directory is already in use.</para>
		/// <para>-or-</para>
		/// <para>An I/O error occurred while opening the cache.</para>
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <paramref name="openStore"/> returned <see langword="null"/>.
		/// </exception>
		public OfflineImapAccount (string directory, string accountId, Func<string, string, IOfflineImapMetadataStore> openStore, IOfflineImapContentProtector? protector = null)
			: this (directory, accountId, openStore, protector, null, false)
		{
		}

		/// <summary>
		/// Open the offline account using a custom metadata and journal store. The account owns the store
		/// returned by the factory. Raw MIME content remains in the private account directory.
		/// </summary>
		/// <remarks>
		/// The account directory must not be shared with another open account. Use the same account
		/// identifier when reopening the cache. Exceptions from the factory or from loading or
		/// recovering the custom store propagate to the caller.
		/// </remarks>
		/// <param name="directory">The private cache directory for this account.</param>
		/// <param name="accountId">The stable identity of the server and authenticated user.</param>
		/// <param name="openStore">The factory that opens the metadata store for this directory and account.</param>
		/// <param name="protector">The content protector, or <see langword="null"/> to store plaintext MIME.</param>
		/// <param name="summaryPolicy">The summary fields and first-page enrichment to request.</param>
		/// <exception cref="ArgumentNullException">
		/// <para><paramref name="directory"/> is <see langword="null"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="accountId"/> is <see langword="null"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="openStore"/> is <see langword="null"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="summaryPolicy"/> is <see langword="null"/>.</para>
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <para><paramref name="directory"/> is not a valid directory path.</para>
		/// <para>-or-</para>
		/// <para><paramref name="accountId"/> is empty or consists only of white space.</para>
		/// </exception>
		/// <exception cref="IOException">
		/// <para>The account directory is already in use.</para>
		/// <para>-or-</para>
		/// <para>An I/O error occurred while opening the cache.</para>
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <paramref name="openStore"/> returned <see langword="null"/>.
		/// </exception>
		public OfflineImapAccount (string directory, string accountId, Func<string, string, IOfflineImapMetadataStore> openStore,
			IOfflineImapContentProtector? protector, OfflineImapSummaryPolicy summaryPolicy)
			: this (directory, accountId, openStore, protector, summaryPolicy ?? throw new ArgumentNullException (nameof (summaryPolicy)), true)
		{
		}

		OfflineImapAccount (string directory, string accountId, Func<string, string, IOfflineImapMetadataStore> openStore,
			IOfflineImapContentProtector? protector, OfflineImapSummaryPolicy? summaryPolicy, bool saveDefault)
		{
			SummaryPolicy = summaryPolicy ?? new OfflineImapSummaryPolicy ();

			if (directory == null)
				throw new ArgumentNullException (nameof (directory));

			if (accountId == null)
				throw new ArgumentNullException (nameof (accountId));

			if (openStore == null)
				throw new ArgumentNullException (nameof (openStore));

			if (string.IsNullOrWhiteSpace (accountId))
				throw new ArgumentException ("An account identity is required.", nameof (accountId));

			this.protector = protector;

			var root = Directory.CreateDirectory (directory).FullName;

			StoreIdentity = (Path.Combine (root, "account.db"), accountId);
			ownership = new FileStream (Path.Combine (root, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

			try {
				bodies = Directory.CreateDirectory (Path.Combine (root, "messages")).FullName;
				database = openStore (Path.Combine (root, "account.db"), accountId) ?? throw new InvalidOperationException ("The store factory returned null.");

				try {
					if (database is OfflineImapDatabase sqlite) {
						sqlite.ReadSummaryPolicies (summaryPolicies);

						if (saveDefault)
							sqlite.SaveSummaryPolicy (Guid.Empty, SummaryPolicy);
						else if (summaryPolicies.TryGetValue (Guid.Empty, out var saved))
							SummaryPolicy = saved;

						summaryPolicies.Remove (Guid.Empty);
						var journal = sqlite.ReadOperations ();

						if (sqlite.DeferMessageLoad || journal.Count != 0)
							OpenJournal (sqlite, journal, recover: true);
						else
							LoadState ();
					} else {
						LoadState (recover: true);
					}
				} catch {
					database.Dispose ();
					throw;
				}
			} catch {
				ownership.Dispose ();
				throw;
			}
		}

		static OfflineImapState CopyJournalState (OfflineImapState baseline)
		{
			return new OfflineImapState {
				Folders = baseline.Folders.Select (folder => folder.Clone ()).ToList (),
				Messages = baseline.Messages.Select (message => message.Clone ()).ToList (),
				Operations = baseline.Operations.Select (op => op.Clone ()).ToList ()
			};
		}

		void OpenJournal (OfflineImapDatabase store, List<OfflineImapOperation> journal, bool recover)
		{
			var scope = store.LoadJournalScope (journal, Array.Empty<Guid> (), Array.Empty<Guid> ());

			if (recover && journal.Any (op => op.Status == OfflineImapOperationStatus.InFlight)) {
				// The server may have applied the command before we lost its reply. Keep the
				// intent for resolution rather than replaying a possibly successful mutation.
				var recovered = CopyJournalState (scope);

				RecoverInFlight (recovered);
				store.SaveJournalScope (recovered);
				scope = recovered;
			}

			SetJournalView (store, scope);
		}

		// A full sync or snapshot can have populated the in-memory index. It must not
		// make the next journal transaction clone the account.
		void EnsureJournalStore ()
		{
			if (ReplayStore == null && database is OfflineImapDatabase store)
				OpenJournal (store, store.ReadOperations (), recover: false);
		}

		void SetJournalView (OfflineImapDatabase sqlite, OfflineImapState baseline)
		{
			// The baseline contains the cached rows touched by the journal, not the whole
			// account. Apply local intent to a copy so replay can still verify the original
			// mailbox and message identities even when a pending move hides its source.
			var view = CopyJournalState (baseline);
			bool projected = ApplyPending (view);
			bool flagsOnly = sqlite.DeferMessageLoad && projected && view.Operations.All (op => op.Status == OfflineImapOperationStatus.Pending &&
				op.Kind is OfflineImapOperationKind.AddFlags or OfflineImapOperationKind.RemoveFlags or OfflineImapOperationKind.SetFlags);

			deferredJournal = baseline.Operations;
			deferredEdits.Clear ();

			var editedKeys = new HashSet<Guid> (view.Operations.Select (op => op.MessageKey));

			foreach (var message in view.Messages) {
				if (!flagsOnly || editedKeys.Contains (message.Key))
					deferredEdits.Add (message.Key, message);
			}

			hiddenMessages = new HashSet<Guid> (baseline.Messages.Select (offlineMessage => offlineMessage.Key).Except (view.Messages.Select (offlineMessage => offlineMessage.Key)));
			hiddenFolders = new HashSet<Guid> (baseline.Folders.Select (folder => folder.Key).Except (view.Folders.Select (folder => folder.Key)));

			var persisted = new HashSet<Guid> (baseline.Messages.Select (offlineMessage => offlineMessage.Key));

			pendingMessages = view.Messages.Where (offlineMessage => !persisted.Contains (offlineMessage.Key)).ToList ();

			// Flags change what a row displays, but not which page it belongs on. Other
			// operations need the projected membership when resolving indexes and anchors.
			journalView = flagsOnly ? null : view;
			journalBaseline = flagsOnly ? null : baseline;
			independentMessages = !flagsOnly && projected && baseline.Operations.All (IsMessageIntent);

			// Server refreshes always read the persisted baseline. A mixed journal
			// adds a projected view for readers; it need not disable indexed sync.
			pageStore = sqlite.DeferMessageLoad ? sqlite : null;
			loadedIndex = null!;
			loadedState = null!;
		}

		void LoadState (bool recover = false)
		{
			var snapshot = database.Load ();

			if (recover && RecoverInFlight (snapshot)) {
				database.Save (snapshot);
				PublishChange ();
			}

			loadedIndex = new SummaryIndex (snapshot, !(database is OfflineImapDatabase));
			loadedState = snapshot;
			deferredJournal.Clear ();
			deferredEdits.Clear ();
			journalView = null;
			independentMessages = false;
			journalBaseline = null;
			hiddenMessages.Clear ();
			hiddenFolders.Clear ();
			pendingMessages.Clear ();
			pageStore = null;
		}

		void EnsureLoaded ()
		{
			if (pageStore != null || loadedState == null) {
				lock (loadLock) {
					ThrowIfDisposed ();

					if (pageStore != null || loadedState == null)
						LoadState ();
				}
			}
		}

		void ThrowIfDisposed ()
		{
			if (disposed)
				throw new ObjectDisposedException (nameof (OfflineImapAccount));
		}

		OfflineImapState CloneState ()
		{
			var type = OfflineImapJsonContext.Default.OfflineImapState;

			return JsonSerializer.Deserialize (JsonSerializer.SerializeToUtf8Bytes (state, type), type)!;
		}

		void Commit (OfflineImapState next)
		{
			var index = new SummaryIndex (next, !(database is OfflineImapDatabase));

			database.Save (next);
			state = next;
			summaryIndex = index;

			PublishChange ();
		}

		sealed class SummaryIndex
		{
			readonly Dictionary<(Guid Folder, uint Uid), Guid>? serverKeys;
			readonly Dictionary<Guid, (Guid Folder, int Index)> positions;
			readonly Dictionary<Guid, OfflineImapMessage[]> messages;
			readonly Dictionary<Guid, OfflineImapFolder> folders;
			readonly bool projectTail = true;

			public SummaryIndex (OfflineImapState baseline, bool indexServerKeys)
			{
				var view = baseline;

				if (indexServerKeys) {
					serverKeys = new Dictionary<(Guid Folder, uint Uid), Guid> ();

					foreach (var message in baseline.Messages) {
						if (message.Uid != 0)
							serverKeys[(message.FolderKey, message.Uid)] = message.Key;
					}
				}

				if (baseline.Operations.Count > 0) {
					// Project in journal order, including cross-folder dependencies and conflicts.
					// Only existing messages targeted by an edit can be modified by ApplyPending.
					var edited = new HashSet<Guid> (baseline.Operations.Select (op => op.MessageKey));

					view = new OfflineImapState {
						Folders = baseline.Folders.Select (folder => folder.Clone ()).ToList (),
						Messages = baseline.Messages.Select (message => edited.Contains (message.Key) ? message.Clone () : message).ToList (),
						Operations = baseline.Operations
					};

					projectTail = ApplyPending (view);
				}

				folders = view.Folders.ToDictionary (folder => folder.Key);

				// The stable sort keeps pending (UID-less) appends in journal order.
				messages = view.Messages.GroupBy (message => message.FolderKey).ToDictionary (group => group.Key,
					group => group.OrderBy (message => message.Uid == 0 ? long.MaxValue : message.Uid).ToArray ());
				positions = new Dictionary<Guid, (Guid, int)> (view.Messages.Count);

				foreach (var pair in messages) {
					for (int i = 0; i < pair.Value.Length; i++)
						positions.Add (pair.Value[i].Key, (pair.Key, i));
				}
			}

			/// <summary>
			/// Look up baseline keys, including memberships hidden by pending edits, for a snapshot-backed store.
			/// </summary>
			public Dictionary<uint, Guid> GetMembershipKeys (Guid folderKey, UniqueId[] uids)
			{
				var keys = new Dictionary<uint, Guid> ();

				foreach (var uid in uids) {
					if (serverKeys!.TryGetValue ((folderKey, uid.Id), out var key))
						keys[uid.Id] = key;
				}

				return keys;
			}

			public OfflineImapMessage? FindMessage (Guid key)
			{
				return positions.TryGetValue (key, out var position) ? messages[position.Folder][position.Index] : null;
			}

			public IEnumerable<OfflineImapMessage> GetSearchRows (Guid folderKey)
			{
				if (!folders.ContainsKey (folderKey))
					throw new KeyNotFoundException ("Unknown mailbox.");

				lock (positions)
					return messages.TryGetValue (folderKey, out var members) ? members.ToArray ().Select (m => m.Clone ()) : Array.Empty<OfflineImapMessage> ();
			}

			public OfflineImapMessage PrepareFlags (OfflineImapOperation op)
			{
				if (!positions.TryGetValue (op.MessageKey, out var position))
					throw new JournalConflictException ("The cached message no longer exists.");

				if (!folders.TryGetValue (position.Folder, out var folder))
					throw new JournalConflictException ("The cached folder no longer exists.");

				var source = messages[position.Folder][position.Index];

				return PrepareFlags (op, source, folder);
			}

			public static OfflineImapMessage PrepareFlags (OfflineImapOperation op, OfflineImapMessage source, OfflineImapFolder folder)
			{
				op.FolderKey = source.FolderKey;
				op.ExpectedUid = source.Uid;
				op.UnchangedSince = source.ModSeq;
				op.ExpectedValidity = folder.UidValidity;
				op.ExpectedFolderId = folder.ServerId;

				var edited = source.Clone ();
				ProjectFlags (edited, op);

				return edited;
			}

			public void PublishFlags (OfflineImapMessage[] edits)
			{
				if (!projectTail)
					return;

				lock (positions) {
					foreach (var message in edits) {
						var position = positions[message.Key];

						messages[position.Folder][position.Index] = message;
					}
				}
			}

			public IList<OfflineImapMessageSummary> GetSummaries (Guid folderKey, int offset, int count, SortOrder order, Guid? anchor)
			{
				if (!folders.TryGetValue (folderKey, out var folder))
					throw new KeyNotFoundException ("Unknown mailbox.");

				if (!messages.TryGetValue (folderKey, out var members))
					return new List<OfflineImapMessageSummary> ();

				bool reverse = order == SortOrder.Descending;
				long start = offset;

				if (anchor.HasValue) {
					if (positions.TryGetValue (anchor.Value, out var position) && position.Folder == folderKey)
						start += reverse ? members.Length - 1 - position.Index : position.Index;
					else
						start = 0;
				}

				start = Math.Max (0, Math.Min (start, members.Length));
				count = Math.Min (count, members.Length - (int) start);

				int first = reverse ? members.Length - (int) start - count : (int) start;
				var page = new OfflineImapMessage[count];

				lock (positions)
					Array.Copy (members, first, page, 0, count);

				var summaries = new List<OfflineImapMessageSummary> (count);

				for (int i = 0; i < count; i++) {
					int index = reverse ? count - 1 - i : i;

					summaries.Add (new OfflineImapMessageSummary (page[index], folder.UidValidity, first + index));
				}

				return summaries;
			}

			public IList<OfflineImapFolder> GetFolders ()
			{
				return folders.Values.Select (folder => folder.Clone ()).ToList ();
			}
		}

		/// <summary>
		/// Gets the in-process revision, incremented after each committed change.
		/// </summary>
		/// <remarks>
		/// Use this value with WaitForChangeAsync to detect changes since a snapshot was displayed.
		/// It is not a persistent IMAP checkpoint.
		/// </remarks>
		/// <value>The current in-process revision of the account cache.</value>
		public long Revision {
			get { return Interlocked.Read (ref revision); }
		}

		/// <summary>
		/// Get whether the account's edit journal contains any entries.
		/// </summary>
		/// <remarks>
		/// Includes conflicts and operations with uncertain outcomes, not just edits ready to replay.
		/// </remarks>
		/// <value><see langword="true"/> if any journal entries remain.</value>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		public bool HasJournalEntries {
			get {
				ThrowIfDisposed ();

				lock (loadLock)
					return ReplayStore != null ? deferredJournal.Count != 0 : state.Operations.Count != 0;
			}
		}

		/// <summary>
		/// Get the cached folders, including optimistic local folder changes.
		/// </summary>
		/// <remarks>
		/// Reads folder metadata without copying cached messages. Changing the returned
		/// folders does not modify the account or journal.
		/// </remarks>
		/// <returns>A detached list of cached folders.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		public IList<OfflineImapFolder> GetFolders ()
		{
			ThrowIfDisposed ();

			lock (loadLock) {
				ThrowIfDisposed ();

				if (journalView != null) {
					var folders = ((OfflineImapDatabase) database).GetFolders ().Where (folder => !hiddenFolders.Contains (folder.Key)).ToDictionary (folder => folder.Key);

					foreach (var folder in journalView.Folders)
						folders[folder.Key] = folder.Clone ();

					return folders.Values.OrderBy (folder => folder.FullName, StringComparer.Ordinal).ToList ();
				}

				if (pageStore != null)
					return pageStore.GetFolders ();
			}

			return summaryIndex.GetFolders ();
		}

		/// <summary>
		/// Get a detached snapshot including optimistic local changes, without using the network.
		/// </summary>
		/// <remarks>
		/// The snapshot includes pending local edits. Changing its contents does not modify the
		/// account or journal.
		/// </remarks>
		/// <returns>A detached account snapshot including projected local changes and the ordered journal.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		public OfflineImapState GetSnapshot ()
		{
			ThrowIfDisposed ();

			var snapshot = CloneState ();
			ApplyPending (snapshot);

			return snapshot;
		}

		/// <summary>
		/// Get optimistic summaries in UID order with pending appends last. Sort or thread the returned
		/// list using MessageSorter or MessageThreader without further access to the store.
		/// </summary>
		/// <remarks>
		/// Pending appends follow messages with known UIDs. The returned list is detached from
		/// subsequent cache updates.
		/// </remarks>
		/// <param name="folderKey">The local mailbox key.</param>
		/// <returns>The cached summaries for the requested mailbox.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// <paramref name="folderKey"/> does not identify a cached mailbox.
		/// </exception>
		public IList<OfflineImapMessageSummary> GetSummaries (Guid folderKey)
		{
			return GetSummaries (folderKey, 0, int.MaxValue, SortOrder.Ascending);
		}

		/// <summary>
		/// Gets a durable token for validating previously observed envelope coverage.
		/// </summary>
		/// <remarks>
		/// Compare tokens only for the same folder and UIDVALIDITY. Adding envelopes does not invalidate
		/// earlier observations; losing coverage or remapping memberships can invalidate the token.
		/// </remarks>
		/// <param name="folderKey">The local mailbox key.</param>
		/// <returns>An opaque token, or null when durable coverage cannot be established.</returns>
		/// <exception cref="ObjectDisposedException">The account was disposed.</exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">The cache could not persist the token.</exception>
		public Guid? GetEnvelopeCoverageToken (Guid folderKey)
		{
			lock (loadLock) {
				ThrowIfDisposed ();

				return database is OfflineImapDatabase store && hiddenMessages.Count == 0 && deferredEdits.Count == 0 ?
					store.GetEnvelopeCoverageToken (folderKey) : (Guid?) null;
			}
		}

		/// <summary>Count cached server memberships with a message envelope in the specified folder.</summary>
		/// <remarks>This measures summary coverage, not downloaded message bodies. Pending appends without a server UID are excluded.</remarks>
		/// <param name="folderKey">The local mailbox key.</param>
		/// <returns>The number of cached envelopes, or zero if none are stored.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The cache could not be read.
		/// </exception>
		public int GetCachedEnvelopeCount (Guid folderKey)
		{
			lock (loadLock) {
				ThrowIfDisposed ();

				if (database is OfflineImapDatabase store)
					return store.GetCachedEnvelopeCount (folderKey);

				return state.Messages.Count (m => m.FolderKey == folderKey && m.Uid != 0 && m.Envelope != null);
			}
		}

		/// <summary>
		/// Gets previously indexed IMAP internal dates by server UID without building an arrival index.
		/// </summary>
		/// <remarks>
		/// Only use dates for UIDs still present in the server result. An absent index, an unknown
		/// date, or a different UID generation supplies no date; fetch missing values from the server.
		/// </remarks>
		/// <param name="folderKey">Local mailbox key.</param>
		/// <param name="uidValidity">UIDVALIDITY of the selected server mailbox.</param>
		/// <param name="cancellationToken">Cancels reading the index.</param>
		/// <returns>Known immutable arrival dates for the specified generation.</returns>
		/// <exception cref="ArgumentOutOfRangeException">The UID validity is zero.</exception>
		/// <exception cref="ObjectDisposedException">The account was disposed.</exception>
		/// <exception cref="OperationCanceledException">The operation was canceled.</exception>
		public IReadOnlyDictionary<uint, DateTimeOffset> GetIndexedInternalDates (Guid folderKey, uint uidValidity, CancellationToken cancellationToken = default)
		{
			RequiredKey (folderKey);
			if (uidValidity == 0)
				throw new ArgumentOutOfRangeException (nameof (uidValidity));

			lock (loadLock) {
				ThrowIfDisposed ();
				cancellationToken.ThrowIfCancellationRequested ();

				return database is OfflineImapDatabase store ? store.ReadIndexedInternalDates (folderKey, uidValidity, cancellationToken) :
					new Dictionary<uint, DateTimeOffset> ();
			}
		}

		/// <summary>
		/// Gets membership keys with cached envelopes in IMAP arrival (internal date) order.
		/// </summary>
		/// <remarks>
		/// This is a local snapshot, including projected edits. Missing dates sort as the earliest
		/// possible instant. Ties use ascending UID, then membership key, in either direction.
		/// </remarks>
		/// <param name="folderKey">The cached mailbox.</param>
		/// <param name="order">Ascending or descending arrival time.</param>
		/// <param name="excludeDeleted">Include only memberships known not to have the Deleted flag.</param>
		/// <param name="cancellationToken">Cancels local index creation or reading.</param>
		/// <returns>Ordered stable local keys, not server UIDs.</returns>
		/// <exception cref="ArgumentOutOfRangeException">The order is neither ascending nor descending.</exception>
		/// <exception cref="KeyNotFoundException">The mailbox is not cached.</exception>
		/// <exception cref="ObjectDisposedException">The account was disposed.</exception>
		/// <exception cref="OperationCanceledException">The operation was canceled.</exception>
		public Guid[] GetCachedArrivalKeys (Guid folderKey, SortOrder order, bool excludeDeleted, CancellationToken cancellationToken = default)
		{
			if (order != SortOrder.Ascending && order != SortOrder.Descending)
				throw new ArgumentOutOfRangeException (nameof (order));

			lock (loadLock) {
				ThrowIfDisposed ();

				cancellationToken.ThrowIfCancellationRequested ();

				if (pageStore != null && journalView == null) {
					if (pageStore.FindFolder (folderKey) == null)
						throw new KeyNotFoundException ("Unknown mailbox.");

					return pageStore.GetArrivalKeys (folderKey, order, excludeDeleted, deferredEdits, cancellationToken);
				}
			}

			return ProjectedArrivals (folderKey, order, excludeDeleted, cancellationToken).Select (h => h.Key).ToArray ();
		}

		/// <summary>
		/// Gets cached envelope memberships, internal dates and deletion states in arrival order.
		/// </summary>
		/// <remarks>
		/// The snapshot includes pending edits and never contacts the server. Keys identify local
		/// memberships, not server UIDs. Missing dates sort as the earliest possible instant.
		/// Equal dates use ascending UID, then membership key, in either direction.
		/// </remarks>
		/// <param name="folderKey">The local mailbox key.</param>
		/// <param name="order">Ascending or descending arrival time.</param>
		/// <param name="cancellationToken">Cancels local index creation or reading.</param>
		/// <returns>Membership keys with UTC internal dates and Deleted flag values. Unknown values are null.</returns>
		/// <exception cref="ArgumentException">
		/// The mailbox key is empty.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The order is neither ascending nor descending.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The mailbox is not cached.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account was disposed.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The cached arrival index is incomplete.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public (Guid Key, DateTimeOffset? InternalDate, bool? IsDeleted)[] GetCachedArrivals (Guid folderKey, SortOrder order, CancellationToken cancellationToken = default)
		{
			RequiredKey (folderKey);
			if (order != SortOrder.Ascending && order != SortOrder.Descending)
				throw new ArgumentOutOfRangeException (nameof (order));

			lock (loadLock) {
				ThrowIfDisposed ();
				cancellationToken.ThrowIfCancellationRequested ();

				if (pageStore != null && journalView == null) {
					if (pageStore.FindFolder (folderKey) == null)
						throw new KeyNotFoundException ("Unknown mailbox.");

					return pageStore.GetArrivals (folderKey, order, deferredEdits, cancellationToken);
				}
			}

			return ProjectedArrivals (folderKey, order, false, cancellationToken);
		}

		(Guid Key, DateTimeOffset? InternalDate, bool? IsDeleted)[] ProjectedArrivals (Guid folderKey, SortOrder order, bool excludeDeleted, CancellationToken cancellationToken)
		{
			var hits = new List<(DateTimeOffset? Date, uint Uid, Guid Key, bool? Deleted)> ();

			foreach (var row in GetSearchRows (folderKey, false, cancellationToken)) {
				cancellationToken.ThrowIfCancellationRequested ();

				var item = row.Item;

				if (item.Envelope == null || (excludeDeleted && item.IsDeleted != false))
					continue;

				hits.Add ((item.InternalDate?.ToUniversalTime (), item.Uid, item.Key, item.IsDeleted));
			}

			var sorted = order == SortOrder.Descending ? hits.OrderByDescending (h => h.Date.GetValueOrDefault ()) : hits.OrderBy (h => h.Date.GetValueOrDefault ());
			var rows = sorted.ThenBy (h => h.Uid).ThenBy (h => h.Key).Select (h => (h.Key, h.Date, h.Deleted)).ToArray ();

			cancellationToken.ThrowIfCancellationRequested ();

			return rows;
		}

		/// <summary>
		/// Tries to read displayable membership keys from the SQLite summary sort indexes without using the network.
		/// </summary>
		/// <remarks>
		/// The first request builds all four indexes together; later requests apply only changed memberships.
		/// Text compares ordinally without case. Equal values use ascending UID, then membership key, even
		/// for descending order. If an optimistic journal or another metadata store requires a projected
		/// scan, the caller must sort its projected summaries instead.
		/// </remarks>
		/// <param name="folderKey">The cached mailbox.</param>
		/// <param name="field">Primary sort value.</param>
		/// <param name="order">Ascending or descending primary order.</param>
		/// <param name="excludeDeleted">Include only memberships known not to be deleted.</param>
		/// <param name="importancePolicyId">Stable application identifier and version for the rank function. Change it when its semantics change; cached ranks are rebuilt.</param>
		/// <param name="rankImportance">Deterministic rank for cached headers, which may be null. Called during indexing; must not access the account.</param>
		/// <param name="keys">Detached local membership keys on success; empty if an indexed view is unavailable.</param>
		/// <param name="cancellationToken">Cancels the local build, refresh or read.</param>
		/// <returns>True when the index represents the current view, including when that view is empty.</returns>
		/// <exception cref="ArgumentOutOfRangeException">The field or direction is unsupported.</exception>
		/// <exception cref="ArgumentException">No importance policy identifier was provided.</exception>
		/// <exception cref="ArgumentNullException">No rank function was provided.</exception>
		/// <exception cref="KeyNotFoundException">The mailbox is not in the indexed cache.</exception>
		/// <exception cref="ObjectDisposedException">The account was disposed.</exception>
		/// <exception cref="OperationCanceledException">The operation was canceled.</exception>
		public bool TryGetCachedSummaryKeys (Guid folderKey, OfflineImapSummaryOrder field, SortOrder order,
			bool excludeDeleted, string importancePolicyId, Func<MimeKit.HeaderList?, int> rankImportance, out Guid[] keys, CancellationToken cancellationToken = default)
		{
			if (field < OfflineImapSummaryOrder.From || field > OfflineImapSummaryOrder.To)
				throw new ArgumentOutOfRangeException (nameof (field));

			if (string.IsNullOrWhiteSpace (importancePolicyId))
				throw new ArgumentException ("An importance policy identifier is required.", nameof (importancePolicyId));

			if (rankImportance == null)
				throw new ArgumentNullException (nameof (rankImportance));

			if (order != SortOrder.Ascending && order != SortOrder.Descending)
				throw new ArgumentOutOfRangeException (nameof (order));

			lock (loadLock) {
				ThrowIfDisposed ();

				cancellationToken.ThrowIfCancellationRequested ();

				if (pageStore == null || journalView != null) {
					keys = Array.Empty<Guid> ();
					return false;
				}

				if (pageStore.FindFolder (folderKey) == null)
					throw new KeyNotFoundException ("Unknown mailbox.");

				keys = pageStore.GetSummaryOrderKeys (folderKey, field, order == SortOrder.Descending, excludeDeleted, deferredEdits, importancePolicyId, rankImportance, cancellationToken);

				return true;
			}
		}

		/// <summary>
		/// Read a page of cached summaries in mailbox index order without materializing the rest of the folder.
		/// </summary>
		/// <remarks>
		/// Indexes refer to the full optimistic folder: ascending UID order followed by pending
		/// appends in journal order. Descending order reverses this sequence. An anchor and its
		/// page are resolved against the same view. If the anchor no longer belongs to the folder,
		/// the page starts at the beginning of the requested order.
		/// </remarks>
		/// <param name="folderKey">The cached folder key.</param>
		/// <param name="offset">Zero-based offset in the requested order, relative to the anchor if given.</param>
		/// <param name="count">Maximum number of summaries to return.</param>
		/// <param name="order">Ascending or descending mailbox index order.</param>
		/// <param name="anchor">Optional stable membership key. A negative relative offset starts before it.</param>
		/// <returns>A detached page. Offsets before the beginning start at zero; offsets past the end return an empty page.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The count is negative, the offset is negative without an anchor, or the order is invalid.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder is not cached.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		public IList<OfflineImapMessageSummary> GetSummaries (Guid folderKey, int offset, int count, SortOrder order, Guid? anchor = null)
		{
			if (offset < 0 && !anchor.HasValue)
				throw new ArgumentOutOfRangeException (nameof (offset));

			if (count < 0)
				throw new ArgumentOutOfRangeException (nameof (count));

			if (order != SortOrder.Ascending && order != SortOrder.Descending)
				throw new ArgumentOutOfRangeException (nameof (order));

			ThrowIfDisposed ();

			lock (loadLock) {
				ThrowIfDisposed ();

				if (journalView != null) {
					var store = (OfflineImapDatabase) database;
					var folder = hiddenFolders.Contains (folderKey) ? null : journalView.Folders.Find (folder => folder.Key == folderKey) ?? store.FindFolder (folderKey);

					if (folder == null)
						throw new KeyNotFoundException ("Unknown mailbox.");

					return store.GetPage (folderKey, offset, count, order, anchor, folder, deferredEdits, hiddenMessages, pendingMessages);
				}

				if (pageStore != null)
					return pageStore.GetPage (folderKey, offset, count, order, anchor, deferredEdits);
			}

			return summaryIndex.GetSummaries (folderKey, offset, count, order, anchor);
		}

		/// <summary>
		/// Look up a single projected membership by its stable key.
		/// </summary>
		/// <remarks>
		/// This cache-only lookup does not compute a mailbox sequence index.
		/// </remarks>
		/// <param name="key">The local membership key.</param>
		/// <returns>A detached cached message, or null if no longer visible.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The account was disposed.
		/// </exception>
		public OfflineImapMessage? GetCachedMembership (Guid key)
		{
			lock (loadLock) {
				ThrowIfDisposed ();

				if (hiddenMessages.Contains (key))
					return null;

				if (!deferredEdits.TryGetValue (key, out var item))
					item = ReplayStore is OfflineImapDatabase store ? store.FindMessage (key) : summaryIndex.FindMessage (key);

				return item?.Clone ();
			}
		}

		string ContentPath (Guid key)
		{
			if (database is OfflineImapDatabase { HasPrefetchedContent: true } && protector == null) {
				var path = PrefetchPath (key);

				if (File.Exists (path))
					return path;
			}

			return ReferencePath (key);
		}

		string ReferencePath (Guid key)
		{
			return Path.Combine (bodies, key.ToString ("N") + ".ref");
		}

		string BlobPath (string reference)
		{
			if (reference.EndsWith (".auto", StringComparison.Ordinal))
				return reference;

			var digest = File.ReadAllText (reference);

			if (digest.Length != 64 || !Enumerable.All (digest, c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
				throw new InvalidDataException ("Invalid cached content reference.");

			return Path.Combine (bodies, digest + ".blob");
		}

		void CacheContent (Guid key, Stream stream)
		{
			CacheContent (ReferencePath (key), stream);
		}

		string PartPath (Guid key, string section)
		{
			// Before replay the destination exists only in the projection. After
			// confirmation its durable row carries the same key, even for a move
			// whose source row no longer exists.
			lock (loadLock) {
				ThrowIfDisposed ();

				if (!deferredEdits.TryGetValue (key, out var message))
					message = ReplayStore is OfflineImapDatabase store ? store.FindMessage (key) : summaryIndex.FindMessage (key);

				if (message != null && message.PartCacheKey != Guid.Empty)
					key = message.PartCacheKey;
			}

			return PartReferencePath (key, section);
		}

		string PartReferencePath (Guid key, string section)
		{
			// A fixed-size filename also works for deeply nested MIME trees.
			using var sha = SHA256.Create ();
			var hash = BitConverter.ToString (sha.ComputeHash (Encoding.ASCII.GetBytes (section))).Replace ("-", "");

			return Path.Combine (bodies, key.ToString ("N") + "." + hash + ".part");
		}

		void CacheContent (string path, Stream stream, bool preview = false)
		{
			var temporary = path + "." + Guid.NewGuid ().ToString ("N") + ".tmp";

			try {
				using (var file = new FileStream (temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
					if (protector == null)
						stream.CopyTo (file);
					else
						protector.Protect (stream, file);

					file.Flush (true);
				}

				string digest;

				using (var sha = SHA256.Create ()) {
					using (var file = File.OpenRead (temporary))
						digest = BitConverter.ToString (sha.ComputeHash (file)).Replace ("-", "").ToLowerInvariant ();
				}

				var blob = Path.Combine (bodies, digest + ".blob");

				if (!File.Exists (blob))
					File.Move (temporary, blob);

				using (var file = new FileStream (temporary, FileMode.Create, FileAccess.Write, FileShare.None)) {
					var bytes = Encoding.ASCII.GetBytes (digest);
					file.Write (bytes, 0, bytes.Length);
					file.Flush (true);
				}

				if (File.Exists (path))
					File.Replace (temporary, path, null);
				else
					File.Move (temporary, path);

				RecordContentChange (path);

				if (!preview)
					contentIndexer?.QueueReference (path);
			} finally {
				File.Delete (temporary);
			}
		}

		/// <summary>
		/// Open the original message bytes.
		/// </summary>
		/// <remarks>
		/// This method never downloads missing content. Dispose the returned stream when finished
		/// reading. If a content protector is configured, exceptions it throws while opening
		/// the stream propagate to the caller.
		/// </remarks>
		/// <param name="key">The local message key.</param>
		/// <returns>A readable stream containing the cached MIME message. The caller must dispose it.</returns>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="FileNotFoundException">
		/// <para>No content is cached for <paramref name="key"/>.</para>
		/// <para>-or-</para>
		/// <para>The referenced content file is missing.</para>
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A cached content reference does not contain a valid digest.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		public Stream OpenContent (Guid key)
		{
			return OpenCachedStream (ContentPath (key));
		}

		Stream OpenCachedStream (string path)
		{
			ThrowIfDisposed ();

			return OpenBlob (BlobPath (path));
		}

		Stream OpenBlob (string blob)
		{
			var file = new FileStream (blob, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

			if (protector == null)
				return file;

			try {
				return protector.OpenRead (file);
			} catch {
				file.Dispose ();
				throw;
			}
		}

		/// <summary>
		/// Wait for active writes to finish and close the account. Pending operations remain on disk.
		/// </summary>
		/// <remarks>
		/// Pending edits remain on disk for the next session. Stop the synchronization worker
		/// before closing the account. Exceptions thrown by a custom metadata store during
		/// disposal propagate to the caller.
		/// </remarks>
		public void Dispose ()
		{
			gate.Wait ();

			try {
				if (disposed)
					return;

				disposed = true;
				PublishChange ();

				try {
					lock (loadLock)
						database.Dispose ();
				} finally {
					ownership.Dispose ();
				}
			} finally {
				gate.Release ();
			}
		}
	}
}
