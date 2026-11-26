//
// OfflineImapFolder.cs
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
using System.Text.Json.Serialization;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// Cached IMAP mailbox identity and last committed synchronization checkpoint.
	/// </summary>
	/// <remarks>
	/// Use the local key for display state and the remote checkpoint for synchronization.
	/// </remarks>
	public sealed class OfflineImapFolder
	{
		/// <summary>
		/// Create an offline folder record.
		/// </summary>
		/// <remarks>
		/// The folder has no local key or mailbox name until those properties are assigned.
		/// Creating the record does not create a mailbox on the server.
		/// </remarks>
		public OfflineImapFolder ()
		{
		}

		internal OfflineImapFolder Clone ()
		{
			return (OfflineImapFolder) MemberwiseClone ();
		}

		/// <summary>
		/// Stable local identifier.
		/// </summary>
		/// <remarks>
		/// Use this local identifier when referring to the item across snapshots rather than
		/// relying on its position in a list.
		/// </remarks>
		/// <value>The stable local key of the folder.</value>
		public Guid Key { get; set; }

		/// <summary>
		/// Full mailbox name.
		/// </summary>
		/// <remarks>
		/// A mailbox rename can change this name without changing its local key.
		/// </remarks>
		/// <value>The full mailbox name, including any parent folder names.</value>
		public string FullName { get; set; } = string.Empty;

		/// <summary>
		/// Get or set the server's mailbox hierarchy delimiter.
		/// </summary>
		/// <remarks>
		/// A flat namespace has no delimiter. A folder cached before delimiters were
		/// recorded also has no delimiter until it is rediscovered.
		/// </remarks>
		/// <value>The character separating components of <see cref="FullName"/>, or <c>'\0'</c> if none is known.</value>
		public char DirectorySeparator { get; set; }

		/// <summary>
		/// Get or set the server's spelling of the mailbox name.
		/// </summary>
		/// <remarks>
		/// Use this name only with the encoding mode in which it was observed.
		/// It is a locator, not a persistent mailbox identifier.
		/// </remarks>
		/// <value>The encoded mailbox name, or <see langword="null"/> if unknown.</value>
		public string? EncodedName { get; set; }

		/// <summary>
		/// Get or set whether the mailbox name was observed in UTF-8 mode.
		/// </summary>
		/// <remarks>
		/// The encoding mode applies to the stored name, not the current connection.
		/// </remarks>
		/// <value><see langword="true"/> for UTF-8; otherwise, modified UTF-7.</value>
		public bool Utf8MailboxNames { get; set; }

		/// <summary>
		/// Optional server MAILBOXID.
		/// </summary>
		/// <remarks>
		/// This value may be absent when the server does not support persistent mailbox
		/// identifiers.
		/// </remarks>
		/// <value>The server-assigned MAILBOXID, or <see langword="null"/> if unknown.</value>
		public string? ServerId { get; set; }

		/// <summary>
		/// Last observed UIDVALIDITY.
		/// </summary>
		/// <remarks>
		/// Remote message UIDs are meaningful only within this mailbox generation.
		/// </remarks>
		/// <value>The last observed UIDVALIDITY, or zero if unknown.</value>
		public uint UidValidity { get; set; }

		/// <summary>
		/// Last synchronized modification sequence.
		/// </summary>
		/// <remarks>
		/// This is the committed synchronization checkpoint, not a local edit counter.
		/// </remarks>
		/// <value>The highest synchronized modification sequence, or zero if unavailable.</value>
		public ulong HighestModSeq { get; set; }

		// Server message count at the verified membership checkpoint; null if no checkpoint is available.
		[JsonInclude]
		internal int? SynchronizedCount { get; set; }

		[JsonInclude]
		internal uint? SynchronizedUidNext { get; set; }

		internal bool MatchesUidNext (UniqueId? uidNext)
		{
			return !SynchronizedUidNext.HasValue || !uidNext.HasValue || SynchronizedUidNext.Value == uidNext.Value.Id;
		}

		/// <summary>
		/// Mailbox attributes.
		/// </summary>
		/// <remarks>
		/// The attributes describe the mailbox, not the flags on individual messages.
		/// </remarks>
		/// <value>The attributes of the cached folder.</value>
		public FolderAttributes Attributes { get; set; }
	}
}
