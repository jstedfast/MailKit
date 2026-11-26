//
// OfflineImapQuerySnapshot.cs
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
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// Specifies how to order query results when the server does not support SORT.
	/// </summary>
	/// <remarks>
	/// Mailbox index order does not require SORT or a fallback.
	/// </remarks>
	public enum OfflineImapSortFallback
	{
		/// <summary>
		/// Fail rather than fetch metadata to sort the matching messages.
		/// </summary>
		None,

		/// <summary>
		/// Fetch the required metadata for the matching messages and sort them locally.
		/// </summary>
		FetchMetadata
	}

	/// <summary>
	/// A message returned from a query snapshot.
	/// </summary>
	/// <remarks>
	/// The position is fixed when the snapshot is created, but the summary is refreshed when the page is read.
	/// </remarks>
	public sealed class OfflineImapQueryRow
	{
		/// <summary>
		/// Get the position of the message in the snapshot.
		/// </summary>
		/// <remarks>
		/// This is not a mailbox sequence index or an offset within the page.
		/// </remarks>
		/// <value>The zero-based position in the complete query result.</value>
		public int ResultIndex { get; }

		/// <summary>
		/// Get the message summary.
		/// </summary>
		/// <remarks>
		/// Changes to the summary do not change the message's position in this snapshot.
		/// </remarks>
		/// <value>The summary refreshed during the page read.</value>
		public OfflineImapMessageSummary Summary { get; }

		internal OfflineImapQueryRow (int index, OfflineImapMessageSummary summary)
		{
			ResultIndex = index;
			Summary = summary;
		}
	}

	/// <summary>
	/// A range of rows read from a query snapshot.
	/// </summary>
	/// <remarks>
	/// A page may contain fewer rows than requested if messages have been expunged
	/// or the requested range extends beyond the end of the snapshot.
	/// </remarks>
	public sealed class OfflineImapQueryPage
	{
		/// <summary>
		/// Get the rows in snapshot order.
		/// </summary>
		/// <remarks>
		/// Use <see cref="OfflineImapQueryRow.ResultIndex"/> to locate each row.
		/// Expunged messages are omitted without shifting the remaining positions.
		/// </remarks>
		/// <value>A read-only list of the surviving rows in the requested range.</value>
		public IReadOnlyList<OfflineImapQueryRow> Rows { get; }

		internal OfflineImapQueryPage (List<OfflineImapQueryRow> rows)
		{
			Rows = rows.AsReadOnly ();
		}
	}

	/// <summary>
	/// A fixed, ordered list of server message identities for one mailbox generation.
	/// </summary>
	/// <remarks>
	/// New arrivals and changes to search or sort keys do not shift existing positions.
	/// Open a new query to refresh membership and order. The snapshot holds neither a
	/// connection nor a cache lock.
	/// </remarks>
	public sealed class OfflineImapQuerySnapshot
	{
		readonly WeakReference<OfflineImapAccount> original;
		readonly (string Path, string AccountId) store;
		readonly UniqueId[] uids;

		/// <summary>
		/// Get the local key of the mailbox.
		/// </summary>
		/// <remarks>
		/// This key identifies the folder in the offline account that created the snapshot.
		/// </remarks>
		/// <value>The stable local mailbox key.</value>
		public Guid FolderKey { get; }

		/// <summary>
		/// Get the mailbox generation to which the snapshot's UIDs belong.
		/// </summary>
		/// <remarks>
		/// If the server's UIDVALIDITY changes, the snapshot can no longer be used to read pages.
		/// </remarks>
		/// <value>The UIDVALIDITY of the mailbox when the snapshot was created.</value>
		public uint UidValidity { get; }

		/// <summary>
		/// Get the number of positions in the snapshot.
		/// </summary>
		/// <remarks>
		/// This count does not decrease when messages are expunged or increase when new messages arrive.
		/// </remarks>
		/// <value>The number of messages in the original query result.</value>
		public int Count {
			get {
				return uids.Length;
			}
		}

		internal OfflineImapQuerySnapshot (OfflineImapAccount account, Guid folderKey, uint validity, UniqueId[] orderedUids)
		{
			original = new WeakReference<OfflineImapAccount> (account);
			store = account.StoreIdentity;
			FolderKey = folderKey;
			UidValidity = validity;
			uids = orderedUids;
		}

		/// <summary>Find snapshot UIDs without a locally visible message envelope.</summary>
		/// <remarks>Checks the local cache without contacting the server. Includes absent memberships and rows with no envelope.</remarks>
		/// <param name="account">The offline account that owns the cache.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The missing UIDs in snapshot order.</returns>
		/// <exception cref="ArgumentNullException">
		/// The account is null.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The account or mailbox identity does not match.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The mailbox is unknown.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The cache could not be read.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// The store could not be read.
		/// </exception>
		public IList<UniqueId> GetMissingEnvelopeUids (OfflineImapAccount account, CancellationToken cancellationToken = default)
		{
			if (account == null)
				throw new ArgumentNullException (nameof (account));

			if (!store.Equals (account.StoreIdentity))
				throw new InvalidOperationException ("The snapshot belongs to another account cache.");

			return account.GetMissingEnvelopeUids (FolderKey, UidValidity, uids, cancellationToken);
		}

		/// <summary>Read locally available summaries at their original snapshot positions.</summary>
		/// <remarks>Does not contact the server. Unknown rows are omitted, not shifted into gaps.
		/// Use <see cref="OfflineImapQueryRow.ResultIndex"/> for placement; the cache does not
		/// establish the message's current IMAP sequence number.</remarks>
		/// <param name="account">The offline account that owns the cache.</param>
		/// <param name="startIndex">First snapshot position.</param>
		/// <param name="count">Maximum number of positions to examine.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The available rows in snapshot order.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="account"/> is null.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The start or count is negative.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The account or mailbox identity does not match.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The mailbox is unknown.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="Microsoft.Data.Sqlite.SqliteException">
		/// The cache could not be read.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// The store could not be read.
		/// </exception>
		public OfflineImapQueryPage GetCachedPage (OfflineImapAccount account, int startIndex, int count, CancellationToken cancellationToken = default)
		{
			if (account == null)
				throw new ArgumentNullException (nameof (account));

			if (startIndex < 0)
				throw new ArgumentOutOfRangeException (nameof (startIndex));

			if (count < 0)
				throw new ArgumentOutOfRangeException (nameof (count));

			if (!store.Equals (account.StoreIdentity))
				throw new InvalidOperationException ("The snapshot belongs to another account cache.");

			return account.ReadCachedQueryPage (FolderKey, UidValidity, uids, Math.Min (startIndex, Count), count, cancellationToken);
		}

		/// <summary>
		/// Read a range using the account that created the snapshot.
		/// </summary>
		/// <remarks>
		/// Keep the original account open and retain a reference to it when using this overload.
		/// After disposing it, use the overload that takes a reopened account. Even an empty
		/// range requires a connection to verify the mailbox identity.
		/// </remarks>
		/// <param name="client">An exclusively owned authenticated client for the same IMAP account.</param>
		/// <param name="startIndex">The first zero-based result position. A position at or beyond the end yields an empty page.</param>
		/// <param name="count">The maximum number of snapshot positions to examine.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The surviving rows in that range, in their original order.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="startIndex"/> or <paramref name="count"/> is negative.
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The original account is no longer available or the client has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder is no longer known to the offline account.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The mailbox is not selectable, its identity could not be verified, or its UIDVALIDITY has changed.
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
		/// The cache could not be read or updated.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public Task<OfflineImapQueryPage> GetPageAsync (ImapClient client, int startIndex, int count, CancellationToken cancellationToken = default)
		{
			if (!original.TryGetTarget (out var account))
				throw new ObjectDisposedException (nameof (OfflineImapAccount));

			return GetPageAsync (account, client, startIndex, count, cancellationToken);
		}

		/// <summary>
		/// Read a range using the original or a reopened offline account.
		/// </summary>
		/// <remarks>
		/// Reopen the same cache directory with the same account identifier. Each read checks
		/// the remote mailbox identity, even for an empty range. Only the requested UIDs are
		/// refreshed. When paging sequentially, advance by the requested count, not the
		/// number of surviving rows.
		/// </remarks>
		/// <param name="account">The original or reopened offline account.</param>
		/// <param name="client">An exclusively owned authenticated client for the same IMAP account.</param>
		/// <param name="startIndex">The first zero-based result position; positions beyond the end yield an empty page.</param>
		/// <param name="count">The maximum number of snapshot positions to examine.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The surviving rows in the requested range.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="account"/> or <paramref name="client"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="startIndex"/> or <paramref name="count"/> is negative.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// <para>The offline cache does not match the one that created the snapshot.</para>
		/// <para>-or-</para>
		/// <para>The mailbox is not selectable, its identity could not be verified, or its UIDVALIDITY has changed.</para>
		/// </exception>
		/// <exception cref="ObjectDisposedException">
		/// The account or client has been disposed.
		/// </exception>
		/// <exception cref="KeyNotFoundException">
		/// The folder is no longer known to the offline account.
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
		/// The cache could not be read or updated.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		public Task<OfflineImapQueryPage> GetPageAsync (OfflineImapAccount account, ImapClient client, int startIndex, int count, CancellationToken cancellationToken = default)
		{
			if (account == null)
				throw new ArgumentNullException (nameof (account));

			if (client == null)
				throw new ArgumentNullException (nameof (client));

			if (startIndex < 0)
				throw new ArgumentOutOfRangeException (nameof (startIndex));

			if (count < 0)
				throw new ArgumentOutOfRangeException (nameof (count));

			if (!store.Equals (account.StoreIdentity))
				throw new InvalidOperationException ("The snapshot belongs to another account cache.");

			return account.ReadQueryPageAsync (client, FolderKey, UidValidity, uids, Math.Min (startIndex, Count), count, cancellationToken);
		}
	}
}
