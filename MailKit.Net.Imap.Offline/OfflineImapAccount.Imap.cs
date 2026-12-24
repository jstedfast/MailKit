//
// OfflineImapAccount.Imap.cs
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
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

using MimeKit.IO;
using MailKit.Search;

namespace MailKit.Net.Imap.Offline {
	public partial class OfflineImapAccount
	{
		const FolderAttributes Unselectable = FolderAttributes.NoSelect | FolderAttributes.NonExistent;
		const MessageSummaryItems FlagItems = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags;
		internal const MessageSummaryItems DefaultSummaryItems = FlagItems | MessageSummaryItems.Envelope |
			MessageSummaryItems.BodyStructure | MessageSummaryItems.InternalDate | MessageSummaryItems.Size |
			MessageSummaryItems.EmailId | MessageSummaryItems.ThreadId | MessageSummaryItems.References;
		const int WorkerFetchBatchSize = 200;

#if NET6_0_OR_GREATER
		static readonly ActivitySource pageActivities = new ActivitySource ("MailKit.Net.Imap.Offline.UidPage");
#endif

		static IDisposable? MeasureUidPage (string phase)
		{
#if NET6_0_OR_GREATER
			return pageActivities.StartActivity (phase);
#else
			return null;
#endif
		}

		/// <summary>Get the number of messages per background summary fetch.</summary>
		/// <remarks>Applications scheduling their own backfill may use the worker's batch size without changing the visible page size.</remarks>
		/// <value>The default background summary batch size.</value>
		public static int SummaryFetchBatchSize {
			get { return WorkerFetchBatchSize; }
		}

		/// <summary>
		/// Select the summary fields supported by the current connection.
		/// </summary>
		/// <remarks>
		/// Keep the policy independent of server capabilities. Prefer OBJECTID when both extensions are available.
		/// </remarks>
		/// <param name="folderKey">The cached folder whose policy applies.</param>
		/// <param name="capabilities">The capabilities of the authenticated server.</param>
		/// <returns>The fields to request for this folder.</returns>
		MessageSummaryItems GetSummaryItems (Guid folderKey, ImapCapabilities capabilities)
		{
			var items = (GetSummaryPolicy (folderKey).Items & ~MessageSummaryItems.ModSeq) | FlagItems | MessageSummaryItems.Envelope;

			if (!capabilities.Contains (ImapCapability.ObjectID) && capabilities.Contains (ImapCapability.GMailExt1)) {
				if ((items & MessageSummaryItems.EmailId) != 0)
					items = (items & ~MessageSummaryItems.EmailId) | MessageSummaryItems.GMailMessageId;

				if ((items & MessageSummaryItems.ThreadId) != 0)
					items = (items & ~MessageSummaryItems.ThreadId) | MessageSummaryItems.GMailThreadId;
			}

			return items;
		}

		sealed class PageExtra
		{
			public readonly IMessageSummary Summary;
			public readonly string[] Headers;
			public (BodyPartText Body, byte[] Bytes)? CompletePreview;

			public PageExtra (IMessageSummary summary, string[] headers)
			{
				Summary = summary;
				Headers = headers;
			}
		}

		Dictionary<uint, OfflineImapMessage> ReadPageRows (Guid folderKey, IList<UniqueId> page, OfflineImapState? next)
		{
			lock (loadLock) {
				if (pageStore != null)
					return pageStore.GetPageMessages (folderKey, page);

				var wanted = new HashSet<uint> (page.Select (uid => uid.Id));
				return (next ?? state).Messages.Where (m => m.FolderKey == folderKey && wanted.Contains (m.Uid)).ToDictionary (m => m.Uid);
			}
		}

		async Task<Dictionary<uint, PageExtra>?> FetchPageExtrasAsync (ImapFolder remote, IList<UniqueId> page,
			OfflineImapFolder folder, OfflineImapState? next, CancellationToken cancellationToken, bool cachedPage = false, bool followViewport = false)
		{
			var policy = GetSummaryPolicy (folder.Key);
			var headers = policy.Headers;

			if (!policy.Previews && headers.Count == 0)
				return null;

			var rows = ReadPageRows (folder.Key, page, next);
			bool verify = cachedPage;

			var groups = page.Where (uid => !cachedPage || rows.ContainsKey (uid.Id)).GroupBy (uid => {
				rows.TryGetValue (uid.Id, out var row);

				var preview = policy.Previews && ((row?.Fields ?? 0) & MessageSummaryItems.PreviewText) == 0;
				var missing = headers.Where (name => row?.HeaderValues?.ContainsKey (name) != true);

				return (Preview: preview, Names: string.Join (" ", missing));
			});

			Func<bool>? stillVisible = followViewport ? () => IsCurrentPage (page) : null;
			var extra = new Dictionary<uint, PageExtra> ();

			foreach (var group in groups) {
				if (stillVisible?.Invoke () == false)
					break;

				if (!group.Key.Preview && group.Key.Names.Length == 0)
					continue;

				if (verify) {
					if (!remote.IsOpen)
						await remote.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

					verify = false;
				}

				if (remote.UidValidity != folder.UidValidity || (folder.ServerId != null && remote.Id != folder.ServerId))
					throw new FolderIdentityException ();

				var names = group.Key.Names.Split (new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
				var items = MessageSummaryItems.UniqueId | (group.Key.Preview ? MessageSummaryItems.PreviewText : 0);
				var request = names.Length > 0 ? new FetchRequest (items, names) : new FetchRequest (items);

				request.ContinuePreviewFetch = stillVisible;

				var uids = new UniqueIdSet (group, SortOrder.Ascending);
				var complete = new Dictionary<uint, (BodyPartText Body, byte[] Bytes)> ();

				if (group.Key.Preview && contentIndexer != null) {
					request.CompletePreview = (uid, body, bytes) => {
						if (complete.Count < WorkerFetchBatchSize && uids.Contains (uid))
							complete[uid.Id] = (body, bytes);
					};
				}

				foreach (var summary in await remote.FetchAsync (uids, request, cancellationToken).ConfigureAwait (false)) {
					if (!uids.Contains (summary.UniqueId))
						continue;

					var item = new PageExtra (summary, names);

					if (complete.TryGetValue (summary.UniqueId.Id, out var part))
						item.CompletePreview = part;

					extra[summary.UniqueId.Id] = item;
				}
			}

			return extra;
		}

		void MergeExtra (OfflineImapMessage message, PageExtra item)
		{
			MergeSummary (message, item.Summary);

			if (item.CompletePreview is { } part)
				contentIndexer!.QueuePreview (message.Key, part.Body, part.Bytes);

			if (item.Summary.Headers != null && (item.Summary.Fields & MessageSummaryItems.Headers) != 0) {
				message.HeaderValues ??= new Dictionary<string, List<string>> ();

				foreach (var name in item.Headers)
					message.HeaderValues[name] = item.Summary.Headers.Where (header => header.Field.Equals (name, StringComparison.OrdinalIgnoreCase)).Select (header => header.Value).ToList ();
			}
		}

		/// <summary>Fetch missing policy-selected previews and headers for already cached server memberships.</summary>
		/// <remarks>Does not fetch the base summaries again. Read the cached page after completion to observe the updates.</remarks>
		/// <param name="client">The authenticated client for this account.</param>
		/// <param name="folderKey">The local folder key.</param>
		/// <param name="uids">UIDs from the same nonzero mailbox generation.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>A task representing the cache update.</returns>
		/// <exception cref="ArgumentNullException">
		/// The client or UID list is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The folder key or UID list is invalid.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder identity changed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// Communication or cache I/O failed.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server rejected the request.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The cache could not be read or updated.
		/// </exception>
		public Task RefreshCachedPageExtrasAsync (ImapClient client, Guid folderKey, IList<UniqueId> uids, CancellationToken cancellationToken = default)
		{
			if (client == null)
				throw new ArgumentNullException (nameof (client));

			RequiredKey (folderKey);

			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			var page = uids.ToArray ();

			if (page.Length == 0 || page.Any (uid => !uid.IsValid || uid.Validity == 0 || uid.Validity != page[0].Validity))
				throw new ArgumentException ("Expected UIDs from one known mailbox generation.", nameof (uids));

			return RefreshCachedPageAsync (client, folderKey, page, cancellationToken, false);
		}

		async Task RefreshCachedPageAsync (ImapClient client, Guid folderKey, UniqueId[] page, CancellationToken cancellationToken, bool followViewport = true)
		{
			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				ThrowIfDisposed ();
				CheckImapClient (client);

				var folder = GetServerFolders ().FirstOrDefault (f => f.Key == folderKey);

				if (folder == null || folder.UidValidity != page[0].Validity || (folder.Attributes & Unselectable) != 0) {
					if (followViewport)
						return;

					throw new FolderIdentityException ();
				}

				var remote = ResolveFolder (client, folder);
				var extra = await FetchPageExtrasAsync (remote, page, folder, null, cancellationToken, true, followViewport).ConfigureAwait (false);

				if (extra == null || extra.Count == 0)
					return;

				if (remote.UidValidity != folder.UidValidity)
					throw new FolderIdentityException ();

				lock (loadLock) {
					cancellationToken.ThrowIfCancellationRequested ();

					var next = pageStore == null ? CloneState () : null;
					var rows = ReadPageRows (folderKey, extra.Keys.Select (id => new UniqueId (id)).ToArray (), next);

					foreach (var row in rows)
						MergeExtra (row.Value, extra[row.Key]);

					if (pageStore != null) {
						pageStore.SavePage (folder, rows.Values, cancellationToken);
						UpdateDeferredPageEdits (rows);
					} else {
						Commit (next!);
						return;
					}
				}

				PublishChange (new[] { folderKey });
			} finally {
				gate.Release ();
			}
		}

		List<OfflineImapMessageSummary> MergePage (OfflineImapFolder folder, IList<UniqueId> page, IList<IMessageSummary> summaries,
			Dictionary<uint, OfflineImapMessage> cached, List<OfflineImapMessage>? messages, Dictionary<uint, PageExtra>? extra = null,
			Dictionary<int, uint>? byIndex = null)
		{
			var requested = new HashSet<uint> (page.Select (uid => uid.Id));
			var received = new Dictionary<uint, OfflineImapMessageSummary> ();

			foreach (var summary in summaries) {
				uint uid = summary.UniqueId.Id;

				if (!requested.Contains (uid))
					continue;

				if (!cached.TryGetValue (uid, out var message)) {
					message = new OfflineImapMessage { Key = Guid.NewGuid (), FolderKey = folder.Key, Uid = uid };
					messages?.Add (message);
					cached.Add (uid, message);
				}

				MergeSummary (message, summary);

				if (byIndex != null && byIndex.TryGetValue (summary.Index + 1, out var newer) && newer > uid)
					message.NextMessageUid = newer;

				if (extra != null && extra.TryGetValue (uid, out var item))
					MergeExtra (message, item);

				received[uid] = new OfflineImapMessageSummary (message, folder.UidValidity, summary.Index);
			}

			return page.Where (uid => received.ContainsKey (uid.Id)).Select (uid => received[uid.Id]).ToList ();
		}

		IList<OfflineImapFolder> GetServerFolders ()
		{
			lock (loadLock) {
				if (pageStore != null)
					return pageStore.GetFolders ();

				return state.Folders;
			}
		}

		void UpdateDeferredPageEdits (Dictionary<uint, OfflineImapMessage> cached)
		{
			if (deferredJournal.Count == 0)
				return;

			if (journalView != null) {
				// A refreshed source can change a UID-less copy or move result as
				// well as its own row. Project the journal from the saved baseline.
				OpenJournal (pageStore!, deferredJournal, recover: false);
				return;
			}

			var updated = new Dictionary<Guid, OfflineImapMessage> ();

			foreach (var message in cached.Values) {
				if (deferredEdits.ContainsKey (message.Key))
					updated.Add (message.Key, message);
			}

			if (updated.Count == 0)
				return;

			// The server baseline has already been saved. Reapply local intent in journal
			// order without changing the original preconditions used by replay.
			foreach (var op in deferredJournal) {
				if (updated.TryGetValue (op.MessageKey, out var message))
					ProjectFlags (message, op);
			}

			foreach (var message in updated.Values)
				deferredEdits[message.Key] = message;
		}

		static FolderAttributes GetDiscoveredAttributes (ImapClient client, ImapFolder remote, HashSet<string> subscriptions)
		{
			if (client.Capabilities.Contains (ImapCapability.ListExtended))
				return remote.Attributes;

			var attributes = remote.Attributes & ~FolderAttributes.Subscribed;

			return subscriptions.Contains (remote.EncodedName) ? attributes | FolderAttributes.Subscribed : attributes;
		}

		bool TryRefreshFolderList (ImapClient client, IList<ImapFolder> remotes, HashSet<string> subscriptions, CancellationToken cancellationToken)
		{
			var folders = GetServerFolders ();

			if (folders.Count != remotes.Count)
				return false;

			var byName = folders.ToLookup (item => item.EncodedName, StringComparer.Ordinal);
			var ids = new HashSet<string> (StringComparer.Ordinal);
			var changed = new List<OfflineImapFolder> ();

			foreach (var remote in remotes) {
				var folder = byName[remote.EncodedName].FirstOrDefault ();

				if (folder == null || folder.FullName != remote.FullName || folder.Utf8MailboxNames != client.Utf8MailboxNames ||
					folder.ServerId != remote.Id || folder.Attributes != GetDiscoveredAttributes (client, remote, subscriptions) ||
					(remote.Id != null && !ids.Add (remote.Id)) ||
					((remote.Attributes & Unselectable) != 0 && (folder.UidValidity != 0 || folder.HighestModSeq != 0)))
					return false;

				if (folder.DirectorySeparator != remote.DirectorySeparator) {
					folder.DirectorySeparator = remote.DirectorySeparator;
					changed.Add (folder);
				}
			}

			if (changed.Count > 0) {
				lock (loadLock)
					pageStore!.SaveFolders (changed, cancellationToken);
			}

			return true;
		}

		static void CheckImapClient (ImapClient client)
		{
			if (client == null)
				throw new ArgumentNullException (nameof (client));

			if (!client.IsConnected)
				throw new ServiceNotConnectedException ("Connect the IMAP client before synchronizing.");

			if (!client.IsAuthenticated)
				throw new ServiceNotAuthenticatedException ("Authenticate the IMAP client before synchronizing.");
		}

		static ImapFolder ResolveFolder (ImapClient client, OfflineImapFolder cached)
		{
			if (cached.EncodedName != null && cached.Utf8MailboxNames == client.Utf8MailboxNames &&
				client.TryGetCachedFolder (cached.EncodedName, out var remote) && remote.EncodedName == cached.EncodedName)
				return remote;

			throw new FolderIdentityException ();
		}

		static async Task<IList<ImapFolder>> DiscoverAsync (ImapClient client, HashSet<string> subscriptions, CancellationToken cancellationToken)
		{
			var folders = new Dictionary<string, ImapFolder> (StringComparer.Ordinal);
			bool objectId = client.Capabilities.Contains (ImapCapability.ObjectID);
			var status = objectId && client.Capabilities.Contains (ImapCapability.ListStatus) ? StatusItems.MailboxId : StatusItems.None;
			var namespaces = client.PersonalNamespaces.Concat (client.SharedNamespaces).Concat (client.OtherNamespaces);

			// INBOX need not be under a personal namespace prefix.
			var inbox = (ImapFolder) client.Inbox;
			folders.Add (inbox.EncodedName, inbox);

			foreach (var ns in namespaces) {
				var list = await client.GetFoldersAsync (ns, status, false, cancellationToken).ConfigureAwait (false);

				foreach (ImapFolder folder in list)
					folders[folder.EncodedName] = folder;

				if (!client.Capabilities.Contains (ImapCapability.ListExtended)) {
					var subscribed = await client.GetFoldersAsync (ns, StatusItems.None, true, cancellationToken).ConfigureAwait (false);

					foreach (ImapFolder folder in subscribed)
						subscriptions.Add (folder.EncodedName);
				}
			}

			if (objectId) {
				foreach (var folder in folders.Values) {
					if ((folder.Attributes & Unselectable) == 0 && !folder.IsOpen && (status == StatusItems.None || folder.Id == null))
						await folder.StatusAsync (StatusItems.MailboxId, cancellationToken).ConfigureAwait (false);
				}
			}

			return folders.Values.ToList ();
		}

		static void MergeSummary (OfflineImapMessage message, IMessageSummary summary)
		{
			MergeFlags (message, summary);

			message.Fields |= summary.Fields & (DefaultSummaryItems | MessageSummaryItems.PreviewText);

			if ((summary.Fields & MessageSummaryItems.PreviewText) != 0)
				message.PreviewText = summary.PreviewText;

			if ((summary.Fields & MessageSummaryItems.Envelope) != 0) {
				message.Envelope = summary.Envelope?.ToString ();
				message.MessageId = summary.Envelope?.MessageId;
				message.RawInReplyTo = summary.Envelope?.RawInReplyTo;
			}

			if ((summary.Fields & MessageSummaryItems.BodyStructure) != 0)
				message.BodyStructure = summary.Body?.ToString ();

			// ':' cannot occur in an RFC 8474 objectid, even if the server gains OBJECTID later.
			if ((summary.Fields & MessageSummaryItems.EmailId) != 0) {
				message.EmailId = summary.EmailId;
			} else if (summary.GMailMessageId is ulong messageId) {
				message.EmailId = "gmail:" + messageId.ToString (CultureInfo.InvariantCulture);
				message.Fields |= MessageSummaryItems.EmailId;
			}

			if ((summary.Fields & MessageSummaryItems.ThreadId) != 0) {
				message.ThreadId = summary.ThreadId;
			} else if (summary.GMailThreadId is ulong threadId) {
				message.ThreadId = "gmail:" + threadId.ToString (CultureInfo.InvariantCulture);
				message.Fields |= MessageSummaryItems.ThreadId;
			}

			if ((summary.Fields & MessageSummaryItems.References) != 0)
				message.References = summary.References?.ToList ();

			if ((summary.Fields & MessageSummaryItems.InternalDate) != 0)
				message.InternalDate = summary.InternalDate;

			if ((summary.Fields & MessageSummaryItems.Size) != 0)
				message.Size = summary.Size;
		}

		static void MergeFlags (OfflineImapMessage message, IMessageSummary summary)
		{
			if (summary.Flags.HasValue) {
				message.Fields |= MessageSummaryItems.Flags;
				message.KnownFlags = MessageFlags.None;
				message.AbsentKeywords = null;
				message.Flags = summary.Flags.Value;
				message.Keywords = summary.Keywords.ToList ();
			}

			if (summary.ModSeq.HasValue) {
				message.Fields |= MessageSummaryItems.ModSeq;
				message.ModSeq = summary.ModSeq;
			}
		}

		void RebindMessages (IList<OfflineImapMessage> previous, ICollection<OfflineImapMessage> current, Func<OfflineImapMessage, string?> identity, HashSet<Guid> bound, bool weak)
		{
			var old = previous.Where (offlineMessage => !string.IsNullOrEmpty (identity (offlineMessage))).ToLookup (identity);
			var groups = current.Where (offlineMessage => !string.IsNullOrEmpty (identity (offlineMessage))).GroupBy (identity);

			foreach (var group in groups) {
				var candidates = old[group.Key];

				if (candidates.Count () != 1 || group.Count () != 1)
					continue;

				var source = candidates.First ();
				var target = group.First ();

				if (bound.Contains (source.Key) || bound.Contains (target.Key))
					continue;

				if (weak && source.EmailId != null && target.EmailId != null && source.EmailId != target.EmailId)
					continue;

				// A Message-ID is not proof of byte identity. Do not bind a new
				// server object to an already cached MIME blob on this evidence alone.
				if (weak && File.Exists (ContentPath (source.Key)))
					continue;

				target.Key = source.Key;
				bound.Add (source.Key);
			}
		}

		static void RemoveVanished (Dictionary<uint, OfflineImapMessage> messages, IList<UniqueId> vanished)
		{
			// A VANISHED (EARLIER) range can cover the entire 32-bit UID space.
			foreach (var uid in messages.Keys.Where (id => vanished.Contains (new UniqueId (id))).ToList ())
				messages.Remove (uid);
		}

		static void RecordSummary (Dictionary<uint, OfflineImapMessage> messages, HashSet<uint> reported, IMessageSummary summary)
		{
			// Preserve the old immutable identity until SELECT confirms UIDVALIDITY.
			if (messages.TryGetValue (summary.UniqueId.Id, out var message))
				MergeFlags (message, summary);
			else if (summary.UniqueId.IsValid)
				reported.Add (summary.UniqueId.Id);
		}

		sealed class FolderIdentityException : InvalidOperationException
		{
			public FolderIdentityException () : base ("The mailbox identity could not be verified. Refresh the account again.")
			{
			}
		}

		sealed class FolderRefreshWork
		{
			public (uint Validity, string? ServerId, ulong Base, ulong Target, int Count, uint? UidNext) Generation;
			public Dictionary<uint, OfflineImapMessage>? Interrupted;
			public Guid? SavedDelta;
			public uint Validity;

			public FolderRefreshWork ()
			{
			}
		}

		void DiscardSavedDelta (FolderRefreshWork work)
		{
			lock (loadLock) {
				if (work.SavedDelta is Guid id && !disposed)
					((OfflineImapDatabase) database).DropSuspendedDelta (id);

				work.SavedDelta = null;
			}
		}

		async Task<ICollection<OfflineImapMessage>?> RefreshFolderAsync (ImapFolder remote, OfflineImapFolder folder,
			IList<OfflineImapMessage> previous, bool knownFolder, CancellationToken cancellationToken,
			FolderRefreshWork? work = null, Task? selectionChanged = null)
		{
			bool qresync = folder.UidValidity != 0 && folder.HighestModSeq != 0 && remote.Supports (FolderFeature.QuickResync);
			var messages = previous.ToDictionary (offlineMessage => offlineMessage.Uid);
			var vanished = new List<IList<UniqueId>> ();
			var reported = new HashSet<uint> ();

			EventHandler<MessagesVanishedEventArgs> onVanished = (sender, args) => vanished.Add (args.UniqueIds);
			EventHandler<MessageSummaryFetchedEventArgs> onSummary = (sender, args) => RecordSummary (messages, reported, args.Message);

			remote.MessagesVanished += onVanished;
			remote.MessageSummaryFetched += onSummary;

			try {
				if (qresync) {
					// Omit the optional known-UID set: it can exceed the server's command-line limit.
					await remote.OpenAsync (FolderAccess.ReadOnly, folder.UidValidity, folder.HighestModSeq,
						Array.Empty<UniqueId> (), cancellationToken).ConfigureAwait (false);
				} else {
					await remote.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);
				}

				uint validity = remote.UidValidity;

				if (validity == 0 || (folder.ServerId != null && (remote.Id != null || knownFolder) && remote.Id != folder.ServerId) ||
					(knownFolder && folder.ServerId == null && folder.UidValidity != 0 && folder.UidValidity != validity))
					throw new FolderIdentityException ();

				bool reset = validity != folder.UidValidity;
				bool modseq = remote.Supports (FolderFeature.ModSequences);
				ulong checkpoint = modseq ? remote.HighestModSeq : 0;
				var uidNext = remote.UidNext;
				bool incremental = !reset && folder.HighestModSeq != 0 && checkpoint >= folder.HighestModSeq &&
					(checkpoint != folder.HighestModSeq || folder.MatchesUidNext (uidNext));
				var modSeqItem = modseq ? MessageSummaryItems.ModSeq : MessageSummaryItems.None;

				if (reset) {
					messages.Clear ();
					vanished.Clear ();
				}

				// After a switch, reuse downloaded summaries only in the same generation.
				// Reconcile live UIDs and flags again: both can change while deselected.
				bool resuming = work?.Interrupted != null && work.Validity == validity;

				if (resuming) {
					foreach (var pair in work!.Interrupted!) {
						if (messages.TryGetValue (pair.Key, out var existing)) {
							if (existing.Envelope != null)
								continue;

							pair.Value.Key = existing.Key;
						}

						messages[pair.Key] = pair.Value;
					}
				}

				foreach (var set in vanished) {
					RemoveVanished (messages, set);
					reported.RemoveWhere (uid => set.Contains (new UniqueId (uid)));
				}

				vanished.Clear ();

				if (!modseq) {
					foreach (var message in messages.Values) {
						message.ModSeq = null;
						message.Fields &= ~MessageSummaryItems.ModSeq;
					}
				}

				// CONDSTORE does not report expunges. With QRESYNC a SEARCH is only
				// necessary when the post-VANISHED membership doesn't account for EXISTS.
				bool quick = qresync && incremental && !resuming;

				if (quick && messages.Count + (long) reported.Count < remote.Count && previous.Count > 0 && remote.UidNext.HasValue) {
					uint high = previous.Max (offlineMessage => offlineMessage.Uid);
					uint next = remote.UidNext.Value.Id;

					if (high < next - 1) {
						var range = new UniqueIdRange (validity, high + 1, next - 1);
						var arrivals = await remote.SearchAsync (new UidSearchQuery (range), cancellationToken).ConfigureAwait (false);

						reported.UnionWith (arrivals.Select (uid => uid.Id));
					}
				}

				List<UniqueId> fetch;

				if (!quick || (long) messages.Count + reported.Count != remote.Count) {
					var uids = await remote.SearchAsync (SearchQuery.All, cancellationToken).ConfigureAwait (false);
					var live = new HashSet<uint> (uids.Select (uid => uid.Id));

					foreach (var uid in messages.Keys.Where (id => !live.Contains (id)).ToList ())
						messages.Remove (uid);

					fetch = uids.Where (uid => !messages.TryGetValue (uid.Id, out var offlineMessage) || offlineMessage.Envelope == null).ToList ();
				} else {
					fetch = messages.Values.Where (offlineMessage => offlineMessage.Envelope == null).Select (offlineMessage => new UniqueId (offlineMessage.Uid)).ToList ();
					fetch.AddRange (reported.Select (id => new UniqueId (id)));
				}

				var known = quick ? new List<UniqueId> () : messages.Keys.Select (id => new UniqueId (id)).ToList ();
				var flags = new FetchRequest (FlagItems | modSeqItem) { ChangedSince = incremental && !resuming ? folder.HighestModSeq : null };
				int size = work != null ? WorkerFetchBatchSize : int.MaxValue;
				int i = 0, j = 0;

				while (i < known.Count || j < fetch.Count) {
					if (remote.UidValidity != validity)
						throw new FolderIdentityException ();

					if (work != null && (selectionChanged!.IsCompleted || GetContentSignal ().IsCompleted)) {
						work.Validity = validity;
						work.Interrupted = messages;
						return null;
					}

					if (i < known.Count) {
						int count = Math.Min (size, known.Count - i);
						var batch = count == known.Count ? known : known.GetRange (i, count);

						await remote.FetchAsync (batch, flags, cancellationToken).ConfigureAwait (false);

						i += count;
						continue;
					}

					int length = Math.Min (size, fetch.Count - j);
					var uids = length == fetch.Count ? fetch : fetch.GetRange (j, length);
					var requested = new HashSet<uint> (uids.Select (uid => uid.Id));
					var items = GetSummaryItems (folder.Key, remote.Engine.Capabilities) | modSeqItem;
					var summaries = await remote.FetchAsync (uids, new FetchRequest (items), cancellationToken).ConfigureAwait (false);

					j += length;

					foreach (var summary in summaries) {
						uint uid = summary.UniqueId.Id;

						if (uid == 0 || !requested.Contains (uid))
							continue;

						if (!messages.TryGetValue (uid, out var message))
							messages.Add (uid, message = new OfflineImapMessage { FolderKey = folder.Key, Key = Guid.NewGuid (), Uid = uid });

						MergeSummary (message, summary);
					}
				}

				if (remote.UidValidity != validity)
					throw new FolderIdentityException ();

				foreach (var set in vanished)
					RemoveVanished (messages, set);

				if (reset && previous.Count > 0) {
					var bound = new HashSet<Guid> ();

					RebindMessages (previous, messages.Values, offlineMessage => offlineMessage.EmailId, bound, false);
					RebindMessages (previous, messages.Values, offlineMessage => offlineMessage.MessageId, bound, true);
				}

				// Only advance to the SELECT checkpoint, never past unobserved changes
				// made while SEARCH/FETCH were in flight.
				folder.HighestModSeq = checkpoint;
				folder.SynchronizedCount = checkpoint != 0 && checkpoint == remote.HighestModSeq && uidNext == remote.UidNext && messages.Count == remote.Count &&
					messages.Values.All (message => message.Envelope != null) ? messages.Count : null;
				folder.SynchronizedUidNext = folder.SynchronizedCount.HasValue ? uidNext?.Id : null;
				folder.UidValidity = validity;
				folder.ServerId = remote.Id ?? folder.ServerId;

				return messages.Values;
			} finally {
				remote.MessageSummaryFetched -= onSummary;
				remote.MessagesVanished -= onVanished;
			}
		}

		static async Task EnableQuickResyncAsync (ImapClient client, CancellationToken cancellationToken)
		{
			if (client.Capabilities.Contains (ImapCapability.QuickResync) && !client.Inbox.Supports (FolderFeature.QuickResync)) {
				try {
					await client.EnableAsync (ImapFeatures.QuickResync, cancellationToken).ConfigureAwait (false);
				} catch (ImapCommandException) {
					// Some servers advertise QRESYNC but reject ENABLE. Use CONDSTORE instead.
				} catch (InvalidOperationException) when (client.IsAuthenticated) {
					// ENABLE is forbidden if the caller has already selected a mailbox.
				}
			}
		}

		static long? GetPageSortKey (OfflineImapMessage message, OrderByType type)
		{
			switch (type) {
			case OrderByType.Size:
				return message.Size;
			case OrderByType.Arrival:
				return message.InternalDate?.UtcDateTime.Ticks;
			default:
				if (message.Envelope == null || !Envelope.TryParse (message.Envelope, out var envelope))
					return null;

				return (envelope?.Date ?? message.InternalDate)?.UtcDateTime.Ticks;
			}
		}

		static async Task<IList<UniqueId>> GetFirstPageAsync (IMailFolder remote, Dictionary<uint, OfflineImapMessage> cached,
			IList<OrderBy> orderBy, int pageSize, CancellationToken cancellationToken)
		{
			if (remote.Supports (FolderFeature.Sorting)) {
				var sorted = await remote.SortAsync (SearchQuery.All, orderBy, cancellationToken).ConfigureAwait (false);

				return sorted.Take (pageSize).ToList ();
			}

			var fields = MessageSummaryItems.UniqueId;

			foreach (var order in orderBy) {
				switch (order.Type) {
				case OrderByType.Size: fields |= MessageSummaryItems.Size; break;
				case OrderByType.Arrival: fields |= MessageSummaryItems.InternalDate; break;
				case OrderByType.Date: fields |= MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate; break;
				default: throw new NotSupportedException ("Sorting by " + order.Type + " requires server-side SORT.");
				}
			}

			var live = await remote.SearchAsync (SearchQuery.All, cancellationToken).ConfigureAwait (false);
			var keys = new List<(uint Uid, long[] Values)> ();
			var missing = new List<UniqueId> ();

			foreach (var uid in live) {
				if (cached.TryGetValue (uid.Id, out var message)) {
					var values = new long[orderBy.Count];
					int i = 0;

					for (; i < values.Length; i++) {
						var key = GetPageSortKey (message, orderBy[i].Type);

						if (!key.HasValue)
							break;

						values[i] = key.Value;
					}

					if (i == values.Length) {
						keys.Add ((uid.Id, values));
						continue;
					}
				}

				missing.Add (uid);
			}

			if (missing.Count > 0) {
				var requested = new HashSet<uint> (missing.Select (uid => uid.Id));
				var summaries = await remote.FetchAsync (missing, new FetchRequest (fields), cancellationToken).ConfigureAwait (false);

				foreach (var summary in summaries) {
					if (!requested.Contains (summary.UniqueId.Id))
						continue;

					var values = new long[orderBy.Count];

					for (int i = 0; i < values.Length; i++) {
						var type = orderBy[i].Type;
						long? key = type == OrderByType.Size ? summary.Size :
							((type == OrderByType.Date ? summary.Envelope?.Date : null) ?? summary.InternalDate)?.UtcDateTime.Ticks;

						values[i] = key ?? throw new ImapProtocolException ("The server omitted a requested sort key.");
					}

					keys.Add ((summary.UniqueId.Id, values));
				}
			}

			keys.Sort ((x, y) => {
				for (int i = 0; i < orderBy.Count; i++) {
					int cmp = x.Values[i].CompareTo (y.Values[i]);

					if (cmp != 0)
						return orderBy[i].Order == SortOrder.Descending ? -cmp : cmp;
				}

				return x.Uid.CompareTo (y.Uid);
			});

			return keys.Take (pageSize).Select (row => new UniqueId (row.Uid)).ToList ();
		}

		/// <summary>
		/// Fetch and cache the first page of server message summaries in list order.
		/// </summary>
		/// <remarks>
		/// Use a known folder and an exclusively owned client. Display the returned page before
		/// calling <see cref="RefreshFolderAsync(ImapClient,Guid,CancellationToken)"/> to fill the rest. The page uses server membership:
		/// pending local appends and other journal edits are not part of this ordering.
		/// No folder checkpoint is advanced. Mailbox index order fetches the page directly.
		/// For other orderings without SORT, only sent date, arrival date, and
		/// size are supported. Missing keys are fetched together and ties are broken by UID.
		/// </remarks>
		/// <param name="client">The authenticated client for this account.</param>
		/// <param name="folderKey">The cached folder key.</param>
		/// <param name="orderBy">The sort criteria, in order of precedence.</param>
		/// <param name="pageSize">The maximum number of summaries to return.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The first page in the requested order, excluding messages that vanished during fetch.</returns>
		/// <exception cref="ArgumentNullException">
		/// <para><paramref name="client"/> is <see langword="null"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="orderBy"/> is <see langword="null"/>.</para>
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="pageSize"/> is less than one.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <para><paramref name="orderBy"/> is empty.</para>
		/// <para>-or-</para>
		/// <para>A sort criterion is null or invalid.</para>
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The requested order is not supported for first-page refresh.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder has not been synchronized.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The mailbox is not selectable.</para>
		/// <para>-or-</para>
		/// <para>The mailbox identity or UIDVALIDITY could not be verified.</para>
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// A command failed.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default store could not save the summaries.
		/// </exception>
		public Task<IList<OfflineImapMessageSummary>> RefreshFirstPageAsync (ImapClient client, Guid folderKey,
			IList<OrderBy> orderBy, int pageSize, CancellationToken cancellationToken = default)
		{
			return RefreshPageAsync (client, folderKey, orderBy, pageSize, null, cancellationToken);
		}

		/// <summary>
		/// Fetch and cache the next page in mailbox index order.
		/// </summary>
		/// <remarks>
		/// The boundary is exclusive and remains usable if the message was expunged.
		/// </remarks>
		/// <param name="client">The authenticated client for this account.</param>
		/// <param name="folderKey">The cached folder key.</param>
		/// <param name="anchor">The last displayed UID, including the mailbox UIDVALIDITY.</param>
		/// <param name="pageSize">The maximum number of summaries to return.</param>
		/// <param name="order">Ascending or descending mailbox index order.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The summaries following the anchor, in the requested order.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <paramref name="anchor"/> is invalid or does not specify a UIDVALIDITY.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="pageSize"/> is less than one or <paramref name="order"/> is invalid.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder is not cached.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The mailbox is not selectable, its identity could not be verified, or its UIDVALIDITY does not match the boundary.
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
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default store could not read or save the page.
		/// </exception>
		public Task<IList<OfflineImapMessageSummary>> RefreshNextPageAsync (ImapClient client, Guid folderKey,
			UniqueId anchor, int pageSize, SortOrder order, CancellationToken cancellationToken = default)
		{
			return RefreshAdjacentPageAsync (client, folderKey, anchor, pageSize, order, false, cancellationToken);
		}

		/// <summary>
		/// Fetch and cache the next page in mailbox index order.
		/// </summary>
		/// <remarks>If the anchor is still at the hinted server index, a single range fetch can verify
		/// the boundary and retrieve its neighbors. A stale hint does not change which UIDs are returned.</remarks>
		/// <param name="client">The authenticated IMAP client.</param>
		/// <param name="folderKey">The cached folder key.</param>
		/// <param name="anchor">The exclusive UID boundary, including its UIDVALIDITY.</param>
		/// <param name="pageSize">Maximum number of adjacent rows to return.</param>
		/// <param name="order">Ascending or descending mailbox order.</param>
		/// <param name="anchorIndex">The last observed zero-based server index of the anchor (not its index in a cached or sorted list).</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The summaries following the anchor, in the requested order.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="anchorIndex"/> is negative, <paramref name="pageSize"/> is less than one, or <paramref name="order"/> is invalid.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <paramref name="anchor"/> is invalid or does not specify a UIDVALIDITY.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder is not cached.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The mailbox is not selectable, its identity could not be verified, or its UIDVALIDITY does not match the boundary.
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
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default store could not read or save the page.
		/// </exception>
		public Task<IList<OfflineImapMessageSummary>> RefreshNextPageAsync (ImapClient client, Guid folderKey,
			UniqueId anchor, int pageSize, SortOrder order, int anchorIndex, CancellationToken cancellationToken)
		{
			if (anchorIndex < 0)
				throw new ArgumentOutOfRangeException (nameof (anchorIndex));

			return RefreshAdjacentPageAsync (client, folderKey, anchor, pageSize, order, false, cancellationToken, anchorIndex);
		}

		/// <summary>
		/// Fetch and cache the previous page in mailbox index order.
		/// </summary>
		/// <remarks>
		/// The boundary is exclusive and remains usable if the message was expunged.
		/// </remarks>
		/// <param name="client">The authenticated client for this account.</param>
		/// <param name="folderKey">The cached folder key.</param>
		/// <param name="anchor">The first displayed UID, including the mailbox UIDVALIDITY.</param>
		/// <param name="pageSize">The maximum number of summaries to return.</param>
		/// <param name="order">Ascending or descending mailbox index order.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The summaries preceding the anchor, in the requested order.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <paramref name="anchor"/> is invalid or does not specify a UIDVALIDITY.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="pageSize"/> is less than one or <paramref name="order"/> is invalid.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder is not cached.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The mailbox is not selectable, its identity could not be verified, or its UIDVALIDITY does not match the boundary.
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
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default store could not read or save the page.
		/// </exception>
		public Task<IList<OfflineImapMessageSummary>> RefreshPreviousPageAsync (ImapClient client, Guid folderKey,
			UniqueId anchor, int pageSize, SortOrder order, CancellationToken cancellationToken = default)
		{
			return RefreshAdjacentPageAsync (client, folderKey, anchor, pageSize, order, true, cancellationToken);
		}

		Task<IList<OfflineImapMessageSummary>> RefreshAdjacentPageAsync (ImapClient client, Guid folderKey,
			UniqueId anchor, int pageSize, SortOrder order, bool previous, CancellationToken cancellationToken, int? anchorIndex = null)
		{
			if (!anchor.IsValid || anchor.Validity == 0)
				throw new ArgumentException ("A UID with known validity is required.", nameof (anchor));

			if (order != SortOrder.Ascending && order != SortOrder.Descending)
				throw new ArgumentOutOfRangeException (nameof (order));

			return RefreshPageAsync (client, folderKey, new[] { order == SortOrder.Ascending ? OrderBy.Index : OrderBy.ReverseIndex },
				pageSize, anchor, cancellationToken, previous: previous, anchorIndex: anchorIndex);
		}

		/// <summary>
		/// Fetch and cache summaries for a page of search result UIDs.
		/// </summary>
		/// <remarks>
		/// Consecutive search results are not necessarily adjacent in the mailbox.
		/// Fetching this page does not mark them as adjacent in the cache.
		/// </remarks>
		/// <param name="client">The authenticated IMAP client.</param>
		/// <param name="folderKey">The cached mailbox key.</param>
		/// <param name="uids">A nonempty page of distinct UIDs from the same known UIDVALIDITY.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The summaries in the requested order, excluding messages that have vanished.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> or <paramref name="uids"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <paramref name="uids"/> is empty, contains invalid or duplicate UIDs, or does not specify a common nonzero UIDVALIDITY.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder is not cached.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The mailbox is not selectable, its identity could not be verified, or its UIDVALIDITY does not match the requested UIDs.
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
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default store could not read or save the page.
		/// </exception>
		public Task<IList<OfflineImapMessageSummary>> RefreshUidPageAsync (ImapClient client, Guid folderKey,
			IList<UniqueId> uids, CancellationToken cancellationToken = default)
		{
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			var page = uids.ToArray ();

			if (page.Length == 0 || page[0].Validity == 0 || page.Any (uid => !uid.IsValid || uid.Validity != page[0].Validity) || page.Distinct ().Count () != page.Length)
				throw new ArgumentException ("Expected distinct UIDs with a common known validity.", nameof (uids));

			return RefreshPageAsync (client, folderKey, new[] { OrderBy.ReverseIndex }, page.Length, null, cancellationToken, page);
		}

		/// <summary>
		/// Read the next contiguous page of cached summaries.
		/// </summary>
		/// <remarks>
		/// A short page may indicate a gap in the cache rather than the end of the mailbox.
		/// </remarks>
		/// <param name="folderKey">The cached mailbox key.</param>
		/// <param name="anchor">The membership key of the last displayed message.</param>
		/// <param name="count">The maximum number of summaries to return.</param>
		/// <param name="order">Ascending or descending mailbox index order.</param>
		/// <returns>The summaries following the anchor, in the requested order, or an empty list if the anchor or adjacent row is unknown.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="count"/> is negative or equal to <see cref="int.MaxValue"/>, or <paramref name="order"/> is invalid.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder is not cached.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default store could not read the page.
		/// </exception>
		public IList<OfflineImapMessageSummary> GetNextPage (Guid folderKey, Guid anchor, int count, SortOrder order)
		{
			return GetAdjacentPage (folderKey, anchor, count, order, false);
		}

		/// <summary>
		/// Read the previous contiguous page of cached summaries.
		/// </summary>
		/// <remarks>
		/// A short page may indicate a gap in the cache rather than the beginning of the mailbox.
		/// </remarks>
		/// <param name="folderKey">The cached mailbox key.</param>
		/// <param name="anchor">The membership key of the first displayed message.</param>
		/// <param name="count">The maximum number of summaries to return.</param>
		/// <param name="order">Ascending or descending mailbox index order.</param>
		/// <returns>The summaries preceding the anchor, in the requested order, or an empty list if the anchor or adjacent row is unknown.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="count"/> is negative or equal to <see cref="int.MaxValue"/>, or <paramref name="order"/> is invalid.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder is not cached.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default store could not read the page.
		/// </exception>
		public IList<OfflineImapMessageSummary> GetPreviousPage (Guid folderKey, Guid anchor, int count, SortOrder order)
		{
			return GetAdjacentPage (folderKey, anchor, count, order, true);
		}

		IList<OfflineImapMessageSummary> GetAdjacentPage (Guid folderKey, Guid anchor, int count, SortOrder order, bool previous)
		{
			if (count < 0 || count == int.MaxValue)
				throw new ArgumentOutOfRangeException (nameof (count));

			if (order != SortOrder.Ascending && order != SortOrder.Descending)
				throw new ArgumentOutOfRangeException (nameof (order));

			bool older = (order == SortOrder.Descending) != previous;
			var page = GetSummaries (folderKey, 0, count + 1, older ? SortOrder.Descending : SortOrder.Ascending, anchor);
			var result = new List<OfflineImapMessageSummary> ();

			if (page.Count == 0 || page[0].Key != anchor)
				return result;

			for (int i = 1; i < page.Count; i++) {
				var lower = older ? page[i] : page[i - 1];
				var higher = older ? page[i - 1] : page[i];
				uint newer = higher.UniqueId.Id;

				if (!lower.UniqueId.IsValid || newer <= lower.UniqueId.Id ||
					(lower.NextMessageUid != newer && newer - 1 != lower.UniqueId.Id))
					break;

				result.Add (page[i]);
			}

			if (previous)
				result.Reverse ();

			return result;
		}

		static async Task<(int Index, bool Found)> FindPageBoundaryAsync (ImapFolder remote, UniqueId anchor, CancellationToken cancellationToken)
		{
			var request = new FetchRequest (MessageSummaryItems.UniqueId);
			var found = await remote.FetchAsync (new[] { anchor }, request, cancellationToken).ConfigureAwait (false);

			foreach (var item in found) {
				if (item.UniqueId.Id == anchor.Id)
					return (item.Index, true);
			}

			// The anchor was expunged. Find its insertion point without enumerating all UIDs.
			int low = 0, high = remote.Count;

			while (low < high) {
				int mid = low + (high - low) / 2;
				var rows = await remote.FetchAsync (mid, mid, request, cancellationToken).ConfigureAwait (false);
				var row = rows.FirstOrDefault (s => s.Index == mid && s.UniqueId.IsValid);

				if (row == null || row.UniqueId.Id >= anchor.Id)
					high = mid;
				else
					low = mid + 1;
			}

			return (low, false);
		}

		static OrderBy[] CopySortOrder (IList<OrderBy> orderBy)
		{
			if (orderBy == null)
				throw new ArgumentNullException (nameof (orderBy));

			var copy = orderBy.ToArray ();

			if (copy.Length == 0)
				throw new ArgumentException ("No sort order provided.", nameof (orderBy));

			foreach (var order in copy) {
				if (order == null || (order.Order != SortOrder.Ascending && order.Order != SortOrder.Descending) ||
					(order.Type == OrderByType.Annotation && !(order is OrderByAnnotation)))
					throw new ArgumentException ("Invalid sort criterion.", nameof (orderBy));

				if (order.Type == OrderByType.ModSeq || !Enum.IsDefined (typeof (OrderByType), order.Type))
					throw new NotSupportedException ("Unsupported IMAP sort criterion: " + order.Type);
			}

			return copy;
		}

		(Guid Folder, uint Validity, long Revision) verifiedGeneration;

		async Task<ImapFolder> OpenPageFolderAsync (ImapClient client, OfflineImapFolder folder, CancellationToken cancellationToken, bool reuseSelection = false)
		{
			verifiedGeneration = default;

			var remote = await SelectPageFolderAsync (client, folder, reuseSelection, cancellationToken).ConfigureAwait (false);
			verifiedGeneration = (folder.Key, remote.UidValidity, Revision);

			return remote;
		}

		static async Task<ImapFolder> SelectPageFolderAsync (ImapClient client, OfflineImapFolder folder, bool reuseSelection, CancellationToken cancellationToken)
		{
			if ((folder.Attributes & Unselectable) != 0)
				throw new InvalidOperationException ("The mailbox is not selectable.");

			var remote = ResolveFolder (client, folder);

			// UID snapshots do not depend on fresh SELECT-time counts or UIDNEXT.
			if (!reuseSelection || !remote.IsOpen)
				await remote.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

			if (remote.UidValidity == 0 || (folder.UidValidity != 0 && remote.UidValidity != folder.UidValidity) ||
				(folder.ServerId != null && remote.Id != folder.ServerId))
				throw new FolderIdentityException ();

			return remote;
		}

		static bool SameFlagState (OfflineImapMessage before, OfflineImapMessage after)
		{
			return before.Fields == after.Fields && before.Flags == after.Flags && before.KnownFlags == after.KnownFlags &&
				before.ModSeq == after.ModSeq && before.Keywords.SequenceEqual (after.Keywords) &&
				(before.AbsentKeywords ?? Enumerable.Empty<string> ()).SequenceEqual (after.AbsentKeywords ?? Enumerable.Empty<string> ());
		}

		async Task<IList<OfflineImapMessageSummary>> FetchCoreUidPageAsync (ImapClient client, Guid folderKey, UniqueId[] page,
			uint validity, bool reuseSelection, CancellationToken cancellationToken)
		{
			while (page.Length > 0) {
				Dictionary<uint, OfflineImapMessage> before;
				MessageSummaryItems fields;
				OfflineImapFolder folder;
				long revision;

				using (MeasureUidPage ("cache.read-gate-wait"))
					await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

				try {
					folder = GetQueryFolder (folderKey).Clone ();
					CheckImapClient (client);
					revision = SearchVersion (folderKey);
					before = ReadPageRows (folderKey, page, null);
					fields = GetSummaryItems (folderKey, client.Capabilities);
				} finally {
					gate.Release ();
				}

				ImapFolder remote;

				using (MeasureUidPage ("imap.select"))
					remote = await SelectPageFolderAsync (client, folder, reuseSelection, cancellationToken).ConfigureAwait (false);

				if (remote.UidValidity != validity)
					throw new FolderIdentityException ();

				if (remote.Supports (FolderFeature.ModSequences))
					fields |= MessageSummaryItems.ModSeq;

				IList<IMessageSummary> summaries;

				using (MeasureUidPage ("imap.fetch"))
					summaries = await remote.FetchAsync (page, new FetchRequest (fields), cancellationToken).ConfigureAwait (false);

				using (MeasureUidPage ("cache.write-gate-wait"))
					await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

				try {
					lock (loadLock) {
						folder = GetQueryFolder (folderKey).Clone ();

						if ((folder.Attributes & Unselectable) != 0 || !ReferenceEquals (remote, ResolveFolder (client, folder)) ||
							remote.UidValidity != validity || (folder.UidValidity != 0 && folder.UidValidity != validity) ||
							(folder.ServerId != null && folder.ServerId != remote.Id)) {
							throw new FolderIdentityException ();
						}

						var next = pageStore == null ? CloneState () : null;
						var cached = ReadPageRows (folderKey, page, next);

						if (SearchVersion (folderKey) != revision) {
							// Never recreate a membership removed or replaced while this request was on the wire.
							page = page.Where (uid => !before.TryGetValue (uid.Id, out var old) ||
								(cached.TryGetValue (uid.Id, out var row) && row.Key == old.Key)).ToArray ();

							// Retry if membership cannot be verified or flags changed during FETCH.
							if (page.Any (uid => !before.TryGetValue (uid.Id, out var old) ||
								!cached.TryGetValue (uid.Id, out var row) || !SameFlagState (old, row))) {
								continue;
							}
						}

						verifiedGeneration = (folderKey, validity, Revision);
						folder.UidValidity = validity;

						var result = MergePage (folder, page, summaries, cached, next?.Messages);

						if (result.Count > 0) {
							cancellationToken.ThrowIfCancellationRequested ();

							if (next == null) {
								using (MeasureUidPage ("sqlite.save-page"))
									pageStore!.SavePage (folder, cached.Values, cancellationToken);

								UpdateDeferredPageEdits (cached);
								PublishChange (new[] { folderKey });
							} else {
								next.Folders.Find (item => item.Key == folderKey)!.UidValidity = validity;
								Commit (next);
							}
						}

						return result;
					}
				} finally {
					gate.Release ();
				}
			}

			return Array.Empty<OfflineImapMessageSummary> ();
		}

		async Task<IList<OfflineImapMessageSummary>> RefreshPageAsync (ImapClient client, Guid folderKey,
			IList<OrderBy> orderBy, int pageSize, UniqueId? anchor, CancellationToken cancellationToken, UniqueId[]? requested = null,
			bool previous = false, uint expectedValidity = 0, int? anchorIndex = null)
		{
			// Note: We copy the sort order so that it's stable (and can't be modified while we're using it).
			orderBy = CopySortOrder (orderBy);

			if (pageSize < 1)
				throw new ArgumentOutOfRangeException (nameof (pageSize));

			if (requested != null && requested.Length > 0 && pageStore != null) {
				var policy = GetSummaryPolicy (folderKey);

				if (!policy.Previews && policy.Headers.Count == 0) {
					return await FetchCoreUidPageAsync (client, folderKey, requested, expectedValidity != 0 ? expectedValidity : requested[0].Validity,
						expectedValidity != 0, cancellationToken).ConfigureAwait (false);
				}
			}

			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				ThrowIfDisposed ();
				CheckImapClient (client);

				var next = requested?.Length == 0 || (pageStore != null && orderBy[0].Type == OrderByType.Index) ? null : CloneState ();
				var folder = (next?.Folders ?? GetServerFolders ()).FirstOrDefault (item => item.Key == folderKey) ?? throw new KeyNotFoundException ("Unknown mailbox.");

				folder = folder.Clone ();

				var remote = await OpenPageFolderAsync (client, folder, cancellationToken, reuseSelection: expectedValidity != 0).ConfigureAwait (false);

				if ((anchor.HasValue && anchor.Value.Validity != remote.UidValidity) ||
					(expectedValidity != 0 && remote.UidValidity != expectedValidity) ||
					(requested != null && requested.Length > 0 && requested[0].Validity != remote.UidValidity))
					throw new FolderIdentityException ();

				if (requested?.Length == 0)
					return Array.Empty<OfflineImapMessageSummary> ();

				folder.UidValidity = remote.UidValidity;

				var fields = GetSummaryItems (folder.Key, client.Capabilities) | (remote.Supports (FolderFeature.ModSequences) ? MessageSummaryItems.ModSeq : 0);
				Dictionary<uint, OfflineImapMessage>? cached = null;
				Dictionary<int, uint>? byIndex = null;
				IList<IMessageSummary> summaries;
				IList<UniqueId> page;

				if (requested != null) {
					page = requested;
					summaries = await remote.FetchAsync (page, new FetchRequest (fields), cancellationToken).ConfigureAwait (false);
				} else if (orderBy[0].Type == OrderByType.Index) {
					bool probe = anchorIndex.HasValue && anchorIndex.Value < remote.Count;
					bool reverse = orderBy[0].Order == SortOrder.Descending;
					bool older = reverse != previous;
					int start, end;
					bool found;

					while (true) {
						int index;

						(index, found) = probe ? (anchorIndex.GetValueOrDefault (), true) : anchor.HasValue ?
							await FindPageBoundaryAsync (remote, anchor.Value, cancellationToken).ConfigureAwait (false) : (older ? remote.Count : 0, false);

						int boundary = Math.Min (remote.Count, index + (!older && found ? 1 : 0));
						int count = Math.Min (older ? boundary : remote.Count - boundary, pageSize);

						start = older ? boundary - count : boundary;
						end = start + count;

						// Include the anchor even at a predicted end: an unverified hint cannot prove exhaustion.
						int first = found && !older ? start - 1 : start;
						int last = found && older ? end : end - 1;

						summaries = count == 0 && !probe ? Array.Empty<IMessageSummary> () :
							await remote.FetchAsync (first, last, new FetchRequest (fields), cancellationToken).ConfigureAwait (false);

						if (!probe || summaries.Any (s => s.Index == index && s.UniqueId.Id == anchor!.Value.Id))
							break;

						if (remote.UidValidity != folder.UidValidity)
							throw new FolderIdentityException ();

						probe = false;
					}

					var matches = summaries.Where (s => s.UniqueId.IsValid && (s.Fields & MessageSummaryItems.Envelope) != 0 &&
						((s.Index >= start && s.Index < end && (!anchor.HasValue || (older ? s.UniqueId.Id < anchor.Value.Id : s.UniqueId.Id > anchor.Value.Id))) ||
						(found && s.UniqueId.Id == anchor!.Value.Id))).Select (s => s.UniqueId).Distinct ();

					page = (reverse ? matches.OrderByDescending (uid => uid.Id) : matches.OrderBy (uid => uid.Id)).ToList ();
					byIndex = new Dictionary<int, uint> ();

					foreach (var item in summaries) {
						if (item.UniqueId.IsValid)
							byIndex[item.Index] = item.UniqueId.Id;
					}
				} else {
					cached = next!.Messages.Where (item => item.FolderKey == folderKey && item.Uid != 0).ToDictionary (item => item.Uid);
					page = await GetFirstPageAsync (remote, cached, orderBy, pageSize, cancellationToken).ConfigureAwait (false);
					summaries = page.Count == 0 ? Array.Empty<IMessageSummary> () :
						await remote.FetchAsync (page, new FetchRequest (fields), cancellationToken).ConfigureAwait (false);
				}

				if (remote.UidValidity != folder.UidValidity)
					throw new FolderIdentityException ();

				cancellationToken.ThrowIfCancellationRequested ();

				if (page.Count == 0)
					return Array.Empty<OfflineImapMessageSummary> ();

				var extra = await FetchPageExtrasAsync (remote, page, folder, next, cancellationToken).ConfigureAwait (false);

				if (remote.UidValidity != folder.UidValidity)
					throw new FolderIdentityException ();

				List<OfflineImapMessageSummary>? result = null;

				if (next == null) {
					// A concurrent full snapshot may have promoted the store during FETCH.
					lock (loadLock) {
						if (pageStore != null) {
							cached = pageStore.GetPageMessages (folderKey, page);
							result = MergePage (folder, page, summaries, cached, null, extra, byIndex);

							if (result.Count > 0) {
								pageStore.SavePage (folder, cached.Values, cancellationToken);
								UpdateDeferredPageEdits (cached);
							}
						}
					}

					if (result != null) {
						if (result.Count > 0)
							PublishChange (new[] { folderKey });

						if (anchor.HasValue)
							result.RemoveAll (row => row.UniqueId.Id == anchor.Value.Id);

						return result;
					}

					next = CloneState ();
				}

				cached ??= next.Messages.Where (item => item.FolderKey == folderKey && item.Uid != 0).ToDictionary (item => item.Uid);
				result = MergePage (folder, page, summaries, cached, next.Messages, extra, byIndex);

				if (result.Count > 0) {
					next.Folders.Find (item => item.Key == folderKey)!.UidValidity = folder.UidValidity;
					cancellationToken.ThrowIfCancellationRequested ();
					Commit (next);
				}

				if (anchor.HasValue)
					result.RemoveAll (row => row.UniqueId.Id == anchor.Value.Id);

				return result;
			} finally {
				gate.Release ();
			}

		}

		/// <summary>
		/// Refresh the server message summaries for one known folder.
		/// </summary>
		/// <remarks>
		/// Use a folder key from a previous account refresh. This method does not discover
		/// folders or refresh other mailboxes. If the mailbox is missing or its identity
		/// cannot be verified, refresh the account to reconcile the folder tree.
		/// The client must belong to this account and must not be used concurrently.
		/// </remarks>
		/// <param name="client">The connected, authenticated IMAP client.</param>
		/// <param name="folderKey">The local key of the mailbox to refresh.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>A task representing the asynchronous refresh.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder has not been synchronized with the server.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The cached folder is not selectable.</para>
		/// <para>-or-</para>
		/// <para>The mailbox identity could not be verified.</para>
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox was not found.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// A synchronization command failed.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public Task RefreshFolderAsync (ImapClient client, Guid folderKey, CancellationToken cancellationToken = default)
		{
			return RefreshOneFolderAsync (client, folderKey, true, cancellationToken);
		}

		bool ShouldYieldDelta (Task? selectionChanged)
		{
			return selectionChanged != null && (selectionChanged.IsCompleted || GetContentSignal ().IsCompleted);
		}

		async Task<bool> TryRefreshDeltaAsync (ImapFolder remote, OfflineImapFolder folder, CancellationToken cancellationToken, Task? selectionChanged, FolderRefreshWork? work)
		{
			ulong checkpoint = remote.HighestModSeq;
			var uidNext = remote.UidNext;
			var generation = (remote.UidValidity, remote.Id, folder.HighestModSeq, checkpoint, remote.Count, uidNext?.Id);
			var live = await remote.SearchAsync (SearchQuery.All, cancellationToken).ConfigureAwait (false);

			// SEARCH need not return UIDs in order. Never expand a large unordered result here.
			if (ShouldYieldDelta (selectionChanged) || (live.Count > 1 && !(live is UniqueIdSet { SortOrder: SortOrder.Ascending })))
				return false;

			var arrivals = new UniqueIdSet (SortOrder.Ascending);
			var removed = new UniqueIdSet (SortOrder.Ascending);

			lock (loadLock) {
				if (pageStore == null || !pageStore.CompareMembership (folder.Key, live, arrivals, removed, cancellationToken))
					return false;
			}

			// MODSEQ search is inclusive.
			var changed = await remote.SearchAsync (SearchQuery.ChangedSince (folder.HighestModSeq + 1), cancellationToken).ConfigureAwait (false);

			OfflineImapDatabase store;

			lock (loadLock) {
				if (pageStore == null || ShouldYieldDelta (selectionChanged))
					return false;

				store = pageStore;
				store.BeginDelta ();
			}

			bool suspended = false;

			try {
				UniqueIdSet? reused = null;

				if (work?.SavedDelta is Guid id) {
					lock (loadLock) {
						if (work.Generation == generation && remote.HighestModSeq == checkpoint && live.Count == remote.Count)
							reused = store.RestoreDelta (id, changed, arrivals, cancellationToken);

						DiscardSavedDelta (work);
					}
				}

				var known = changed.Where (uid => !arrivals.Contains (uid) && reused?.Contains (uid) != true);
				var fresh = arrivals.Where (uid => reused?.Contains (uid) != true);
				bool complete = await StageDeltaAsync (remote, folder, known, false, selectionChanged, cancellationToken).ConfigureAwait (false) &&
					await StageDeltaAsync (remote, folder, fresh, true, selectionChanged, cancellationToken).ConfigureAwait (false);

				if (remote.UidValidity != folder.UidValidity || remote.Id != folder.ServerId ||
					checkpoint != remote.HighestModSeq || remote.Count != live.Count || remote.UidNext != uidNext)
					return false;

				lock (loadLock) {
					if (pageStore == null)
						return false;

					if (work != null && ShouldYieldDelta (selectionChanged)) {
						var save = Guid.NewGuid ();
						store.SuspendDelta (save);
						work.SavedDelta = save;
						work.Generation = generation;
						suspended = true;
						return false;
					}

					if (!complete)
						return false;

					folder.HighestModSeq = checkpoint;
					folder.SynchronizedCount = live.Count;
					folder.SynchronizedUidNext = uidNext?.Id;

					store.CommitDelta (folder, removed, cancellationToken);

					if (deferredJournal.Count != 0)
						OpenJournal (store, deferredJournal, recover: false);
				}
			} finally {
				if (!suspended) {
					lock (loadLock)
						store.EndDelta ();
				}
			}

			PublishChange (new[] { folder.Key });

			return true;
		}

		async Task<bool> StageDeltaAsync (ImapFolder remote, OfflineImapFolder folder, IEnumerable<UniqueId> uids, bool isNew,
			Task? selectionChanged, CancellationToken cancellationToken)
		{
			var request = new FetchRequest ((isNew ? GetSummaryItems (folder.Key, remote.Engine.Capabilities) : FlagItems) | MessageSummaryItems.ModSeq) {
				ChangedSince = isNew ? null : folder.HighestModSeq
			};
			var batch = new List<UniqueId> (WorkerFetchBatchSize);
			using var iter = uids.GetEnumerator ();

			do {
				batch.Clear ();

				while (batch.Count < WorkerFetchBatchSize && iter.MoveNext ())
					batch.Add (iter.Current);

				if (batch.Count == 0)
					break;

				if (pageStore == null || ShouldYieldDelta (selectionChanged))
					return false;

				var fetched = await remote.FetchAsync (batch, request, cancellationToken).ConfigureAwait (false);

				lock (loadLock) {
					if (pageStore == null)
						return false;

					if (isNew) {
						var fresh = new Dictionary<uint, OfflineImapMessage> ();

						MergePage (folder, batch, fetched, fresh, null);

						if (fresh.Count != batch.Count || fresh.Values.Any (item => item.Envelope == null || !item.ModSeq.HasValue))
							return false;

						pageStore.StageMessages (fresh.Values, cancellationToken);
					} else {
						var updates = pageStore.GetPageMessages (folder.Key, batch);
						var received = new HashSet<uint> ();

						foreach (var item in fetched) {
							if (item.Flags.HasValue && item.ModSeq.HasValue && updates.TryGetValue (item.UniqueId.Id, out var message)) {
								MergeFlags (message, item);
								received.Add (message.Uid);
							}
						}

						if (received.Count != batch.Count)
							return false;

						pageStore.StageMessages (updates.Values, cancellationToken);
					}
				}
			} while (batch.Count == WorkerFetchBatchSize);

			return true;
		}

		async Task<bool> RefreshOneFolderAsync (ImapClient client, Guid folderKey, bool knownFolder, CancellationToken cancellationToken,
			FolderRefreshWork? work = null, Task? selectionChanged = null)
		{
			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				ThrowIfDisposed ();
				CheckImapClient (client);

				if (pageStore != null && work?.Interrupted == null && client.Capabilities.Contains (ImapCapability.CondStore)) {
					var cached = GetServerFolders ().FirstOrDefault (item => item.Key == folderKey);

					if (cached?.SynchronizedCount != null && cached.HighestModSeq != 0 && cached.UidValidity != 0 &&
						(cached.Attributes & Unselectable) == 0) {
						var probe = ResolveFolder (client, cached);

						await probe.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

						if (probe.Supports (FolderFeature.ModSequences) && probe.HighestModSeq == cached.HighestModSeq &&
							probe.UidValidity == cached.UidValidity && probe.Id == cached.ServerId && probe.Count == cached.SynchronizedCount &&
							cached.MatchesUidNext (probe.UidNext)) {
							cancellationToken.ThrowIfCancellationRequested ();
							return true;
						}

						if (probe.Supports (FolderFeature.ModSequences) && probe.HighestModSeq > cached.HighestModSeq &&
							probe.UidValidity == cached.UidValidity && probe.Id == cached.ServerId) {

							if (await TryRefreshDeltaAsync (probe, cached.Clone (), cancellationToken, selectionChanged, work).ConfigureAwait (false))
								return true;

							if (ShouldYieldDelta (selectionChanged))
								return false;
						}
					}
				}

				cancellationToken.ThrowIfCancellationRequested ();

				var store = database as OfflineImapDatabase;
				var next = store == null ? CloneState () : null;
				List<OfflineImapMessage> previous;
				OfflineImapFolder folder;

				lock (loadLock) {
					folder = (store != null ? store.FindFolder (folderKey) : next!.Folders.Find (item => item.Key == folderKey)) ??
						throw new KeyNotFoundException ("Unknown mailbox.");

					if ((folder.Attributes & Unselectable) != 0)
						throw new InvalidOperationException ("The mailbox is not selectable.");

					previous = store != null ? store.ReadServerMessages (folderKey, cancellationToken) :
						next!.Messages.FindAll (item => item.FolderKey == folderKey && item.Uid != 0);
				}

				await EnableQuickResyncAsync (client, cancellationToken).ConfigureAwait (false);

				var remote = ResolveFolder (client, folder);
				var messages = await RefreshFolderAsync (remote, folder, previous, knownFolder, cancellationToken, work, selectionChanged).ConfigureAwait (false);

				if (messages == null)
					return false;

				cancellationToken.ThrowIfCancellationRequested ();

				if (store != null) {
					lock (loadLock) {
						store.SaveFolderRefresh (folder, previous, messages, cancellationToken);
						OpenJournal (store, loadedState?.Operations ?? deferredJournal, recover: false);
					}

					PublishChange (new[] { folderKey });
				} else {
					next!.Messages.RemoveAll (item => item.FolderKey == folderKey && item.Uid != 0);
					next.Messages.AddRange (messages);
					Commit (next);
				}

				return true;
			} finally {
				gate.Release ();
			}
		}

		/// <summary>
		/// Refresh the folder list and server message summaries.
		/// </summary>
		/// <remarks>
		/// The supplied client must belong to this account and must not be used concurrently. This
		/// method may change the selected mailbox. A failed refresh does not advance the cached
		/// checkpoint.
		/// </remarks>
		/// <param name="client">The connected, authenticated IMAP client.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>A task representing the asynchronous refresh.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The mailbox identity changed during synchronization.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// A synchronization command failed.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public Task RefreshAsync (ImapClient client, CancellationToken cancellationToken = default)
		{
			return RefreshAccountAsync (client, true, cancellationToken);
		}

		/// <summary>
		/// Discover the account's folders without selecting them or fetching message summaries.
		/// </summary>
		/// <remarks>
		/// Folder keys from the resulting snapshot can be used immediately for a page or folder
		/// refresh. Discovery preserves the summaries and checkpoints of surviving selectable
		/// folders and removes memberships of disappeared folders. Pending edits remain journaled.
		/// Use an authenticated client for this account that is not being used concurrently.
		/// </remarks>
		/// <param name="client">The connected, authenticated IMAP client.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>A task representing discovery and publication of the folder list.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The mailbox identities could not be reconciled.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// A discovery command failed.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default store could not save the folder list.
		/// </exception>
		public Task DiscoverFoldersAsync (ImapClient client, CancellationToken cancellationToken = default)
		{
			return RefreshAccountAsync (client, false, cancellationToken);
		}

		async Task RefreshAccountAsync (ImapClient client, bool refreshMessages, CancellationToken cancellationToken)
		{
			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				ThrowIfDisposed ();
				CheckImapClient (client);

				var subscriptions = new HashSet<string> (StringComparer.Ordinal);
				var remotes = await DiscoverAsync (client, subscriptions, cancellationToken).ConfigureAwait (false);

				if (!refreshMessages && pageStore != null && TryRefreshFolderList (client, remotes, subscriptions, cancellationToken)) {
					cancellationToken.ThrowIfCancellationRequested ();
					PublishChange (Array.Empty<Guid> ());
					return;
				}

				if (refreshMessages && !remotes.Any (folder => folder.IsOpen))
					await EnableQuickResyncAsync (client, cancellationToken).ConfigureAwait (false);

				// Folder discovery needs mailbox identities, not the envelopes in every mailbox.
				// Leave journal reconciliation on its existing full-state path.
				var store = !refreshMessages && deferredJournal.Count == 0 ? pageStore : null;
				OfflineImapState next;

				if (store != null) {
					lock (loadLock)
						next = new OfflineImapState { Folders = store.GetFolders ().ToList () };
				} else {
					next = CloneState ();
				}

				var oldKeys = store != null ? next.Folders.Select (folder => folder.Key).ToArray () : null;
				var byId = next.Folders.Where (folder => folder.ServerId != null).ToLookup (folder => folder.ServerId);

				if (byId.Any (group => group.Count () > 1) || remotes.Where (folder => folder.Id != null).GroupBy (folder => folder.Id).Any (group => group.Count () > 1))
					throw new FolderIdentityException ();

				var byName = next.Folders.Where (folder => folder.EncodedName != null && folder.Utf8MailboxNames == client.Utf8MailboxNames)
					.ToLookup (folder => folder.EncodedName!, StringComparer.Ordinal);
				var previous = refreshMessages ? next.Messages.Where (offlineMessage => offlineMessage.Uid != 0).ToLookup (offlineMessage => offlineMessage.FolderKey) : null;
				var used = new HashSet<Guid> ();

				if (refreshMessages)
					next.Messages.RemoveAll (offlineMessage => offlineMessage.Uid != 0);

				next.Folders.Clear ();

				foreach (var remote in remotes) {
					cancellationToken.ThrowIfCancellationRequested ();

					var folder = remote.Id != null ? byId[remote.Id].FirstOrDefault (folder => !used.Contains (folder.Key)) : null;

					// Never downgrade an established MAILBOXID to a name-only match.
					folder ??= byName[remote.EncodedName].FirstOrDefault (folder => !used.Contains (folder.Key) && folder.ServerId == null);
					folder ??= new OfflineImapFolder { Key = Guid.NewGuid () };

					used.Add (folder.Key);

					folder.FullName = remote.FullName;
					folder.DirectorySeparator = remote.DirectorySeparator;
					folder.EncodedName = remote.EncodedName;
					folder.Utf8MailboxNames = client.Utf8MailboxNames;
					folder.Attributes = GetDiscoveredAttributes (client, remote, subscriptions);

					folder.ServerId = remote.Id ?? folder.ServerId;
					next.Folders.Add (folder);

					if ((remote.Attributes & Unselectable) != 0) {
						folder.HighestModSeq = 0;
						folder.SynchronizedCount = null;
						folder.SynchronizedUidNext = null;
						folder.UidValidity = 0;
					} else if (previous != null) {
						var messages = await RefreshFolderAsync (remote, folder, previous[folder.Key].ToList (), false, cancellationToken).ConfigureAwait (false);

						next.Messages.AddRange (messages!);
					}
				}

				var selectable = new HashSet<Guid> (next.Folders.Where (folder => (folder.Attributes & Unselectable) == 0).Select (folder => folder.Key));

				if (store != null) {
					lock (loadLock) {
						store.SaveDiscoveredFolders (next.Folders, oldKeys!, used, selectable, cancellationToken);

						if (pageStore == null)
							OpenJournal (store, new List<OfflineImapOperation> (), recover: false);
					}

					PublishChange ();
					return;
				}

				next.Messages.RemoveAll (message => !selectable.Contains (message.FolderKey));

				cancellationToken.ThrowIfCancellationRequested ();

				Commit (next);
			} finally {
				gate.Release ();
			}
		}

		/// <summary>
		/// Download and cache the raw MIME content of one message without marking it as read.
		/// </summary>
		/// <remarks>
		/// Content already cached is not downloaded again. The IMAP client must belong to this
		/// account and may not be used concurrently; this method may change its selected mailbox.
		/// </remarks>
		/// <param name="client">The connected, authenticated IMAP client.</param>
		/// <param name="messageKey">The local key of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>A task representing the asynchronous download.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// <para>The message is absent from the cache.</para>
		/// <para>-or-</para>
		/// <para>The message is absent from the server.</para>
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The mailbox identity changed.</para>
		/// <para>-or-</para>
		/// <para>The server UID is unknown.</para>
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
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox no longer exists.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		public Task DownloadMessageAsync (ImapClient client, Guid messageKey, CancellationToken cancellationToken = default)
		{
			return DownloadContentAsync (client, messageKey, null, cancellationToken);
		}

		/// <summary>
		/// Download and cache the raw MIME content of one message without marking it as read.
		/// </summary>
		/// <remarks>
		/// Content already cached is not downloaded again. The IMAP client must belong to this
		/// account and may not be used concurrently; this method may change its selected mailbox.
		/// </remarks>
		/// <param name="client">The authenticated IMAP client.</param>
		/// <param name="messageKey">The local message key.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The network transfer progress reporter, or null.</param>
		/// <returns>A task representing the asynchronous download.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="MessageNotFoundException">
		/// <para>The message is absent from the cache.</para>
		/// <para>-or-</para>
		/// <para>The message is absent from the server.</para>
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The mailbox identity changed.</para>
		/// <para>-or-</para>
		/// <para>The server UID is unknown.</para>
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
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The server mailbox no longer exists.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		public Task DownloadMessageAsync (ImapClient client, Guid messageKey, CancellationToken cancellationToken, ITransferProgress? progress)
		{
			return DownloadContentAsync (client, messageKey, null, cancellationToken, progress: progress);
		}

		async Task DownloadContentAsync (ImapClient client, Guid messageKey, string? section, CancellationToken cancellationToken, bool gateHeld = false, ITransferProgress? progress = null)
		{
			if (!gateHeld)
				await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				ThrowIfDisposed ();
				CheckImapClient (client);

				OfflineImapMessage? message;
				OfflineImapFolder? folder;

				lock (loadLock) {
					message = pageStore != null ? pageStore.FindMessage (messageKey) : state.Messages.Find (item => item.Key == messageKey);

					if (message == null)
						throw new MessageNotFoundException ("Message not found in the cache.");

					if (File.Exists (ContentPath (messageKey)) || (section != null && File.Exists (PartPath (messageKey, section))))
						return;

					if (message.Uid == 0)
						throw new InvalidOperationException ("The message does not have a known server UID.");

					folder = pageStore != null ? pageStore.FindFolder (message.FolderKey) : state.Folders.Find (item => item.Key == message.FolderKey);

					if (folder == null)
						throw new InvalidOperationException ("The mailbox no longer exists.");
				}

				var remote = ResolveFolder (client, folder);

				await remote.OpenAsync (FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);

				if (folder.UidValidity == 0 || remote.UidValidity != folder.UidValidity || (folder.ServerId != null && remote.Id != folder.ServerId))
					throw new InvalidOperationException ("The mailbox identity changed. Refresh before downloading content.");

				var uid = new UniqueId (folder.UidValidity, message.Uid);
				using var stream = new ChainedStream ();

				if (section == null) {
					stream.Add (await remote.GetStreamAsync (uid, cancellationToken, progress).ConfigureAwait (false));
				} else {
					// Preserve the MIME headers and encoded bytes without parsing and reserializing.
					stream.Add (await remote.GetStreamAsync (uid, section + ".MIME", cancellationToken).ConfigureAwait (false));
					stream.Add (await remote.GetStreamAsync (uid, section, cancellationToken).ConfigureAwait (false));
				}

				if (remote.UidValidity != folder.UidValidity)
					throw new InvalidOperationException ("UIDVALIDITY changed during download.");

				cancellationToken.ThrowIfCancellationRequested ();

				CacheContent (section == null ? ReferencePath (messageKey) : PartPath (messageKey, section), stream);
			} finally {
				if (!gateHeld)
					gate.Release ();
			}
		}
	}
}
