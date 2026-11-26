//
// OfflineImapMessageSummary.cs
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
using System.Collections.Generic;

using MimeKit;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// A cached summary usable with MailKit's sorting and threading APIs.
	/// </summary>
	/// <remarks>
	/// The local key is available even when a pending append has not yet been assigned a server
	/// UID.
	/// </remarks>
	public sealed class OfflineImapMessageSummary : MessageSummary, IMessageSummary
	{
		/// <summary>
		/// Stable local membership key, including for messages without a remote UID.
		/// </summary>
		/// <remarks>
		/// Use this local identifier when referring to the item across snapshots rather than
		/// relying on its position in a list.
		/// </remarks>
		/// <value>The local key of the message represented by this summary.</value>
		public Guid Key { get; }

		/// <summary>
		/// Gets the projected seen bit, or null when the read state is unknown.
		/// </summary>
		public bool? IsSeen { get; }

		/// <summary>
		/// Get the UID last observed at the next mailbox index.
		/// </summary>
		/// <remarks>
		/// Cached paging uses this link to distinguish adjacent messages from a gap
		/// in the cache, regardless of the requested display order.
		/// </remarks>
		/// <value>The UID of the following message in the same mailbox, or zero if unknown.</value>
		internal uint NextMessageUid { get; }

		/// <summary>
		/// Header names checked by the server, including headers not present.
		/// </summary>
		/// <remarks>
		/// A missing name is unknown rather than known to be absent.
		/// </remarks>
		/// <value>The header names for which this snapshot has a cached result.</value>
		public HeaderSet FetchedHeaders { get; } = new HeaderSet ();

		internal OfflineImapMessageSummary (OfflineImapMessage item, uint validity, int index) : base (index)
		{
			Keywords = new HashSet<string> (item.Keywords, StringComparer.OrdinalIgnoreCase);
			Fields = item.Fields;

			if (item.Uid == 0 || item.Flags != MessageFlags.None || item.Keywords.Count != 0)
				Fields |= MessageSummaryItems.Flags;

			NextMessageUid = item.NextMessageUid;
			PreviewText = item.PreviewText;
			Flags = item.Flags;
			IsSeen = item.IsSeen;
			Key = item.Key;

			if (item.HeaderValues != null) {
				Headers = new HeaderList ();

				foreach (var pair in item.HeaderValues) {
					FetchedHeaders.Add (pair.Key);

					foreach (var value in pair.Value)
						Headers.Add (pair.Key, value);
				}

				Fields |= MessageSummaryItems.Headers;
			}

			if (item.Uid != 0) {
				UniqueId = new UniqueId (validity, item.Uid);
				Fields |= MessageSummaryItems.UniqueId;
			}

			if (item.Envelope != null && Envelope.TryParse (item.Envelope, out var envelope)) {
				Envelope = envelope;
				Fields |= MessageSummaryItems.Envelope;
			}

			if (item.BodyStructure != null && BodyPart.TryParse (item.BodyStructure, out var body)) {
				Body = body;
				Fields |= MessageSummaryItems.BodyStructure;
			}

			if (item.References != null) {
				References = CreateParsedReferences (item.References);
				Fields |= MessageSummaryItems.References;
			}

			if ((Size = item.Size).HasValue)
				Fields |= MessageSummaryItems.Size;

			if ((InternalDate = item.InternalDate).HasValue)
				Fields |= MessageSummaryItems.InternalDate;

			if ((ModSeq = item.ModSeq).HasValue)
				Fields |= MessageSummaryItems.ModSeq;

			if ((EmailId = item.EmailId) != null)
				Fields |= MessageSummaryItems.EmailId;

			if ((ThreadId = item.ThreadId) != null)
				Fields |= MessageSummaryItems.ThreadId;
		}
	}
}
