//
// OfflineImapAccount.Journal.cs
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

namespace MailKit.Net.Imap.Offline {
	public partial class OfflineImapAccount
	{
		class JournalConflictException : InvalidOperationException
		{
			public JournalConflictException (string message) : base (message) { }
		}

		sealed class JournalReadOnlyException : JournalConflictException
		{
			public JournalReadOnlyException () : base ("The mailbox did not grant the requested access.") { }
		}

		internal static bool RecoverInFlight (OfflineImapState snapshot)
		{
			bool changed = false;

			foreach (var op in snapshot.Operations.Where (operation => operation.Status == OfflineImapOperationStatus.InFlight)) {
				op.Status = OfflineImapOperationStatus.Uncertain;
				op.Error = "Replay was interrupted; verify the outcome on the server.";
				changed = true;
			}

			return changed;
		}

		static OfflineImapFolder JournalFolder (OfflineImapState snapshot, Guid key)
		{
			return snapshot.Folders.Find (folder => folder.Key == key) ?? throw new JournalConflictException ("The cached folder no longer exists.");
		}

		static OfflineImapMessage JournalMessage (OfflineImapState snapshot, Guid key)
		{
			return snapshot.Messages.Find (offlineMessage => offlineMessage.Key == key) ?? throw new JournalConflictException ("The cached message no longer exists.");
		}

		static string ChildPath (string parent, string leaf, char separator)
		{
			return parent.Length == 0 ? leaf : parent + separator + leaf;
		}

		static void CheckFolderIdentity (OfflineImapState snapshot, Guid key, uint validity, string? serverId)
		{
			if (key == Guid.Empty)
				return;

			var folder = JournalFolder (snapshot, key);

			if (folder.UidValidity != validity || (serverId != null && serverId != folder.ServerId))
				throw new JournalConflictException ("The cached mailbox identity or UIDVALIDITY changed.");
		}

		static void CheckIdentity (OfflineImapState snapshot, OfflineImapOperation op)
		{
			CheckFolderIdentity (snapshot, op.FolderKey, op.ExpectedValidity, op.ExpectedFolderId);
			CheckFolderIdentity (snapshot, op.DestinationKey, op.DestinationValidity, op.DestinationId);

			if (op.MessageKey != Guid.Empty) {
				var msg = JournalMessage (snapshot, op.MessageKey);

				if (msg.FolderKey != op.FolderKey || msg.Uid != op.ExpectedUid)
					throw new JournalConflictException ("The message identity changed.");
			}
		}

		static void ProjectOperation (OfflineImapState snapshot, OfflineImapOperation op, uint uid = 0, uint validity = 0,
			OfflineImapDatabase.JournalChanges? changes = null)
		{
			var folder = op.FolderKey == Guid.Empty ? null : JournalFolder (snapshot, op.FolderKey);
			var source = op.MessageKey == Guid.Empty ? null : JournalMessage (snapshot, op.MessageKey);

			switch (op.Kind) {
			case OfflineImapOperationKind.Append:
			case OfflineImapOperationKind.Replace:
			case OfflineImapOperationKind.Copy:
			case OfflineImapOperationKind.Move:
				bool copy = op.Kind == OfflineImapOperationKind.Copy || op.Kind == OfflineImapOperationKind.Move;
				var message = copy ? source!.Clone () : new OfflineImapMessage {
					Flags = op.Flags, Keywords = new List<string> (op.Keywords),Fields = MessageSummaryItems.Flags
				};

				if (copy && message.PartCacheKey == Guid.Empty)
					message.PartCacheKey = message.Key;

				message.Key = op.ResultKey;
				message.FolderKey = copy ? op.DestinationKey : op.FolderKey;
				message.Uid = uid;
				message.ModSeq = null;
				message.Fields &= ~(MessageSummaryItems.UniqueId | MessageSummaryItems.ModSeq);

				if (uid != 0 && snapshot.Messages.Any (offlineMessage => offlineMessage.FolderKey == message.FolderKey && offlineMessage.Uid == uid))
					throw new JournalConflictException ("Result UID already belongs to a cached message. Reconcile by sync and discard the journal entry.");

				if (op.Kind == OfflineImapOperationKind.Move || op.Kind == OfflineImapOperationKind.Replace) {
					snapshot.Messages.Remove (source!);

					if (changes != null)
						changes.RemovedMessage = op.MessageKey;
				}

				snapshot.Messages.Add (message);
				changes?.Messages.Add (message);
				break;
			case OfflineImapOperationKind.AddFlags:
			case OfflineImapOperationKind.RemoveFlags:
			case OfflineImapOperationKind.SetFlags:
				ProjectFlags (source!, op);
				changes?.Messages.Add (source!);
				break;
			case OfflineImapOperationKind.Expunge:
				snapshot.Messages.Remove (source!);

				if (changes != null)
					changes.RemovedMessage = op.MessageKey;
				break;
			case OfflineImapOperationKind.Create:
				var path = ChildPath (folder?.FullName ?? "", op.Name, op.Separator);

				if (snapshot.Folders.Any (folder => folder.FullName == path) || string.Equals (path, "INBOX", StringComparison.OrdinalIgnoreCase))
					throw new JournalConflictException ("The folder already exists.");

				var created = new OfflineImapFolder {
					Key = op.ResultKey, FullName = path, UidValidity = validity
				};

				snapshot.Folders.Add (created);
				changes?.Folders.Add (created);
				break;
			case OfflineImapOperationKind.Rename:
				string prefix = folder!.FullName + op.Separator;
				int n = folder.FullName.LastIndexOf (op.Separator);
				string renamed = folder.FullName.Substring (0, n + 1) + op.Name;

				if (snapshot.Folders.Any (folder => folder.FullName == renamed) || string.Equals (renamed, "INBOX", StringComparison.OrdinalIgnoreCase))
					throw new JournalConflictException ("The rename target already exists.");

				string? encodedPrefix = folder.EncodedName == null ? null : folder.EncodedName + op.Separator;
				string? renamedEncoded = null;

				if (folder.EncodedName != null) {
					int split = folder.EncodedName.LastIndexOf (op.Separator);

					renamedEncoded = folder.EncodedName.Substring (0, split + 1) + (folder.Utf8MailboxNames ? op.Name : ImapEncoding.Encode (op.Name));
				}

				foreach (var child in snapshot.Folders.Where (folder => folder.FullName.StartsWith (prefix, StringComparison.Ordinal))) {
					if (encodedPrefix != null && child.EncodedName != null) {
						if (!child.EncodedName.StartsWith (encodedPrefix, StringComparison.Ordinal))
							continue;

						child.EncodedName = renamedEncoded + op.Separator + child.EncodedName.Substring (encodedPrefix.Length);
					}

					child.FullName = renamed + child.FullName.Substring (folder.FullName.Length);
					changes?.Folders.Add (child);
				}

				folder.FullName = renamed;
				folder.EncodedName = renamedEncoded;
				changes?.Folders.Add (folder);
				break;
			case OfflineImapOperationKind.Delete:
				snapshot.Messages.RemoveAll (offlineMessage => offlineMessage.FolderKey == op.FolderKey);
				snapshot.Folders.Remove (folder!);

				if (changes != null)
					changes.RemovedFolder = op.FolderKey;
				break;
			case OfflineImapOperationKind.Subscribe:
				folder!.Attributes |= FolderAttributes.Subscribed;
				changes?.Folders.Add (folder);
				break;
			case OfflineImapOperationKind.Unsubscribe:
				folder!.Attributes &= ~FolderAttributes.Subscribed;
				changes?.Folders.Add (folder);
				break;
			default:
				throw new JournalConflictException ("Unknown journal operation.");
			}
		}

		static void ProjectFlags (OfflineImapMessage message, OfflineImapOperation op)
		{
			if ((message.Fields & MessageSummaryItems.Flags) == 0) {
				if (op.Kind == OfflineImapOperationKind.SetFlags) {
					message.KnownFlags |= MutableFlags | MessageFlags.UserDefined;
					message.AbsentKeywords = null;
				} else {
					message.KnownFlags |= op.Flags;

					if (op.Kind == OfflineImapOperationKind.RemoveFlags && op.Keywords.Count > 0 && (message.KnownFlags & MessageFlags.UserDefined) == 0)
						message.AbsentKeywords = (message.AbsentKeywords ?? new List<string> ()).Union (op.Keywords, StringComparer.OrdinalIgnoreCase).ToList ();
					else if (message.AbsentKeywords != null)
						message.AbsentKeywords.RemoveAll (k => op.Keywords.Contains (k, StringComparer.OrdinalIgnoreCase));
				}
			}

			switch (op.Kind) {
			case OfflineImapOperationKind.AddFlags:
				message.Flags |= op.Flags;
				message.Keywords = message.Keywords.Union (op.Keywords, StringComparer.OrdinalIgnoreCase).ToList ();
				break;
			case OfflineImapOperationKind.RemoveFlags:
				message.Flags &= ~op.Flags;
				message.Keywords = message.Keywords.Except (op.Keywords, StringComparer.OrdinalIgnoreCase).ToList ();
				break;
			case OfflineImapOperationKind.SetFlags:
				message.Flags = (message.Flags & ~MutableFlags) | op.Flags;
				message.Keywords = op.Keywords.Distinct (StringComparer.OrdinalIgnoreCase).ToList ();
				break;
			}
		}

		internal static bool ApplyPending (OfflineImapState snapshot)
		{
			foreach (var op in snapshot.Operations) {
				if (op.Status == OfflineImapOperationStatus.Conflict)
					return false;

				try {
					CheckIdentity (snapshot, op);
					ProjectOperation (snapshot, op);
				} catch (JournalConflictException) {
					return false;
				}
			}

			return true;
		}

		const MessageFlags MutableFlags = MessageFlags.Answered | MessageFlags.Deleted | MessageFlags.Draft | MessageFlags.Flagged | MessageFlags.Seen;

		static void ValidateFlags (OfflineImapOperation op)
		{
			if ((op.Flags & ~MutableFlags) != 0)
				throw new ArgumentOutOfRangeException (nameof (op.Flags));

			foreach (var keyword in op.Keywords) {
				if (string.IsNullOrEmpty (keyword) || keyword.Any (c => c <= ' ' || c >= 127 || "(){%*\\\"]".IndexOf (c) >= 0))
					throw new ArgumentException ("Keywords must be flag atoms.", nameof (op.Keywords));
			}
		}

		static void AppendIntent (OfflineImapState next, OfflineImapOperation op)
		{
			var tail = next.Operations.LastOrDefault ();

			if (tail != null && tail.Status == OfflineImapOperationStatus.Pending) {
				bool delta = op.Kind == OfflineImapOperationKind.AddFlags || op.Kind == OfflineImapOperationKind.RemoveFlags;

				if (delta && tail.Kind == op.Kind && tail.MessageKey == op.MessageKey && tail.FolderKey == op.FolderKey &&
					tail.ExpectedUid == op.ExpectedUid && tail.ExpectedValidity == op.ExpectedValidity &&
					tail.ExpectedFolderId == op.ExpectedFolderId && tail.UnchangedSince == op.UnchangedSince) {
					tail.Flags |= op.Flags;
					tail.Keywords = tail.Keywords.Union (op.Keywords, StringComparer.OrdinalIgnoreCase).ToList ();
					return;
				}

				if (tail.Kind == OfflineImapOperationKind.Move && op.Kind == OfflineImapOperationKind.Move &&
					tail.ResultKey == op.MessageKey && tail.FolderKey != op.DestinationKey) {
					tail.DestinationKey = op.DestinationKey;
					tail.DestinationValidity = op.DestinationValidity;
					tail.DestinationId = op.DestinationId;
					tail.ResultKey = op.ResultKey;
					return;
				}
			}

			next.Operations.Add (op);
		}

		OfflineImapState LoadJournalScope (OfflineImapDatabase store, OfflineImapOperation? incoming = null, IEnumerable<Guid>? messages = null)
		{
			// Sync rebuilds the mixed journal view when its persisted baseline changes.
			if (journalBaseline != null && incoming == null && messages == null)
				return journalBaseline;

			var ops = incoming == null ? deferredJournal : deferredJournal.Concat (new[] { incoming });
			var scope = store.LoadJournalScope (ops, messages ?? Array.Empty<Guid> (), Array.Empty<Guid> ());

			// The incoming operation tells SQLite which additional rows to read. It is
			// not part of the durable queue until it has been checked against the view.
			scope.Operations = deferredJournal;

			return scope;
		}

		static bool IsMessageIntent (OfflineImapOperation op)
		{
			return op.Kind is OfflineImapOperationKind.Append or OfflineImapOperationKind.Replace or OfflineImapOperationKind.Move or
				OfflineImapOperationKind.Copy or OfflineImapOperationKind.Expunge or OfflineImapOperationKind.AddFlags or
				OfflineImapOperationKind.RemoveFlags or OfflineImapOperationKind.SetFlags;
		}

		static void IncludeMessageKeys (HashSet<Guid> keys, OfflineImapOperation op)
		{
			if (op.MessageKey != Guid.Empty)
				keys.Add (op.MessageKey);

			if (op.ResultKey != Guid.Empty)
				keys.Add (op.ResultKey);
		}

		void ChangeMessageJournal (OfflineImapDatabase store, Action<OfflineImapState> change, OfflineImapOperation? incoming,
			IEnumerable<Guid>? messages, OfflineImapDatabase.JournalChanges? changes, bool enqueue)
		{
			var keys = messages != null ? new HashSet<Guid> (messages) : new HashSet<Guid> ();

			keys.Remove (Guid.Empty);

			if (incoming != null)
				IncludeMessageKeys (keys, incoming);

			if (enqueue)
				IncludeMessageKeys (keys, deferredJournal[deferredJournal.Count - 1]); // Preserve tail coalescing.
			else if (messages == null)
				IncludeMessageKeys (keys, deferredJournal[0]);

			// A consumer follows its producer. Walk backwards to the original source,
			// then forwards to include sibling copies and their dependent edits.
			for (int i = deferredJournal.Count - 1; i >= 0; i--) {
				var op = deferredJournal[i];

				if (keys.Contains (op.ResultKey))
					IncludeMessageKeys (keys, op);
			}

			var selected = new List<OfflineImapOperation> ();
			foreach (var op in deferredJournal) {
				if (keys.Contains (op.MessageKey) || keys.Contains (op.ResultKey)) {
					IncludeMessageKeys (keys, op);
					selected.Add (op);
				}
			}

			var scope = store.LoadJournalScope (incoming == null ? selected : selected.Concat (new[] { incoming }), keys, Array.Empty<Guid> ());
			scope.Operations = selected.Select (op => op.Clone ()).ToList ();
			change (scope);

			var changed = scope.Operations.ToDictionary (op => op.Key);
			var old = new HashSet<Guid> (selected.Select (op => op.Key));
			var fifo = new List<OfflineImapOperation> (deferredJournal.Count + scope.Operations.Count);

			foreach (var op in deferredJournal) {
				if (changed.TryGetValue (op.Key, out var updated))
					fifo.Add (updated);
				else if (!old.Contains (op.Key))
					fifo.Add (op);
			}

			foreach (var op in scope.Operations) {
				IncludeMessageKeys (keys, op);

				if (!old.Contains (op.Key))
					fifo.Add (op);
			}

			var baselineKeys = new HashSet<Guid> (scope.Messages.Select (m => m.Key));

			// Project on a copy: changes.Messages contains the exact baseline rows
			// being confirmed, which must not include a later, unconfirmed flag.
			var view = CopyJournalState (scope);
			bool projected = ApplyPending (view);

			store.SaveJournalScope (new OfflineImapState { Operations = fifo }, changes);

			if (!projected || fifo.Count == 0) {
				// A conflict stops projection of the entire suffix, not just this component.
				OpenJournal (store, fifo, recover: false);
			} else {
				deferredJournal = fifo;
				journalBaseline = null;

				foreach (var key in keys) {
					deferredEdits.Remove (key);
					hiddenMessages.Remove (key);
				}

				foreach (var message in view.Messages) {
					deferredEdits[message.Key] = message;
					baselineKeys.Remove (message.Key);
				}

				hiddenMessages.UnionWith (baselineKeys);
				pendingMessages.Clear ();

				foreach (var op in fifo) {
					if (op.ResultKey != Guid.Empty && deferredEdits.TryGetValue (op.ResultKey, out var result) && result.Uid == 0)
						pendingMessages.Add (result);
				}
			}

			PublishChange ();
		}

		void ChangeJournal (Action<OfflineImapState> change, OfflineImapOperation? incoming = null, IEnumerable<Guid>? messages = null,
			OfflineImapDatabase.JournalChanges? changes = null, bool replay = false)
		{
			lock (loadLock) {
				EnsureJournalStore ();

				if (ReplayStore is OfflineImapDatabase store) {
					if (independentMessages && deferredJournal.Count > 0 && (incoming != null ? IsMessageIntent (incoming) : messages != null || replay)) {
						ChangeMessageJournal (store, change, incoming, messages, changes, !replay);
						return;
					}

					var before = LoadJournalScope (store, incoming, messages);
					var next = CopyJournalState (before);

					change (next);

					// Publish only after the transaction succeeds: readers must never see a
					// destination UID whose dependent edits would lose that binding on restart.
					store.SaveJournalScope (next, changes);
					SetJournalView (store, next);
					PublishChange ();
				} else {
					var next = CloneState ();

					change (next);
					Commit (next);
				}
			}
		}

		OfflineImapOperation Enqueue (OfflineImapOperation op, Stream? content = null)
		{
			gate.Wait ();

			try {
				ThrowIfDisposed ();

				OfflineImapOperation? result = null;

				ChangeJournal (next => {
					var view = CopyJournalState (next);

					// Callers act on what they see. For example, a flag edit can target the
					// local result key of a queued move before the server assigns it a UID.
					ApplyPending (view);
					PrepareIntent (view, op, content);
					AppendIntent (next, op);

					result = next.Operations.Last ().Clone ();
				}, op);

				return result!;
			} finally {
				gate.Release ();
			}
		}

		void PrepareIntent (OfflineImapState view, OfflineImapOperation op, Stream? content)
		{
			op.Key = Guid.NewGuid ();

			if (op.MessageKey != Guid.Empty) {
				var message = JournalMessage (view, op.MessageKey);
				op.FolderKey = message.FolderKey;
				op.ExpectedUid = message.Uid;
				op.UnchangedSince = message.ModSeq;
			}

			if (op.FolderKey != Guid.Empty) {
				var source = JournalFolder (view, op.FolderKey);
				op.ExpectedValidity = source.UidValidity;
				op.ExpectedFolderId = source.ServerId;
			}

			if (op.DestinationKey != Guid.Empty) {
				var destination = JournalFolder (view, op.DestinationKey);
				op.DestinationValidity = destination.UidValidity;
				op.DestinationId = destination.ServerId;
			}

			if (op.Kind == OfflineImapOperationKind.Move && op.DestinationKey == op.FolderKey)
				throw new ArgumentException ("Cannot move a message into its own folder.");

			ValidateFlags (op);

			if (op.Kind == OfflineImapOperationKind.Create || op.Kind == OfflineImapOperationKind.Rename) {
				if (string.IsNullOrEmpty (op.Name) || op.Name.IndexOf (op.Separator) >= 0 || op.Name.Any (char.IsControl))
					throw new ArgumentException ("Expected a single folder name.", nameof (op.Name));

				if (op.Kind == OfflineImapOperationKind.Rename && string.Equals (JournalFolder (view, op.FolderKey).FullName, "INBOX", StringComparison.OrdinalIgnoreCase))
					throw new NotSupportedException ("INBOX has special RENAME semantics.");
			}

			ProjectOperation (view, op);

			if (content != null) {
				CacheContent (op.ResultKey, content);
			} else if (op.Kind == OfflineImapOperationKind.Copy || op.Kind == OfflineImapOperationKind.Move) {
				RetainPrefetched (op.MessageKey);
				var path = ReferencePath (op.MessageKey);

				if (File.Exists (path)) {
					File.Copy (path, ReferencePath (op.ResultKey));
				}
			}
		}

		static Guid RequiredKey (Guid key)
		{
			return key != Guid.Empty ? key : throw new ArgumentException ("Expected a local key.", nameof (key));
		}

		/// <summary>
		/// Queue raw MIME for append. ResultKey identifies the optimistic message.
		/// </summary>
		/// <remarks>
		/// The raw message is retained locally for replay. Use the returned result key while its
		/// server UID is unknown.
		/// </remarks>
		/// <param name="folder">The local mailbox key.</param>
		/// <param name="content">The readable MIME message stream.</param>
		/// <param name="flags">The system flags to apply.</param>
		/// <returns>The journal operation describing the requested change.</returns>
		/// <exception cref="ArgumentException">
		/// <paramref name="folder"/> is <see cref="Guid.Empty"/>.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="content"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="flags"/> contains a flag other than Answered, Deleted, Draft, Flagged or Seen.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder does not exist in the current snapshot.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// <paramref name="content"/> does not support reading.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueAppend (Guid folder, Stream content, MessageFlags flags = MessageFlags.None)
		{
			var operation = new OfflineImapOperation {
				Kind = OfflineImapOperationKind.Append,
				FolderKey = RequiredKey (folder),
				ResultKey = Guid.NewGuid (),
				Flags = flags
			};

			if (content is null)
				throw new ArgumentNullException (nameof (content));

			return Enqueue (operation, content);
		}

		/// <summary>
		/// Queue a native, single-command draft replacement; never emulate REPLACE.
		/// </summary>
		/// <remarks>
		/// The replacement content must remain available until replay has finished or the operation
		/// has been resolved.
		/// </remarks>
		/// <param name="message">The local source message key.</param>
		/// <param name="content">The readable MIME message stream.</param>
		/// <returns>The journal operation describing the requested change.</returns>
		/// <exception cref="ArgumentException">
		/// <paramref name="message"/> is <see cref="Guid.Empty"/>.
		/// </exception>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="content"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The message does not exist in the current snapshot.</para>
		/// <para>-or-</para>
		/// <para>The message's folder does not exist in the current snapshot.</para>
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// <paramref name="content"/> does not support reading.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueReplaceDraft (Guid message, Stream content)
		{
			var operation = new OfflineImapOperation {
				Kind = OfflineImapOperationKind.Replace,
				MessageKey = RequiredKey (message),
				ResultKey = Guid.NewGuid (),
				Flags = MessageFlags.Draft
			};

			if (content is null)
				throw new ArgumentNullException (nameof (content));

			return Enqueue (operation, content);
		}

		/// <summary>
		/// Queue a copy or move. ResultKey identifies the message in the destination.
		/// </summary>
		/// <remarks>
		/// The destination membership has its own local result key, even before the server assigns
		/// a UID.
		/// </remarks>
		/// <param name="message">The local source message key.</param>
		/// <param name="destination">The local destination mailbox key.</param>
		/// <param name="move">Whether to move the message instead of copying it.</param>
		/// <returns>The journal operation describing the requested change.</returns>
		/// <exception cref="ArgumentException">
		/// <para><paramref name="message"/> is <see cref="Guid.Empty"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="destination"/> is <see cref="Guid.Empty"/>.</para>
		/// <para>-or-</para>
		/// <para>A move was requested into the message's own folder.</para>
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The message does not exist in the current snapshot.</para>
		/// <para>-or-</para>
		/// <para>The message's folder does not exist in the current snapshot.</para>
		/// <para>-or-</para>
		/// <para>The destination folder does not exist in the current snapshot.</para>
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueCopy (Guid message, Guid destination, bool move = false)
		{
			var operation = new OfflineImapOperation {
				Kind = move ? OfflineImapOperationKind.Move : OfflineImapOperationKind.Copy,
				MessageKey = RequiredKey (message),
				DestinationKey = RequiredKey (destination),
				ResultKey = Guid.NewGuid ()
			};

			return Enqueue (operation);
		}

		/// <summary>
		/// Queue the addition of the specified flags and keywords.
		/// </summary>
		/// <remarks>
		/// Only the specified flags and keywords are changed; unrelated flags are left alone.
		/// </remarks>
		/// <param name="message">The local source message key.</param>
		/// <param name="flags">The system flags to apply.</param>
		/// <param name="keywords">The keywords to add, or <see langword="null"/> for none.</param>
		/// <returns>The journal operation describing the requested change.</returns>
		/// <exception cref="ArgumentException">
		/// <para><paramref name="message"/> is <see cref="Guid.Empty"/>.</para>
		/// <para>-or-</para>
		/// <para>An entry in <paramref name="keywords"/> is not a valid IMAP flag atom.</para>
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="flags"/> contains a flag other than Answered, Deleted, Draft, Flagged or Seen.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The message does not exist in the current snapshot.</para>
		/// <para>-or-</para>
		/// <para>The message's folder does not exist in the current snapshot.</para>
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueAddFlags (Guid message, MessageFlags flags, IEnumerable<string>? keywords = null)
		{
			return EnqueueFlags (new[] { message }, OfflineImapOperationKind.AddFlags, flags, keywords)[0];
		}

		/// <summary>
		/// Queue the removal of the specified flags and keywords.
		/// </summary>
		/// <remarks>
		/// Only the specified flags and keywords are removed; unrelated flags and keywords are left alone.
		/// </remarks>
		/// <param name="message">The local message key.</param>
		/// <param name="flags">The system flags to remove.</param>
		/// <param name="keywords">The keywords to remove.</param>
		/// <returns>A detached copy of the queued journal entry.</returns>
		/// <exception cref="ArgumentException">
		/// <para><paramref name="message"/> is <see cref="Guid.Empty"/>.</para>
		/// <para>-or-</para>
		/// <para>An entry in <paramref name="keywords"/> is not a valid IMAP flag atom.</para>
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="flags"/> contains a flag other than Answered, Deleted, Draft, Flagged or Seen.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The message does not exist in the current snapshot.</para>
		/// <para>-or-</para>
		/// <para>The message's folder does not exist in the current snapshot.</para>
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueRemoveFlags (Guid message, MessageFlags flags, IEnumerable<string>? keywords = null)
		{
			return EnqueueFlags (new[] { message }, OfflineImapOperationKind.RemoveFlags, flags, keywords)[0];
		}

		/// <summary>
		/// Queue replacement of the message's writable flags and keywords.
		/// </summary>
		/// <remarks>
		/// Omitting keywords clears them. Server-controlled flags such as <see cref="MessageFlags.Recent"/> are not replaced.
		/// </remarks>
		/// <param name="message">The local message key.</param>
		/// <param name="flags">The replacement writable system flags.</param>
		/// <param name="keywords">The replacement keywords, or <see langword="null"/> to clear them.</param>
		/// <returns>A detached copy of the queued journal entry.</returns>
		/// <exception cref="ArgumentException">
		/// <para><paramref name="message"/> is <see cref="Guid.Empty"/>.</para>
		/// <para>-or-</para>
		/// <para>An entry in <paramref name="keywords"/> is not a valid IMAP flag atom.</para>
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="flags"/> contains a flag other than Answered, Deleted, Draft, Flagged or Seen.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The message does not exist in the current snapshot.</para>
		/// <para>-or-</para>
		/// <para>The message's folder does not exist in the current snapshot.</para>
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueSetFlags (Guid message, MessageFlags flags, IEnumerable<string>? keywords = null)
		{
			return EnqueueFlags (new[] { message }, OfflineImapOperationKind.SetFlags, flags, keywords)[0];
		}

		/// <summary>
		/// Queue the addition of flags and keywords to a selection of messages.
		/// </summary>
		/// <remarks>
		/// Save the entire selection atomically in first-occurrence order. Duplicate keys are
		/// ignored. An empty selection does not change the journal or revision.
		/// </remarks>
		/// <param name="messages">The local message keys.</param>
		/// <param name="flags">The system flags to change.</param>
		/// <param name="keywords">The keywords to change.</param>
		/// <returns>A detached journal entry for each distinct message, in selection order.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="messages"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <para>A message key is empty.</para>
		/// <para>-or-</para>
		/// <para>A keyword is not a valid IMAP flag atom.</para>
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="flags"/> contains a flag other than Answered, Deleted, Draft, Flagged or Seen.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>A selected message does not exist in the current snapshot.</para>
		/// <para>-or-</para>
		/// <para>A selected message's folder does not exist in the current snapshot.</para>
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public IList<OfflineImapOperation> QueueAddFlags (IEnumerable<Guid> messages, MessageFlags flags, IEnumerable<string>? keywords = null)
		{
			return EnqueueFlags (messages, OfflineImapOperationKind.AddFlags, flags, keywords);
		}

		/// <summary>
		/// Queue the removal of flags and keywords from a selection of messages.
		/// </summary>
		/// <remarks>
		/// Save the entire selection atomically in first-occurrence order. Duplicate keys are
		/// ignored. An empty selection does not change the journal or revision.
		/// </remarks>
		/// <param name="messages">The local message keys.</param>
		/// <param name="flags">The system flags to remove.</param>
		/// <param name="keywords">The keywords to remove.</param>
		/// <returns>A detached journal entry for each distinct message, in selection order.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="messages"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <para>A message key is empty.</para>
		/// <para>-or-</para>
		/// <para>A keyword is not a valid IMAP flag atom.</para>
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="flags"/> contains a flag other than Answered, Deleted, Draft, Flagged or Seen.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>A selected message does not exist in the current snapshot.</para>
		/// <para>-or-</para>
		/// <para>A selected message's folder does not exist in the current snapshot.</para>
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public IList<OfflineImapOperation> QueueRemoveFlags (IEnumerable<Guid> messages, MessageFlags flags, IEnumerable<string>? keywords = null)
		{
			return EnqueueFlags (messages, OfflineImapOperationKind.RemoveFlags, flags, keywords);
		}

		/// <summary>
		/// Queue replacement of each selected message's writable flags and keywords.
		/// Omitting keywords clears them.
		/// </summary>
		/// <remarks>
		/// Save the entire selection atomically in first-occurrence order. Duplicate keys are
		/// ignored. An empty selection does not change the journal or revision.
		/// Server-controlled flags such as <see cref="MessageFlags.Recent"/> are not replaced.
		/// </remarks>
		/// <param name="messages">The local message keys.</param>
		/// <param name="flags">The replacement writable system flags.</param>
		/// <param name="keywords">The replacement keywords, or <see langword="null"/> to clear them.</param>
		/// <returns>A detached journal entry for each distinct message, in selection order.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="messages"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <para>A message key is empty.</para>
		/// <para>-or-</para>
		/// <para>A keyword is not a valid IMAP flag atom.</para>
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="flags"/> contains a flag other than Answered, Deleted, Draft, Flagged or Seen.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>A selected message does not exist in the current snapshot.</para>
		/// <para>-or-</para>
		/// <para>A selected message's folder does not exist in the current snapshot.</para>
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public IList<OfflineImapOperation> QueueSetFlags (IEnumerable<Guid> messages, MessageFlags flags, IEnumerable<string>? keywords = null)
		{
			return EnqueueFlags (messages, OfflineImapOperationKind.SetFlags, flags, keywords);
		}

		/// <summary>
		/// Queues an unconditional add or remove of specific system flags on cached memberships.
		/// </summary>
		/// <remarks>
		/// Use this for an explicit user instruction to change these bits regardless of intervening
		/// flag changes. Unlike QueueAddFlags and QueueRemoveFlags, it does not capture a MODSEQ
		/// precondition. Mailbox identity and UIDVALIDITY checks still apply; other bits are untouched.
		/// </remarks>
		/// <param name="messages">Local membership keys.</param>
		/// <param name="action">Add or remove; replacement is not a delta.</param>
		/// <param name="flags">Writable system flags to change.</param>
		/// <returns>The durable operations in selection order.</returns>
		/// <exception cref="ArgumentNullException">
		/// The selection is null.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// A key is empty, the action is not add or remove, or a flag is not writable.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// A selected membership or mailbox does not exist in the current cache.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the change.
		/// </exception>
		public IList<OfflineImapOperation> QueueFlagDelta (IEnumerable<Guid> messages, StoreAction action, MessageFlags flags)
		{
			if (action != StoreAction.Add && action != StoreAction.Remove)
				throw new ArgumentOutOfRangeException (nameof (action));

			var kind = action == StoreAction.Add ? OfflineImapOperationKind.AddFlags : OfflineImapOperationKind.RemoveFlags;

			return EnqueueFlags (messages, kind, flags, null, false);
		}

		IList<OfflineImapOperation> EnqueueFlags (IEnumerable<Guid> messages, OfflineImapOperationKind kind, MessageFlags flags, IEnumerable<string>? keywords, bool conditional = true)
		{
			if (messages == null)
				throw new ArgumentNullException (nameof (messages));

			var keys = messages.Distinct ().ToArray ();
			var template = new OfflineImapOperation {
				Kind = kind,
				Flags = flags,
				Keywords = keywords?.ToList () ?? new List<string> ()
			};

			gate.Wait ();

			try {
				ThrowIfDisposed ();
				ValidateFlags (template);

				if (keys.Length == 0)
					return Array.Empty<OfflineImapOperation> ();

				lock (loadLock) {
					EnsureJournalStore ();

					if (journalView != null) {
						var result = new List<OfflineImapOperation> ();

						ChangeJournal (next => {
							var view = CopyJournalState (next);

							ApplyPending (view);

							foreach (var key in keys) {
								var op = template.Clone ();
								op.MessageKey = RequiredKey (key);

								PrepareIntent (view, op, null);

								if (!conditional)
									op.UnchangedSince = null;

								AppendIntent (next, op);

								result.Add (next.Operations.Last ().Clone ());
							}
						}, messages: keys);

						return result;
					}

					if (pageStore != null)
						return EnqueueFlags (keys, template, pageStore, conditional);
				}

				return EnqueueFlags (keys, template, null, conditional);
			} finally {
				gate.Release ();
			}
		}

		IList<OfflineImapOperation> EnqueueFlags (Guid[] keys, OfflineImapOperation template, OfflineImapDatabase? store, bool conditional)
		{
			// Copy the journal tail before coalescing; publish only after the write succeeds.
			var next = store != null ? new OfflineImapState { Operations = new List<OfflineImapOperation> (deferredJournal) } : new OfflineImapState {
				Folders = state.Folders, Messages = state.Messages,
				Operations = new List<OfflineImapOperation> (state.Operations)
			};
			int tail = next.Operations.Count - 1;

			if (tail >= 0)
				next.Operations[tail] = next.Operations[tail].Clone ();

			var edited = new OfflineImapMessage[keys.Length];
			var result = new OfflineImapOperation[keys.Length];
			int first = next.Operations.Count;

			for (int i = 0; i < keys.Length; i++) {
				var op = template.Clone ();
				op.Key = Guid.NewGuid ();
				op.MessageKey = RequiredKey (keys[i]);

				if (store != null) {
					if (!deferredEdits.TryGetValue (op.MessageKey, out var source))
						source = store.FindMessage (op.MessageKey) ?? throw new JournalConflictException ("The cached message no longer exists.");

					var folder = store.FindFolder (source.FolderKey) ?? throw new JournalConflictException ("The cached folder no longer exists.");
					edited[i] = SummaryIndex.PrepareFlags (op, source, folder);
				} else {
					edited[i] = summaryIndex.PrepareFlags (op);
				}

				if (!conditional)
					op.UnchangedSince = null;

				AppendIntent (next, op);

				int index = next.Operations.Count - 1;

				first = Math.Min (first, index);
				result[i] = next.Operations[index].Clone ();
			}

			if (database is OfflineImapDatabase sqlite)
				sqlite.SaveOperations (first, next.Operations);
			else
				database.Save (next);

			if (store != null) {
				deferredJournal = next.Operations;

				foreach (var item in edited)
					deferredEdits[item.Key] = item;
			} else {
				state = next;
				summaryIndex.PublishFlags (edited);
			}

			PublishChange (edited.Select (m => m.FolderKey).Distinct ());

			return result;
		}

		/// <summary>
		/// Expunge exactly one message, which must already be marked Deleted.
		/// </summary>
		/// <remarks>
		/// The operation targets the selected message rather than expunging all deleted messages in
		/// the mailbox.
		/// </remarks>
		/// <param name="message">The local source message key.</param>
		/// <returns>The journal operation describing the requested change.</returns>
		/// <exception cref="ArgumentException">
		/// <paramref name="message"/> is <see cref="Guid.Empty"/>.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The message does not exist in the current snapshot.</para>
		/// <para>-or-</para>
		/// <para>The message's folder does not exist in the current snapshot.</para>
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueExpunge (Guid message)
		{
			var operation = new OfflineImapOperation {
				Kind = OfflineImapOperationKind.Expunge,
				MessageKey = RequiredKey (message)
			};

			return Enqueue (operation);
		}

		/// <summary>
		/// Create a selectable folder. An empty parent denotes the default personal namespace root.
		/// </summary>
		/// <remarks>
		/// Subsequent operations can target the new folder by its local result key before creation
		/// is replayed.
		/// </remarks>
		/// <param name="parent">The local parent mailbox key, or <see cref="Guid.Empty"/> for the namespace root.</param>
		/// <param name="name">The new leaf name of the mailbox.</param>
		/// <param name="separator">The hierarchy separator for the mailbox.</param>
		/// <returns>The journal operation describing the requested change.</returns>
		/// <exception cref="ArgumentException">
		/// <para><paramref name="name"/> is null or empty.</para>
		/// <para>-or-</para>
		/// <para><paramref name="name"/> contains a control character.</para>
		/// <para>-or-</para>
		/// <para><paramref name="name"/> contains the hierarchy separator.</para>
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The specified parent does not exist.</para>
		/// <para>-or-</para>
		/// <para>The target folder already exists.</para>
		/// <para>-or-</para>
		/// <para>The target folder is INBOX.</para>
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueCreateFolder (Guid parent, string name, char separator = '/')
		{
			var operation = new OfflineImapOperation {
				Kind = OfflineImapOperationKind.Create,
				FolderKey = parent,
				Name = name,
				Separator = separator,
				ResultKey = Guid.NewGuid ()
			};

			return Enqueue (operation);
		}

		/// <summary>
		/// Rename a folder in place.
		/// </summary>
		/// <remarks>
		/// The local folder key stays the same when its name changes.
		/// </remarks>
		/// <param name="folder">The local mailbox key.</param>
		/// <param name="name">The new leaf name of the mailbox.</param>
		/// <param name="separator">The hierarchy separator for the mailbox.</param>
		/// <returns>The journal operation describing the requested change.</returns>
		/// <exception cref="ArgumentException">
		/// <para><paramref name="folder"/> is <see cref="Guid.Empty"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="name"/> is null or empty.</para>
		/// <para>-or-</para>
		/// <para><paramref name="name"/> contains a control character.</para>
		/// <para>-or-</para>
		/// <para><paramref name="name"/> contains the hierarchy separator.</para>
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The folder does not exist.</para>
		/// <para>-or-</para>
		/// <para>The target folder already exists.</para>
		/// <para>-or-</para>
		/// <para>The target folder is INBOX.</para>
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// Renaming INBOX is not supported.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueRenameFolder (Guid folder, string name, char separator = '/')
		{
			var operation = new OfflineImapOperation {
				Kind = OfflineImapOperationKind.Rename,
				FolderKey = RequiredKey (folder),
				Name = name,
				Separator = separator
			};

			return Enqueue (operation);
		}

		/// <summary>
		/// Delete one folder, not its children.
		/// </summary>
		/// <remarks>
		/// The deletion is queued locally. Replay checks the recorded mailbox identity before
		/// applying it remotely.
		/// </remarks>
		/// <param name="folder">The local mailbox key.</param>
		/// <returns>The journal operation describing the requested change.</returns>
		/// <exception cref="ArgumentException">
		/// <paramref name="folder"/> is <see cref="Guid.Empty"/>.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder does not exist in the current snapshot.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueDeleteFolder (Guid folder)
		{
			var operation = new OfflineImapOperation {
				Kind = OfflineImapOperationKind.Delete,
				FolderKey = RequiredKey (folder)
			};

			return Enqueue (operation);
		}

		/// <summary>
		/// Queue a folder subscription change.
		/// </summary>
		/// <remarks>
		/// The requested subscription change appears in optimistic snapshots before the server
		/// acknowledges it.
		/// </remarks>
		/// <param name="folder">The local mailbox key.</param>
		/// <param name="subscribe">Whether to subscribe rather than unsubscribe.</param>
		/// <returns>The journal operation describing the requested change.</returns>
		/// <exception cref="ArgumentException">
		/// <paramref name="folder"/> is <see cref="Guid.Empty"/>.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The folder does not exist in the current snapshot.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public OfflineImapOperation QueueSubscription (Guid folder, bool subscribe)
		{
			var operation = new OfflineImapOperation {
				Kind = subscribe ? OfflineImapOperationKind.Subscribe : OfflineImapOperationKind.Unsubscribe,
				FolderKey = RequiredKey (folder)
			};

			return Enqueue (operation);
		}

		void SetJournalStatus (OfflineImapOperationStatus status, string? error)
		{
			ChangeJournal (next => {
				next.Operations[0].Status = status;
				next.Operations[0].Error = error;
			}, replay: true);
		}

		static void CompleteOperation (OfflineImapState next, UniqueId? resultUid, uint createdValidity, string? createdId, OfflineImapDatabase.JournalChanges changes)
		{
			var op = next.Operations[0];

			CheckIdentity (next, op);

			if (op.Kind == OfflineImapOperationKind.Create) {
				if (createdValidity == 0)
					throw new JournalConflictException ("The UIDVALIDITY of the newly created mailbox is required.");
			} else if (op.ResultKey != Guid.Empty) {
				var expected = op.DestinationKey == Guid.Empty ? op.ExpectedValidity : op.DestinationValidity;

				if (!resultUid.HasValue || !resultUid.Value.IsValid || expected == 0 || resultUid.Value.Validity != expected)
					throw new JournalConflictException ("No trustworthy result UID in the expected mailbox generation. Verify the operation; do not resend it.");
			}

			ProjectOperation (next, op, resultUid?.Id ?? 0, createdValidity, changes);

			if (op.Kind == OfflineImapOperationKind.Create) {
				var folder = JournalFolder (next, op.ResultKey);

				folder.ServerId = createdId;
				folder.EncodedName = op.CreatedEncodedName;
				folder.Utf8MailboxNames = op.CreatedUtf8MailboxNames;
			}

			next.Operations.RemoveAt (0);

			// Bind dependencies only here, in the same commit that publishes their producer's result.
			foreach (var dependent in next.Operations) {
				if (op.ResultKey == Guid.Empty)
					break;

				if (op.Kind == OfflineImapOperationKind.Create) {
					if (dependent.FolderKey == op.ResultKey) {
						dependent.ExpectedValidity = createdValidity;
						dependent.ExpectedFolderId = createdId;
					}

					if (dependent.DestinationKey == op.ResultKey) {
						dependent.DestinationValidity = createdValidity;
						dependent.DestinationId = createdId;
					}
				} else if (dependent.MessageKey == op.ResultKey) {
					dependent.ExpectedUid = resultUid!.Value.Id;
				}
			}
		}

		/// <summary>
		/// Resolve the blocked head of the queue after investigating the server. Discard drops only local intent.
		/// </summary>
		/// <remarks>
		/// ConfirmApplied requires the verified destination UID (including validity) for
		/// message-producing operations or the new mailbox's UIDVALIDITY for CREATE.
		/// ConfirmNotApplied explicitly authorizes retry; it never waives the original identity or
		/// conflict checks.
		/// </remarks>
		/// <param name="key">The key of the blocked journal entry.</param>
		/// <param name="decision">The result of investigating the operation on the server.</param>
		/// <param name="resultUid">The verified result UID, including validity, for a confirmed message-producing operation.</param>
		/// <param name="createdValidity">The verified UIDVALIDITY of a confirmed mailbox creation.</param>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="decision"/> is not a valid resolution.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para><paramref name="key"/> does not identify the blocked head of the journal.</para>
		/// <para>-or-</para>
		/// <para>The confirmed result cannot be reconciled with the cached state.</para>
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public void ResolveOperation (Guid key, OfflineImapResolution decision, UniqueId? resultUid = null, uint createdValidity = 0)
		{
			gate.Wait ();

			try {
				ThrowIfDisposed ();

				var changes = new OfflineImapDatabase.JournalChanges ();

				ChangeJournal (next => {
					var op = next.Operations.FirstOrDefault ();

					if (op == null || op.Key != key || (op.Status != OfflineImapOperationStatus.Uncertain && op.Status != OfflineImapOperationStatus.Conflict))
						throw new InvalidOperationException ("Only the blocked head of the journal can be resolved.");

					switch (decision) {
					case OfflineImapResolution.Discard:
						next.Operations.RemoveAt (0);
						break;
					case OfflineImapResolution.ConfirmNotApplied:
						op.Status = OfflineImapOperationStatus.Pending;
						op.Error = null;
						break;
					case OfflineImapResolution.ConfirmApplied:
						CompleteJournalResult (next, resultUid, createdValidity, changes);
						break;
					default:
						throw new ArgumentOutOfRangeException (nameof (decision));
					}
				}, changes: changes);
			} finally {
				gate.Release ();
			}
		}

		OfflineImapDatabase? ReplayStore {
			get {
				return journalView != null ? (OfflineImapDatabase) database : pageStore;
			}
		}

		async Task<IMailFolder> CheckRemoteFolderAsync (ImapClient client, Guid key, uint expected, FolderAccess access, CancellationToken cancellationToken)
		{
			OfflineImapFolder cached;

			lock (loadLock) {
				cached = ReplayStore is OfflineImapDatabase store ? store.FindFolder (key) ?? throw new JournalConflictException ("The cached folder no longer exists.") : JournalFolder (state, key);
			}

			var remote = ResolveFolder (client, cached);

			if (expected == 0)
				throw new JournalConflictException ("Synchronize the mailbox generation before queuing operations.");

			bool refused = false;

			if (access != FolderAccess.None) {
				refused = await remote.OpenAsync (access, cancellationToken).ConfigureAwait (false) != access;
			} else if (!remote.IsOpen) {
				var items = StatusItems.UidValidity;

				if (cached.ServerId != null)
					items |= StatusItems.MailboxId;

				await remote.StatusAsync (items, cancellationToken).ConfigureAwait (false);
			}

			if (remote.UidValidity != expected || (cached.ServerId != null && remote.Id != cached.ServerId))
				throw new JournalConflictException ("The server mailbox identity or UIDVALIDITY changed.");

			if (refused)
				throw new JournalReadOnlyException ();

			return remote;
		}

		static async Task<IMessageSummary?> FetchTargetAsync (IMailFolder folder, UniqueId uid, CancellationToken cancellationToken)
		{
			var items = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags;

			if (folder.Supports (FolderFeature.ModSequences))
				items |= MessageSummaryItems.ModSeq;

			var summaries = await folder.FetchAsync (new[] { uid }, new FetchRequest (items), cancellationToken).ConfigureAwait (false);
			var target = summaries.FirstOrDefault (summary => summary.UniqueId == uid);

			if (target != null && !target.Flags.HasValue)
				throw new JournalConflictException ("Server returned the target UID without its requested flags.");

			return target;
		}

		static void Require (ImapClient client, ImapCapability capability)
		{
			if (!client.Capabilities.Contains (capability))
				throw new JournalConflictException ("Safe replay requires " + capability + ".");
		}

		// OnStarted is MailKit's last callback before queuing the mutating command; local validation/serialization failures
		// before that boundary need not be classified as uncertain.
		sealed class JournalAppend : AppendRequest
		{
			readonly Action start;

			public JournalAppend (MimeMessage message, MessageFlags flags, Action start) : base (message, flags)
			{
				this.start = start;
			}

			public override void OnStarted (IMailFolder folder)
			{
				start ();
			}
		}

		sealed class JournalReplace : ReplaceRequest
		{
			readonly Action start;

			public JournalReplace (MimeMessage message, MessageFlags flags, Action start) : base (message, flags)
			{
				this.start = start;
			}

			public override void OnStarted (IMailFolder folder)
			{
				start ();
			}
		}

		sealed class JournalCopy : CopyRequest
		{
			readonly Action start;

			public JournalCopy (IMailFolder destination, Action start) : base (destination)
			{
				this.start = start;
			}

			public override void OnStarted (IMailFolder folder, IList<UniqueId> uids)
			{
				start ();
			}
		}

		sealed class JournalMove : MoveRequest
		{
			readonly Action start;

			public JournalMove (IMailFolder destination, Action start) : base (destination)
			{
				this.start = start;
			}

			public override void OnStarted (IMailFolder folder, IList<UniqueId> uids)
			{
				start ();
			}
		}

		sealed class JournalStore : StoreFlagsRequest
		{
			readonly Action<IList<UniqueId>, IList<UniqueId>> complete;
			readonly Action<IList<UniqueId>> start;

			public JournalStore (StoreAction action, OfflineImapOperation op, Action<IList<UniqueId>> start,
				Action<IList<UniqueId>, IList<UniqueId>> complete) : base (action, op.Flags, op.Keywords)
			{
				this.start = start;
				this.complete = complete;
			}

			public override void OnStarted (IMailFolder folder, IList<UniqueId> uids)
			{
				start (uids);
			}

			public override void OnCompleted (IMailFolder folder, IList<UniqueId> uids, IList<UniqueId> unmodified)
			{
				complete (uids, unmodified);
			}
		}

		sealed class JournalExpunge : ExpungeRequest
		{
			readonly Action start;

			public JournalExpunge (Action start)
			{
				this.start = start;
			}

			public override void OnStarted (IMailFolder folder, IList<UniqueId> uids)
			{
				start ();
			}
		}

		void StartReplay (OfflineImapOperation op, IMailFolder folder, IMailFolder? destination, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			if ((op.FolderKey != Guid.Empty && folder.UidValidity != op.ExpectedValidity) ||
				(destination != null && destination.UidValidity != op.DestinationValidity))
				throw new JournalConflictException ("Mailbox generation changed during preflight.");

			SetJournalStatus (OfflineImapOperationStatus.InFlight, null);
		}

		void SetFlagBatchStatus (HashSet<Guid> keys, OfflineImapOperationStatus status, string? error, OfflineImapOperation[] candidates)
		{
			ChangeJournal (next => {
				foreach (var entry in next.Operations.Where (entry => keys.Contains (entry.Key))) {
					entry.Status = status;
					entry.Error = error;
				}
			}, messages: candidates.Where (op => keys.Contains (op.Key)).Select (op => op.MessageKey), replay: true);
		}

		async Task ReplayFlagsAsync (IMailFolder folder, OfflineImapOperation op, CancellationToken cancellationToken, Action<IMailFolder>? confirmed)
		{
			if ((op.Flags & ~folder.PermanentFlags) != 0)
				throw new JournalConflictException ("The requested system flags cannot be permanently changed on this mailbox.");

			if ((folder.PermanentFlags & MessageFlags.UserDefined) == 0 && op.Keywords.Any (keyword => !folder.PermanentKeywords.Contains (keyword)))
				throw new JournalConflictException ("The requested keywords cannot be permanently changed on this mailbox.");

			if (op.UnchangedSince.HasValue && !folder.Supports (FolderFeature.ModSequences))
				throw new JournalConflictException ("Cannot enforce UNCHANGEDSINCE.");

			var keywords = new HashSet<string> (op.Keywords, StringComparer.OrdinalIgnoreCase);
			var uids = new List<UniqueId> ();
			var keys = new Dictionary<uint, Guid> ();

			OfflineImapOperation[] candidates;

			lock (loadLock)
				candidates = (ReplayStore != null ? deferredJournal : state.Operations).Take (WorkerFetchBatchSize).ToArray ();

			foreach (var entry in candidates) {
				if (entry.Status != OfflineImapOperationStatus.Pending || entry.Kind != op.Kind || entry.FolderKey != op.FolderKey ||
					entry.ExpectedValidity != op.ExpectedValidity || entry.ExpectedFolderId != op.ExpectedFolderId ||
					entry.UnchangedSince != op.UnchangedSince || entry.Flags != op.Flags || !keywords.SetEquals (entry.Keywords) ||
					entry.ExpectedUid == 0 || keys.ContainsKey (entry.ExpectedUid))
					break;

				try {
					// Deferred intents were checked at enqueue or reopen; a baseline change promotes the cache.
					CheckReplayIdentity (entry);
				} catch (JournalConflictException) when (uids.Count > 0) {
					break;
				}

				uids.Add (new UniqueId (op.ExpectedValidity, entry.ExpectedUid));
				keys.Add (entry.ExpectedUid, entry.Key);
			}

			if (uids.Count == 0)
				throw new JournalConflictException ("The source UID was not resolved.");

			var action = op.Kind == OfflineImapOperationKind.SetFlags ? StoreAction.Set :
				op.Kind == OfflineImapOperationKind.AddFlags ? StoreAction.Add : StoreAction.Remove;
			var active = new HashSet<Guid> ();
			var request = new JournalStore (action, op, chunk => {
				cancellationToken.ThrowIfCancellationRequested ();

				if (folder.UidValidity != op.ExpectedValidity)
					throw new JournalConflictException ("Mailbox generation changed during preflight.");

				active.UnionWith (chunk.Select (uid => keys[uid.Id]));
				SetFlagBatchStatus (active, OfflineImapOperationStatus.InFlight, null, candidates);
			}, (chunk, unmodified) => {
				if (folder.UidValidity != op.ExpectedValidity)
					throw new JournalConflictException ("Mailbox generation changed during STORE.");

				var changes = new OfflineImapDatabase.JournalChanges ();

				ChangeJournal (next => {
					var completed = new HashSet<Guid> ();

					foreach (var entry in next.Operations.Where (entry => active.Contains (entry.Key))) {
						if (unmodified.Contains (new UniqueId (entry.ExpectedUid))) {
							entry.Status = OfflineImapOperationStatus.Conflict;
							entry.Error = "UNCHANGEDSINCE rejected this flag change.";
						} else {
							var message = JournalMessage (next, entry.MessageKey);

							ProjectFlags (message, entry);
							changes.Messages.Add (message);
							completed.Add (entry.Key);
						}
					}

					next.Operations.RemoveAll (entry => completed.Contains (entry.Key));
				}, messages: candidates.Where (entry => active.Contains (entry.Key)).Select (entry => entry.MessageKey), changes: changes, replay: true);

				active.Clear ();

				if (changes.Messages.Count != 0)
					confirmed?.Invoke (folder);

				if (unmodified.Count > 0)
					throw new FlagBatchBlockedException ();
			}) {
				UnchangedSince = op.UnchangedSince,
				Silent = true
			};

			if (action != StoreAction.Set && op.Flags == MessageFlags.None && keywords.Count == 0) {
				// MailKit issues no STORE (and no callbacks) for an empty delta.
				ChangeJournal (next => next.Operations.RemoveRange (0, uids.Count));
				return;
			}

			try {
				await folder.StoreAsync (uids, request, cancellationToken).ConfigureAwait (false);
			} catch (FlagBatchBlockedException) {
				// The conflicting entries are durable; do not send another wire chunk.
			} catch (ImapCommandException ex) when (active.Count > 0) {
				SetFlagBatchStatus (active, OfflineImapOperationStatus.Conflict, ex.Message, candidates);
			}
		}

		sealed class FlagBatchBlockedException : Exception
		{
			public FlagBatchBlockedException ()
			{
			}
		}

		void CheckReplayIdentity (OfflineImapOperation op)
		{
			lock (loadLock) {
				var baseline = journalBaseline ?? (ReplayStore is OfflineImapDatabase store
					? store.LoadJournalScope (new[] { op }, Array.Empty<Guid> (), Array.Empty<Guid> ()) : state);
				CheckIdentity (baseline, op);
			}
		}

		void CompleteJournalResult (OfflineImapState next, UniqueId? resultUid, uint validity, OfflineImapDatabase.JournalChanges changes, string? id = null)
		{
			var op = next.Operations[0];
			var target = op.DestinationKey == Guid.Empty ? op.FolderKey : op.DestinationKey;

			if (ReplayStore is OfflineImapDatabase store && resultUid.HasValue && resultUid.Value.IsValid &&
				store.GetPageMessages (target, new[] { resultUid.Value }).Count != 0)
				throw new JournalConflictException ("Result UID already belongs to a cached message. Reconcile by sync and discard the journal entry.");

			CompleteOperation (next, resultUid, validity, id, changes);
		}

		async Task ReplayHeadAsync (ImapClient client, OfflineImapOperation op, CancellationToken cancellationToken, Action<IMailFolder>? confirmed)
		{
			CheckReplayIdentity (op);

			IMailFolder? destination = null;

			if (op.DestinationKey != Guid.Empty)
				destination = await CheckRemoteFolderAsync (client, op.DestinationKey, op.DestinationValidity, FolderAccess.None, cancellationToken).ConfigureAwait (false);

			var access = op.MessageKey == Guid.Empty ? FolderAccess.None : op.Kind == OfflineImapOperationKind.Copy ? FolderAccess.ReadOnly : FolderAccess.ReadWrite;
			IMailFolder folder;

			if (op.FolderKey == Guid.Empty && op.Kind == OfflineImapOperationKind.Create) {
				if (client.PersonalNamespaces.Count == 0 || client.PersonalNamespaces[0].Path.Length != 0)
					throw new JournalConflictException ("The default namespace has no empty root; use an explicit parent.");

				folder = client.GetFolder (client.PersonalNamespaces[0]);
			} else {
				folder = await CheckRemoteFolderAsync (client, op.FolderKey, op.ExpectedValidity, access, cancellationToken).ConfigureAwait (false);
			}

			if (op.Kind == OfflineImapOperationKind.AddFlags || op.Kind == OfflineImapOperationKind.RemoveFlags || op.Kind == OfflineImapOperationKind.SetFlags) {
				await ReplayFlagsAsync (folder, op, cancellationToken, confirmed).ConfigureAwait (false);
				return;
			}

			UniqueId uid = UniqueId.Invalid;
			IMessageSummary? current = null;

			if (op.MessageKey != Guid.Empty) {
				if (op.ExpectedUid == 0)
					throw new JournalConflictException ("The source UID was not resolved.");

				uid = new UniqueId (op.ExpectedValidity, op.ExpectedUid);
				current = await FetchTargetAsync (folder, uid, cancellationToken).ConfigureAwait (false);

				if (current == null)
					throw new JournalConflictException ("The source UID no longer exists or its flags are unknown.");
			}

			Action start = () => StartReplay (op, folder, destination, cancellationToken);
			IMailFolder? created = null;
			UniqueId? resultUid = null;

			switch (op.Kind) {
			case OfflineImapOperationKind.Append:
			case OfflineImapOperationKind.Replace:
				if (op.Kind == OfflineImapOperationKind.Replace) {
					Require (client, ImapCapability.Replace);

					if ((current!.Flags & MessageFlags.Draft) == 0 || (op.UnchangedSince.HasValue && current.ModSeq != op.UnchangedSince))
						throw new JournalConflictException ("The draft changed or is no longer a draft.");
				}

				using (var stream = OpenContent (op.ResultKey)) {
					using (var message = await MimeMessage.LoadAsync (stream, cancellationToken).ConfigureAwait (false)) {
						if (op.Kind == OfflineImapOperationKind.Replace)
							resultUid = await folder.ReplaceAsync (uid, new JournalReplace (message, op.Flags, start), cancellationToken).ConfigureAwait (false);
						else
							resultUid = await folder.AppendAsync (new JournalAppend (message, op.Flags, start), cancellationToken).ConfigureAwait (false);
					}
				}
				break;
			case OfflineImapOperationKind.Move:
			case OfflineImapOperationKind.Copy:
				Require (client, ImapCapability.UidPlus); // MailKit's non-UIDPLUS fallback uses sequence numbers.

				if (op.Kind == OfflineImapOperationKind.Move)
					Require (client, ImapCapability.Move);

				var map = op.Kind == OfflineImapOperationKind.Move
					? await folder.MoveToAsync (new[] { uid }, new JournalMove (destination!, start), cancellationToken).ConfigureAwait (false)
					: await folder.CopyToAsync (new[] { uid }, new JournalCopy (destination!, start), cancellationToken).ConfigureAwait (false);

				if (map.TryGetValue (uid, out var mapped))
					resultUid = mapped;
				break;
			case OfflineImapOperationKind.Expunge:
				Require (client, ImapCapability.UidPlus);

				if ((current!.Flags & MessageFlags.Deleted) == 0)
					throw new JournalConflictException ("Only a message marked Deleted can be expunged.");

				await folder.ExpungeAsync (new[] { uid }, new JournalExpunge (start), cancellationToken).ConfigureAwait (false);

				if (await FetchTargetAsync (folder, uid, cancellationToken).ConfigureAwait (false) != null)
					throw new JournalConflictException ("The server did not expunge the specified UID.");
				break;
			case OfflineImapOperationKind.Create:
			case OfflineImapOperationKind.Rename:
				if (folder.DirectorySeparator != op.Separator)
					throw new JournalConflictException ("Folder hierarchy separator mismatch.");

				// CreateAsync and RenameAsync construct the target path from the parent's FullName.
				var targetParent = (ImapFolder?) (op.Kind == OfflineImapOperationKind.Create ? folder : folder.ParentFolder);

				if (targetParent != null && targetParent.Engine.EncodeMailboxName (targetParent.FullName) != targetParent.EncodedName)
					throw new JournalConflictException ("Cannot safely encode the destination parent mailbox.");

				if (op.Kind == OfflineImapOperationKind.Create) {
					start ();

					created = await folder.CreateAsync (op.Name, true, cancellationToken).ConfigureAwait (false);

					if (created == null || created.FullName != ChildPath (folder.FullName, op.Name, op.Separator))
						throw new JournalConflictException ("Cannot identify the newly created mailbox.");

					// CreateAsync also returns the existing mailbox on tagged NO [ALREADYEXISTS].
					// Only a MAILBOXID returned by CREATE proves that this is our new mailbox.
					var createdId = created.Id;

					if (createdId == null) {
						ChangeJournal (observed => {
							observed.Operations[0].CreatedEncodedName = ((ImapFolder) created).EncodedName;
							observed.Operations[0].CreatedUtf8MailboxNames = client.Utf8MailboxNames;
						});

						throw new JournalConflictException ("CREATE returned no new MAILBOXID; confirm the mailbox and its UIDVALIDITY before binding dependencies.");
					}

					await created.StatusAsync (StatusItems.UidValidity | StatusItems.MailboxId, cancellationToken).ConfigureAwait (false);

					if (createdId != created.Id)
						throw new JournalConflictException ("The created mailbox was replaced.");
				} else {
					var parent = folder.ParentFolder ?? throw new JournalConflictException ("Cannot rename namespace root.");

					start ();

					await folder.RenameAsync (parent, op.Name, cancellationToken).ConfigureAwait (false);
				}
				break;
			case OfflineImapOperationKind.Delete:
				start ();
				await folder.DeleteAsync (cancellationToken).ConfigureAwait (false);
				break;
			case OfflineImapOperationKind.Subscribe:
			case OfflineImapOperationKind.Unsubscribe:
				start ();
				if (op.Kind == OfflineImapOperationKind.Subscribe)
					await folder.SubscribeAsync (cancellationToken).ConfigureAwait (false);
				else
					await folder.UnsubscribeAsync (cancellationToken).ConfigureAwait (false);
				break;
			default:
				throw new JournalConflictException ("Unknown journal operation.");
			}

			var changes = new OfflineImapDatabase.JournalChanges ();

			ChangeJournal (next => {
				if (created != null) {
					next.Operations[0].CreatedEncodedName = ((ImapFolder) created).EncodedName;
					next.Operations[0].CreatedUtf8MailboxNames = client.Utf8MailboxNames;
				}

				CompleteJournalResult (next, resultUid, created?.UidValidity ?? 0, changes, created?.Id);
			}, changes: changes, replay: true);
		}

		/// <summary>
		/// Replay FIFO until drained or blocked. The caller must exclusively own the authenticated connection
		/// to the correct account for the duration. Inspect the journal for a Conflict or Uncertain head.
		/// </summary>
		/// <remarks>
		/// Replay uses the supplied authenticated connection exclusively. A failed precondition
		/// is recorded as a conflict. If a command was in flight, its outcome is recorded as
		/// uncertain. In either case replay stops; inspect the first journal entry for the
		/// reason. Cancellation still propagates to the caller.
		/// </remarks>
		/// <param name="client">An authenticated IMAP client for this account.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>A task representing replay of eligible journal entries.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The client is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// An IMAP protocol error occurred.
		/// </exception>
		/// <exception cref="IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the account cache was denied.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The default SQLite store could not save the account state.
		/// </exception>
		public Task ReplayAsync (ImapClient client, CancellationToken cancellationToken = default)
		{
			return ReplayAsync (client, false, cancellationToken);
		}

		/// <summary>
		/// Replays consecutive add/remove flag intents at the head of the journal.
		/// </summary>
		/// <remarks>
		/// A read-only selection discards pending deltas for that mailbox generation without
		/// changing the cached baseline. An interrupted STORE is checked against the server
		/// before retry. A missing cached target is skipped only if the server confirms
		/// its UID is absent from the original mailbox generation. Other operation kinds
		/// and unresolved conflicts remain at the head;
		/// check <see cref="HasJournalEntries"/> before reporting synchronization complete.
		/// </remarks>
		/// <param name="client">An authenticated connection to the same account.</param>
		/// <param name="cancellationToken">Cancels replay without discarding pending work.</param>
		/// <returns>The number of flag edits discarded because write access was refused.</returns>
		/// <exception cref="ArgumentNullException">
		/// The client is null.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The client is not authenticated.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Replay was canceled.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The offline account or client was disposed.
		/// </exception>
		/// <exception cref="IOException">
		/// The cache could not be accessed or the connection failed.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// A journal transaction failed.
		/// </exception>
		public Task<int> ReplayFlagChangesAsync (ImapClient client, CancellationToken cancellationToken = default)
		{
			return ReplayAsync (client, false, cancellationToken, true);
		}

		/// <summary>
		/// Replays flag deltas and reports mailboxes whose changes the server confirmed.
		/// </summary>
		/// <remarks>
		/// The callback is awaited between batches, after confirmed edits have been committed
		/// locally. It may read mailbox status on the supplied session but must not reenter
		/// journal operations. Its failure does not undo an acknowledged STORE. A denied
		/// or uncertain change is not reported until its effect has been verified.
		/// A missing cached target verified absent on the server is skipped without a callback.
		/// </remarks>
		/// <param name="client">Authenticated client for this cache.</param>
		/// <param name="batchConfirmed">Callback receiving the mailbox of a confirmed flag batch.</param>
		/// <param name="cancellationToken">Cancellation for replay.</param>
		/// <returns>The number of edits discarded because write access was refused.</returns>
		/// <exception cref="ArgumentNullException">
		/// The client or callback is null.
		/// </exception>
		public Task<int> ReplayFlagChangesAsync (ImapClient client, Func<IMailFolder, Task> batchConfirmed, CancellationToken cancellationToken)
		{
			if (batchConfirmed == null)
				throw new ArgumentNullException (nameof (batchConfirmed));

			return ReplayAsync (client, false, cancellationToken, true, batchConfirmed);
		}

		/// <summary>
		/// Replays flag changes until the journal is blocked, exhausted, or asked to yield the connection.
		/// </summary>
		/// <remarks>
		/// The yield check runs between batches, outside any in-flight STORE. If it returns true,
		/// replay returns normally and remaining edits stay queued. Start foreground cache or IMAP
		/// work only after this task returns, not from either callback. A missing cached
		/// target verified absent on the server is skipped without a confirmation callback.
		/// </remarks>
		/// <param name="client">Authenticated client for this cache.</param>
		/// <param name="batchConfirmed">Observer of each durably confirmed batch.</param>
		/// <param name="shouldYield">Whether to leave the next batch for a later replay.</param>
		/// <param name="cancellationToken">Cancellation for replay.</param>
		/// <returns>The number of edits discarded because write access was refused.</returns>
		/// <exception cref="ArgumentNullException">
		/// The client or either callback is null.
		/// </exception>
		public Task<int> ReplayFlagChangesAsync (ImapClient client, Func<IMailFolder, Task> batchConfirmed, Func<bool> shouldYield, CancellationToken cancellationToken)
		{
			if (batchConfirmed == null)
				throw new ArgumentNullException (nameof (batchConfirmed));

			if (shouldYield == null)
				throw new ArgumentNullException (nameof (shouldYield));

			return ReplayAsync (client, false, cancellationToken, true, batchConfirmed, shouldYield);
		}

		static bool IsFlagDelta (OfflineImapOperation operation)
		{
			return operation.Kind == OfflineImapOperationKind.AddFlags || operation.Kind == OfflineImapOperationKind.RemoveFlags;
		}

		int DiscardReadOnlyDeltas (OfflineImapOperation head)
		{
			OfflineImapOperation[] batch;

			lock (loadLock) {
				batch = (ReplayStore != null ? deferredJournal : state.Operations).Take (WorkerFetchBatchSize)
					.TakeWhile (op => IsFlagDelta (op) && op.Status == OfflineImapOperationStatus.Pending &&
						op.FolderKey == head.FolderKey && op.ExpectedValidity == head.ExpectedValidity && op.ExpectedFolderId == head.ExpectedFolderId).ToArray ();
			}

			var keys = new HashSet<Guid> (batch.Select (op => op.Key));

			ChangeJournal (next => next.Operations.RemoveAll (op => keys.Contains (op.Key)), messages: batch.Select (op => op.MessageKey), replay: true);

			return batch.Length;
		}

		bool IsMissingFlagTarget (OfflineImapOperation head)
		{
			if (head.ExpectedUid == 0 || head.ExpectedValidity == 0 || head.FolderKey == Guid.Empty || head.MessageKey == Guid.Empty)
				return false;

			lock (loadLock) {
				// A successfully projected SQLite flag journal has already resolved every key.
				var baseline = ReplayStore != null ? journalBaseline : state;

				if (baseline == null || baseline.Messages.Exists (message => message.Key == head.MessageKey))
					return false;

				CheckFolderIdentity (baseline, head.FolderKey, head.ExpectedValidity, head.ExpectedFolderId);
				return true;
			}
		}

		async Task VerifyFlagDeltaAsync (ImapClient client, OfflineImapOperation head, bool missing, CancellationToken cancellationToken, Action<IMailFolder>? confirmed)
		{
			if (!missing)
				CheckReplayIdentity (head);

			var folder = await CheckRemoteFolderAsync (client, head.FolderKey, head.ExpectedValidity, FolderAccess.ReadOnly, cancellationToken).ConfigureAwait (false);
			var current = await FetchTargetAsync (folder, new UniqueId (head.ExpectedValidity, head.ExpectedUid), cancellationToken).ConfigureAwait (false);

			if (missing) {
				if (current != null || folder.UidValidity != head.ExpectedValidity)
					throw new JournalConflictException ("The missing cached message could not be verified as expunged.");

				cancellationToken.ThrowIfCancellationRequested ();

				ChangeJournal (next => next.Operations.RemoveAt (0), replay: true);
				return;
			}

			if (current == null || folder.UidValidity != head.ExpectedValidity)
				throw new JournalConflictException ("The interrupted flag change no longer has a verified target.");

			bool add = head.Kind == OfflineImapOperationKind.AddFlags;
			var keywords = new HashSet<string> (current.Keywords ?? Enumerable.Empty<string> (), StringComparer.OrdinalIgnoreCase);
			bool matches = (current.Flags!.Value & head.Flags) == (add ? head.Flags : MessageFlags.None) &&
				head.Keywords.All (keyword => keywords.Contains (keyword) == add);
			var changes = new OfflineImapDatabase.JournalChanges ();

			ChangeJournal (next => {
				var message = JournalMessage (next, head.MessageKey);
				message.Flags = current.Flags.Value;
				message.Keywords = keywords.ToList ();
				message.Fields |= MessageSummaryItems.Flags;
				message.ModSeq = current.ModSeq;
				changes.Messages.Add (message);

				if (matches) {
					next.Operations.RemoveAt (0);
				} else {
					next.Operations[0].Status = OfflineImapOperationStatus.Pending;
					next.Operations[0].Error = null;
				}
			}, messages: new[] { head.MessageKey }, changes: changes, replay: true);

			if (matches)
				confirmed?.Invoke (folder);
		}

		async Task<int> ReplayAsync (ImapClient client, bool yieldToReader, CancellationToken cancellationToken, bool flagDeltasOnly = false,
			Func<IMailFolder, Task>? batchConfirmed = null, Func<bool>? shouldYield = null)
		{
			if (client == null)
				throw new ArgumentNullException (nameof (client));

			if (!client.IsAuthenticated)
				throw new InvalidOperationException ("An authenticated connection to the account is required.");

			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				ThrowIfDisposed ();

				lock (loadLock)
					EnsureJournalStore ();

				int rejected = 0;

				while (HasJournalEntries) {
					if (shouldYield?.Invoke () == true)
						break;

					OfflineImapOperation head;

					lock (loadLock)
						head = (ReplayStore != null ? deferredJournal : state.Operations)[0];

					if (flagDeltasOnly && !IsFlagDelta (head))
						break;

					cancellationToken.ThrowIfCancellationRequested ();

					IMailFolder? acknowledged = null;
					Action<IMailFolder>? confirmed = batchConfirmed == null ? null : folder => acknowledged = folder;
					bool verify = flagDeltasOnly && head.Status == OfflineImapOperationStatus.Uncertain;

					try {
						bool missing = flagDeltasOnly && IsMissingFlagTarget (head);

						verify |= missing;

						if (verify)
							await VerifyFlagDeltaAsync (client, head, missing, cancellationToken, confirmed).ConfigureAwait (false);
						else if (head.Status == OfflineImapOperationStatus.Pending)
							await ReplayHeadAsync (client, head, cancellationToken, confirmed).ConfigureAwait (false);
						else
							break;
					} catch (JournalReadOnlyException) when (flagDeltasOnly && !verify) {
						rejected += DiscardReadOnlyDeltas (head);
					} catch (Exception ex) {
						bool inFlight;

						lock (loadLock)
							inFlight = (ReplayStore != null ? deferredJournal : state.Operations).Any (op => op.Status == OfflineImapOperationStatus.InFlight);

						if (inFlight) {
							ChangeJournal (next => {
								foreach (var entry in next.Operations.Where (op => op.Status == OfflineImapOperationStatus.InFlight)) {
									entry.Status = OfflineImapOperationStatus.Uncertain;
									entry.Error = ex.Message;
								}
							});
						} else if (ex is JournalConflictException || ex is FolderIdentityException || ex is FolderNotFoundException || ex is ImapCommandException ||
							ex is NotSupportedException || ex is FileNotFoundException || ex is FormatException) {
							SetJournalStatus (OfflineImapOperationStatus.Conflict, ex.Message);
						} else {
							throw;
						}

						if (ex is OperationCanceledException)
							throw;

						break;
					}

					if (acknowledged != null)
						await batchConfirmed! (acknowledged).ConfigureAwait (false);

					// Never interrupt an in-flight mutation. Its result (including any
					// dependent UID binding) is durable before yielding the connection.
					if (yieldToReader && GetContentSignal ().IsCompleted)
						break;
				}

				return rejected;
			} finally {
				gate.Release ();
			}
		}
	}
}
