//
// OfflineImapSearchIndex.cs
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
using MailKit.Search;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// A compact mailbox search snapshot containing membership keys instead of message payloads.
	/// </summary>
	/// <remarks>
	/// Resolve a displayed match using its stable key rather than a saved mailbox index.
	/// </remarks>
	public sealed class OfflineImapSearchIndex
	{
		internal OfflineImapSearchIndex (OfflineImapAccount owner, Guid folder, SearchQuery query, long revision, long contentRevision,
			OfflineImapAccount.SearchContent content, HashSet<Guid>? sharedParts, List<Guid> matches, List<(Guid Key, uint Uid)> unknown, int examined)
		{
			Owner = owner;
			Folder = folder;
			Query = query;
			Revision = revision;
			ContentRevision = contentRevision;
			Content = content;
			SharedParts = sharedParts;
			Matches = matches.AsReadOnly ();
			Unknown = unknown;
			Examined = examined;
		}

		internal OfflineImapAccount Owner { get; }
		internal Guid Folder { get; }
		internal SearchQuery Query { get; }
		internal long Revision { get; }
		internal long ContentRevision { get; }
		internal OfflineImapAccount.SearchContent Content { get; }
		internal HashSet<Guid>? SharedParts { get; }
		internal List<(Guid Key, uint Uid)> Unknown { get; }

		/// <summary>
		/// Get the keys of memberships known to match.
		/// </summary>
		/// <remarks>
		/// Each key identifies a local folder membership, not an IMAP UID. Memberships
		/// whose result is still unknown are not included.
		/// </remarks>
		/// <value>A read-only list of matching membership keys.</value>
		public IReadOnlyList<Guid> Matches { get; }

		/// <summary>
		/// Get the number of undecided memberships.
		/// </summary>
		/// <remarks>
		/// An undecided membership may still match the query. Completing the search
		/// on the server can resolve some or all of these results.
		/// </remarks>
		/// <value>The number of memberships for which a match could neither be confirmed nor ruled out.</value>
		public int UnknownCount {
			get {
				return Unknown.Count;
			}
		}

		/// <summary>
		/// Get the total number of memberships examined.
		/// </summary>
		/// <remarks>
		/// The local scan counts matches, non-matches, and undecided memberships.
		/// Resolving an undecided result on the server does not count the membership a second time.
		/// </remarks>
		/// <value>The number of cached memberships evaluated by the local scan.</value>
		public int Examined { get; }
	}
}
