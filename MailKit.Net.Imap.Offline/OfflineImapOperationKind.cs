//
// OfflineImapOperationKind.cs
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

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// One atomic unit of local intent. Replay never uses sequence numbers.
	/// </summary>
	/// <remarks>
	/// The kind determines which mailbox, message and result identifiers are meaningful in a
	/// journal entry.
	/// </remarks>
	public enum OfflineImapOperationKind
	{
		/// <summary>
		/// Append a cached MIME message.
		/// </summary>
		Append,

		/// <summary>
		/// Copy a message to another mailbox.
		/// </summary>
		Copy,

		/// <summary>
		/// Move a message to another mailbox.
		/// </summary>
		Move,

		/// <summary>
		/// Add system flags or keywords.
		/// </summary>
		AddFlags,

		/// <summary>
		/// Remove system flags or keywords.
		/// </summary>
		RemoveFlags,

		/// <summary>
		/// Replace the writable system flags and keywords.
		/// </summary>
		SetFlags,

		/// <summary>
		/// Expunge a particular deleted UID.
		/// </summary>
		Expunge,

		/// <summary>
		/// Create a selectable mailbox.
		/// </summary>
		Create,

		/// <summary>
		/// Rename a mailbox.
		/// </summary>
		Rename,

		/// <summary>
		/// Delete one mailbox.
		/// </summary>
		Delete,

		/// <summary>
		/// Subscribe to a mailbox.
		/// </summary>
		Subscribe,

		/// <summary>
		/// Unsubscribe from a mailbox.
		/// </summary>
		Unsubscribe,

		/// <summary>
		/// Replace a draft with a new MIME message.
		/// </summary>
		Replace
	}
}
