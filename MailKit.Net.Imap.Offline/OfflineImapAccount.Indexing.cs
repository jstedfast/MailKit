//
// OfflineImapAccount.Indexing.cs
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
using System.Threading;
using System.Collections.Generic;

using MimeKit;
using ContentIndex = MailKit.Net.Imap.Offline.OfflineImapDatabase.ContentIndex;

namespace MailKit.Net.Imap.Offline {
	public sealed partial class OfflineImapAccount
	{
		/// <summary>
		/// Tracks a background pass over one account's cached originals and text parts.
		/// </summary>
		/// <remarks>
		/// Attach the same instance before using each successive handle to this cache. Run one
		/// batch at a time off the UI thread, yielding between batches. No IMAP client is used.
		/// Uncommitted preview bytes are disposable; a new pass discovers files already on disk.
		/// </remarks>
		public sealed class ContentIndexer : IDisposable
		{
			readonly Queue<(Guid Key, string Section, string Subtype, string? Charset, byte[] Bytes)> previews = new Queue<(Guid, string, string, string?, byte[])> ();
			readonly Queue<string> references = new Queue<string> ();
			(string Path, string AccountId)? identity;
			IEnumerator<string>? existing;
			bool scan = true;
			bool disposed;

			/// <summary>
			/// Enables collection of complete fallback preview bodies and newly cached files.
			/// </summary>
			/// <remarks>
			/// Attach before fetching messages. Custom metadata stores and protected caches are skipped.
			/// The caller retains ownership of the account and this indexer.
			/// </remarks>
			/// <param name="account">An open handle to the same account directory on each call.</param>
			/// <exception cref="ArgumentNullException">
			/// The account is null.
			/// </exception>
			/// <exception cref="InvalidOperationException">
			/// The indexer belongs to another cache or the account already has a different indexer.
			/// </exception>
			/// <exception cref="ObjectDisposedException">
			/// The account or indexer is disposed.
			/// </exception>
			public void Attach (OfflineImapAccount account)
			{
				if (account == null)
					throw new ArgumentNullException (nameof (account));

				if (disposed)
					throw new ObjectDisposedException (nameof (ContentIndexer));

				account.ThrowIfDisposed ();

				if ((identity.HasValue && identity.Value != account.StoreIdentity) ||
					(account.contentIndexer != null && account.contentIndexer != this))
					throw new InvalidOperationException ("A content indexer belongs to a single account cache.");

				identity = account.StoreIdentity;

				if (account.protector == null && account.database is OfflineImapDatabase { SupportsContentIndex: true })
					account.contentIndexer = this;
				else
					scan = false;
			}

			/// <summary>
			/// Gets whether another batch may be needed, including the initial disk scan.
			/// </summary>
			public bool HasPendingWork {
				get {
					lock (references)
						return !disposed && (scan || existing != null || previews.Count > 0 || references.Count > 0);
				}
			}

			/// <summary>
			/// Schedules a durable cache file, falling back to a disk pass if the queue fills.
			/// </summary>
			internal void QueueReference (string path)
			{
				lock (references) {
					if (disposed)
						return;

					if (references.Count < 1024)
						references.Enqueue (path);
					else
						scan = true;
				}
			}

			/// <summary>
			/// Keeps at most two background pages of verified text without delaying a preview fetch for disk writes.
			/// </summary>
			internal void QueuePreview (Guid key, BodyPartText body, byte[] bytes)
			{
				lock (references) {
					if (!disposed && previews.Count < WorkerFetchBatchSize * 2)
						previews.Enqueue ((key, GetSection (body), body.ContentType.MediaSubtype, body.ContentType.Charset, bytes));
				}
			}

			string? SavePreview (OfflineImapAccount account, CancellationToken cancellationToken)
			{
				(Guid Key, string Section, string Subtype, string? Charset, byte[] Bytes) item;

				lock (references) {
					if (previews.Count == 0)
						return null;
				}

				if (!account.gate.Wait (0, cancellationToken))
					return null;

				try {
					lock (references)
						item = previews.Dequeue ();

					var message = account.GetCachedMembership (item.Key);

					if (message?.BodyStructure == null || File.Exists (account.ContentPath (item.Key)))
						return null;

					var key = message.PartCacheKey == Guid.Empty ? item.Key : message.PartCacheKey;
					var path = account.PartReferencePath (key, "preview." + item.Section);

					if (File.Exists (path) || File.Exists (account.PartReferencePath (key, item.Section)))
						return null;

					// BODY.PEEK did not include the MIME headers. Keep a search-only entity, never a
					// substitute for the original part. Base64 preserves the decoded octets across platforms.
					using var text = new TextPart (item.Subtype);
					using var buffer = new MemoryStream ();

					if (!string.IsNullOrEmpty (item.Charset))
						text.ContentType.Charset = item.Charset;

					text.Content = new MimeContent (new MemoryStream (item.Bytes, false));
					text.ContentTransferEncoding = ContentEncoding.Base64;
					text.WriteTo (buffer, cancellationToken);
					buffer.Position = 0;
					account.CacheContent (path, buffer, preview: true);

					return path;
				} finally {
					account.gate.Release ();
				}
			}

			string? NextReference (OfflineImapAccount account)
			{
				lock (references) {
					if (references.Count > 0)
						return references.Dequeue ();

					if (existing == null) {
						if (!scan)
							return null;

						scan = false;
						existing = Directory.EnumerateFiles (account.bodies, "*.ref")
							.Concat (Directory.EnumerateFiles (account.bodies, "*.auto"))
							.Concat (Directory.EnumerateFiles (account.bodies, "*.part")).GetEnumerator ();
					}
				}

				if (existing.MoveNext ())
					return existing.Current;

				existing.Dispose ();
				existing = null;
				return null;
			}

			static void IndexReference (OfflineImapAccount account, ContentIndex index, string reference, CancellationToken cancellationToken)
			{
				var blob = account.BlobPath (reference);
				bool section = reference.EndsWith (".part", StringComparison.Ordinal);

				if (index.IsIndexed (blob, section))
					return;

				using var stream = account.OpenBlob (blob);

				if (section) {
					using var entity = MimeEntity.Load (stream, MimeContentStorage.Source, cancellationToken);

					if (entity is TextPart text && !text.IsAttachment)
						index.Add (blob, null, text.Text);
				} else {
					using var message = MimeMessage.Load (stream, MimeContentStorage.Source, cancellationToken);

					IndexOriginal (index, blob, message, cancellationToken);
				}
			}

			/// <summary>
			/// Saves pending complete preview sections and indexes a bounded batch of cached content.
			/// </summary>
			/// <remarks>
			/// The caller must keep the attached account open during the batch. Previously committed
			/// batches survive cancellation. Missing or unreadable files remain eligible on a later pass.
			/// </remarks>
			/// <param name="account">An open handle previously passed to <see cref="Attach"/>.</param>
			/// <param name="cancellationToken">Stops reading or publishing a batch.</param>
			/// <exception cref="ArgumentNullException">
			/// The account is null.
			/// </exception>
			/// <exception cref="InvalidOperationException">
			/// The account has not been attached to this indexer.
			/// </exception>
			/// <exception cref="ObjectDisposedException">
			/// The account or indexer is disposed.
			/// </exception>
			/// <exception cref="OperationCanceledException">
			/// Cancellation was requested.
			/// </exception>
			/// <exception cref="IOException">
			/// The cache directory could not be read.
			/// </exception>
			/// <exception cref="UnauthorizedAccessException">
			/// Access to the cache directory was denied.
			/// </exception>
			/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
			/// The index could not be read or updated.
			/// </exception>
			public void ProcessBatch (OfflineImapAccount account, CancellationToken cancellationToken = default)
			{
				if (account == null)
					throw new ArgumentNullException (nameof (account));

				if (disposed)
					throw new ObjectDisposedException (nameof (ContentIndexer));

				if (identity != account.StoreIdentity)
					throw new InvalidOperationException ("Attach the account before indexing.");

				account.ThrowIfDisposed ();
				cancellationToken.ThrowIfCancellationRequested ();

				using var index = account.OpenContentIndex (SearchContent.Parts, cancellationToken);

				if (index == null)
					return;

				if (account.contentIndexer != this)
					throw new InvalidOperationException ("Attach the account before indexing.");

				var timer = Stopwatch.StartNew ();

				for (int i = 0; i < 64 && (i == 0 || timer.ElapsedMilliseconds < 50); i++) {
					cancellationToken.ThrowIfCancellationRequested ();

					try {
						var path = SavePreview (account, cancellationToken) ?? NextReference (account);

						if (path == null)
							break;

						IndexReference (account, index, path, cancellationToken);
					} catch (FileNotFoundException) {
						// A trim may have evicted the blob or reference during this pass.
					} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) {
						Trace.TraceWarning ("IMAP cache content not indexed ({0}).", ex.GetType ().Name);
					}
				}

				index.Flush ();
			}

			/// <summary>
			/// Releases the directory cursor and discards queued previews after the worker has stopped.
			/// </summary>
			public void Dispose ()
			{
				lock (references) {
					disposed = true;
					existing?.Dispose ();
					previews.Clear ();
					references.Clear ();
				}
			}
		}
	}
}
