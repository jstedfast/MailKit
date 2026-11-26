//
// OfflineImapState.cs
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
using System.Text.Json.Serialization;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// A detached view of an account. Modifying it does not change the cache.
	/// </summary>
	/// <remarks>
	/// The message and folder keys connect the cached memberships and operations within the
	/// account.
	/// </remarks>
	public sealed class OfflineImapState
	{
		/// <summary>
		/// Create an empty offline account snapshot.
		/// </summary>
		/// <remarks>
		/// The folder, message, and journal operation lists are initialized and empty.
		/// No state is loaded from the metadata store.
		/// </remarks>
		public OfflineImapState ()
		{
		}

		/// <summary>
		/// Cached mailboxes.
		/// </summary>
		/// <remarks>
		/// Folder keys remain useful to callers when a tracked mailbox is renamed.
		/// </remarks>
		/// <value>The folders in the account snapshot.</value>
		public List<OfflineImapFolder> Folders { get; set; } = new List<OfflineImapFolder> ();

		/// <summary>
		/// Cached mailbox memberships.
		/// </summary>
		/// <remarks>
		/// A membership can have a summary without a locally downloaded body.
		/// </remarks>
		/// <value>The message memberships in the account snapshot.</value>
		public List<OfflineImapMessage> Messages { get; set; } = new List<OfflineImapMessage> ();

		/// <summary>
		/// Outstanding operations in replay order.
		/// </summary>
		/// <remarks>
		/// An unresolved entry can block later entries that depend on its result.
		/// </remarks>
		/// <value>The outstanding journal entries in replay order.</value>
		public List<OfflineImapOperation> Operations { get; set; } = new List<OfflineImapOperation> ();
	}

	[JsonSerializable (typeof (OfflineImapState))]
	internal partial class OfflineImapJsonContext : JsonSerializerContext
	{
	}
}
