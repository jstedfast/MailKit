//
// OfflineImapSearchResult.cs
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

using System.Collections.Generic;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// The definite matches and undecided memberships for a query evaluated without network access.
	/// </summary>
	/// <remarks>
	/// An undecided membership is not a confirmed non-match. Callers may display incomplete
	/// results or consult the server.
	/// </remarks>
	public sealed class OfflineImapSearchResult
	{
		internal OfflineImapSearchResult (List<OfflineImapMessage> matches, List<OfflineImapMessage> unknown)
		{
			Matches = matches.AsReadOnly ();
			Unknown = unknown.AsReadOnly ();
		}

		/// <summary>
		/// Get the cached messages known to match.
		/// </summary>
		/// <remarks>
		/// Only definite matches are included; undecided memberships are reported separately.
		/// </remarks>
		/// <value>The cached messages known to match the query.</value>
		public IReadOnlyList<OfflineImapMessage> Matches { get; }

		/// <summary>
		/// Get the messages requiring unavailable data or server-specific evaluation.
		/// </summary>
		/// <remarks>
		/// A missing body or a server-specific search term can prevent a local decision.
		/// </remarks>
		/// <value>The cached messages for which the query could not be decided.</value>
		public IReadOnlyList<OfflineImapMessage> Unknown { get; }
	}
}
