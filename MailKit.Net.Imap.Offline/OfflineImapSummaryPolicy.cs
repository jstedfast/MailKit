//
// OfflineImapSummaryPolicy.cs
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

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// Summary fields for mailbox synchronization and optional enrichment of visible pages.
	/// </summary>
	/// <remarks>
	/// <para>Changing the policy on reopen does not invalidate the mailbox checkpoint.
	/// First-page refresh and <see cref="OfflineImapAccount.RequestSummaryPage"/> fetch missing
	/// previews and named headers without backfilling the entire mailbox.</para>
	/// <para>Choose additional headers to suit the features your client offers. For example,
	/// <c>List-Id</c> identifies a mailing list, while <c>List-Unsubscribe</c> and
	/// <c>List-Unsubscribe-Post</c> are useful for clients that offer an unsubscribe action.
	/// Clients that display or sort by sender-assigned importance may want <c>Importance</c>,
	/// <c>X-Priority</c>, <c>X-MSMail-Priority</c>, and <c>Priority</c>.</para>
	/// </remarks>
	public sealed class OfflineImapSummaryPolicy
	{
		readonly HeaderSet headers;

		/// <summary>
		/// A reader profile that adds message previews on visible pages.
		/// </summary>
		/// <remarks>
		/// Uses the default mailbox-wide summary fields and does not request additional named headers.
		/// </remarks>
		/// <value>The shared reader policy.</value>
		public static OfflineImapSummaryPolicy Reader { get; } = new OfflineImapSummaryPolicy (previews: true);

		/// <summary>
		/// Create a summary cache policy.
		/// </summary>
		/// <remarks>
		/// The account always requests the UID, flags, envelope and available synchronization tokens.
		/// Optional mailbox fields are body structure, internal date, size, email ID, thread ID and references.
		/// On Gmail servers without OBJECTID, requesting email ID and thread ID selects X-GM-MSGID
		/// and X-GM-THRID respectively.
		/// </remarks>
		/// <param name="items">The mailbox-wide summary fields to request.</param>
		/// <param name="previews">Whether to fetch missing previews on displayed pages.</param>
		/// <param name="headers">Header names to fetch on displayed pages, or <see langword="null"/> for none.</param>
		/// <exception cref="ArgumentOutOfRangeException">
		/// Unsupported summary fields were requested.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// The header set excludes names rather than including them.
		/// </exception>
		public OfflineImapSummaryPolicy (MessageSummaryItems items = OfflineImapAccount.DefaultSummaryItems, bool previews = false, HeaderSet? headers = null)
		{
			if ((items & ~(OfflineImapAccount.DefaultSummaryItems | MessageSummaryItems.ModSeq)) != 0)
				throw new ArgumentOutOfRangeException (nameof (items));

			if (headers?.Exclude == true)
				throw new ArgumentException ("Expected explicitly named headers.", nameof (headers));

			this.headers = headers == null ? new HeaderSet () : new HeaderSet (headers);
			Previews = previews;
			Items = items;
		}

		/// <summary>
		/// Fields requested for new messages throughout the mailbox.
		/// </summary>
		/// <remarks>
		/// Required synchronization fields are requested even when they are not set in this mask.
		/// </remarks>
		/// <value>The configured summary field mask.</value>
		public MessageSummaryItems Items { get; }

		/// <summary>
		/// Whether visible pages should fetch and persist missing previews.
		/// </summary>
		/// <remarks>
		/// On servers without PREVIEW support this may require fetching part of a message body.
		/// </remarks>
		/// <value><see langword="true"/> if previews are requested; otherwise, <see langword="false"/>.</value>
		public bool Previews { get; }

		/// <summary>
		/// Get the header names requested for visible pages.
		/// </summary>
		/// <remarks>
		/// Modifying the returned set does not change this policy.
		/// </remarks>
		/// <value>A copy of the configured header names.</value>
		public HeaderSet Headers {
			get {
				return new HeaderSet (headers);
			}
		}
	}
}
