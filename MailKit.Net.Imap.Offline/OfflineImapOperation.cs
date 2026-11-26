//
// OfflineImapOperation.cs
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

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// Durable intent, including the identities captured at enqueue time.
	/// </summary>
	/// <remarks>
	/// The journal records the intended change and the remote identities against which it was
	/// queued.
	/// </remarks>
	public sealed class OfflineImapOperation
	{
		/// <summary>
		/// Create an offline journal operation.
		/// </summary>
		/// <remarks>
		/// Creating the record does not add it to the journal or execute a command
		/// on the server.
		/// </remarks>
		public OfflineImapOperation ()
		{
		}

		internal OfflineImapOperation Clone ()
		{
			var operation = (OfflineImapOperation) MemberwiseClone ();
			operation.Keywords = new List<string> (Keywords);
			return operation;
		}

		/// <summary>
		/// Local identifier for the journal record.
		/// </summary>
		/// <remarks>
		/// Use this local identifier when referring to the item across snapshots rather than
		/// relying on its position in a list.
		/// </remarks>
		/// <value>The local key of this journal entry.</value>
		public Guid Key { get; set; }

		/// <summary>
		/// Requested mutation.
		/// </summary>
		/// <remarks>
		/// Use the operation kind to interpret the source, destination and result keys.
		/// </remarks>
		/// <value>The kind of change requested.</value>
		public OfflineImapOperationKind Kind { get; set; }

		/// <summary>
		/// Replay eligibility or reason for blocking.
		/// </summary>
		/// <remarks>
		/// Only pending operations are eligible for automatic replay.
		/// </remarks>
		/// <value>The current replay status of this entry.</value>
		public OfflineImapOperationStatus Status { get; set; }

		/// <summary>
		/// Diagnostic text for a blocked operation.
		/// </summary>
		/// <remarks>
		/// Inspect this diagnostic when replay stops on a conflict or an uncertain outcome.
		/// </remarks>
		/// <value>The reason replay stopped, or <see langword="null"/> if no error was recorded.</value>
		public string? Error { get; set; }

		/// <summary>
		/// Local source or parent folder identifier; empty for a namespace root.
		/// </summary>
		/// <remarks>
		/// This identifies a cached mailbox, not its current name on the server.
		/// </remarks>
		/// <value>The source or parent folder key, or <see cref="Guid.Empty"/> for the namespace root.</value>
		public Guid FolderKey { get; set; }

		/// <summary>
		/// Required UIDVALIDITY of the source or parent mailbox.
		/// </summary>
		/// <remarks>
		/// A different UIDVALIDITY at replay time invalidates the original source mailbox
		/// precondition.
		/// </remarks>
		/// <value>The expected UIDVALIDITY of the source or parent folder.</value>
		public uint ExpectedValidity { get; set; }

		/// <summary>
		/// Required source MAILBOXID, when known.
		/// </summary>
		/// <remarks>
		/// When available, the server mailbox identifier provides an additional identity check
		/// before replay.
		/// </remarks>
		/// <value>The expected source MAILBOXID, or <see langword="null"/> if unknown.</value>
		public string? ExpectedFolderId { get; set; }

		/// <summary>
		/// Local destination mailbox identifier for copy/move.
		/// </summary>
		/// <remarks>
		/// Copy and move operations refer to their target by this stable local mailbox key.
		/// </remarks>
		/// <value>The destination folder key, or <see cref="Guid.Empty"/> when no destination is needed.</value>
		public Guid DestinationKey { get; set; }

		/// <summary>
		/// Required UIDVALIDITY of the destination.
		/// </summary>
		/// <remarks>
		/// Replay checks this generation before applying a change to the destination mailbox.
		/// </remarks>
		/// <value>The expected UIDVALIDITY of the destination folder.</value>
		public uint DestinationValidity { get; set; }

		/// <summary>
		/// Required destination MAILBOXID, when known.
		/// </summary>
		/// <remarks>
		/// When known, this identifier distinguishes the original destination from a replacement
		/// with the same name.
		/// </remarks>
		/// <value>The expected destination MAILBOXID, or <see langword="null"/> if unknown.</value>
		public string? DestinationId { get; set; }

		/// <summary>
		/// Local identifier of the source message.
		/// </summary>
		/// <remarks>
		/// Use this key to identify the local source membership independently of its server UID.
		/// </remarks>
		/// <value>The source message key, or <see cref="Guid.Empty"/> when no source message is needed.</value>
		public Guid MessageKey { get; set; }

		/// <summary>
		/// Required source UID; zero until its producer supplies a mapping.
		/// </summary>
		/// <remarks>
		/// A dependent operation can initially have no server UID. Its producer must supply the
		/// mapping before replay.
		/// </remarks>
		/// <value>The expected source message UID, or zero if none is known.</value>
		public uint ExpectedUid { get; set; }

		/// <summary>
		/// Cached modification sequence for conflict checks, if available.
		/// </summary>
		/// <remarks>
		/// When available, the modification sequence lets replay detect conflicting server-side
		/// flag changes.
		/// </remarks>
		/// <value>The modification sequence used for conflict checks, or <see langword="null"/> if unavailable.</value>
		public ulong? UnchangedSince { get; set; }

		/// <summary>
		/// Local identifier of the created mailbox or destination message.
		/// </summary>
		/// <remarks>
		/// Dependent operations can refer to this local result before its server identifier is
		/// known.
		/// </remarks>
		/// <value>The local key of the resulting message or folder, or <see cref="Guid.Empty"/> if neither is created.</value>
		public Guid ResultKey { get; set; }

		/// <summary>
		/// Get or set the server spelling observed after a folder creation.
		/// </summary>
		/// <remarks>
		/// Retained when creation requires manual confirmation before replay can continue.
		/// </remarks>
		/// <value>The encoded mailbox name, or <see langword="null"/> if none was observed.</value>
		public string? CreatedEncodedName { get; set; }

		/// <summary>
		/// Get or set whether the created name was observed in UTF-8 mode.
		/// </summary>
		/// <remarks>
		/// This applies only when a created mailbox name was recorded.
		/// </remarks>
		/// <value><see langword="true"/> for UTF-8; otherwise, modified UTF-7.</value>
		public bool CreatedUtf8MailboxNames { get; set; }

		/// <summary>
		/// Flags to append, add, or remove.
		/// </summary>
		/// <remarks>
		/// The operation kind determines whether these flags are assigned, added or removed.
		/// </remarks>
		/// <value>The system flags to apply or remove.</value>
		public MessageFlags Flags { get; set; }

		/// <summary>
		/// Keywords affected by the operation.
		/// </summary>
		/// <remarks>
		/// These are the keywords affected by the operation, not necessarily the complete set on
		/// the message.
		/// </remarks>
		/// <value>The message keywords affected by the operation.</value>
		public List<string> Keywords { get; set; } = new List<string> ();

		/// <summary>
		/// New mailbox leaf name for create/rename.
		/// </summary>
		/// <remarks>
		/// Folder creation and rename use a leaf name rather than a full mailbox path.
		/// </remarks>
		/// <value>The new leaf name for a folder creation or rename.</value>
		public string Name { get; set; } = string.Empty;

		/// <summary>
		/// Directory separator for create/rename.
		/// </summary>
		/// <remarks>
		/// The separator is used to construct mailbox paths for pending folder changes.
		/// </remarks>
		/// <value>The mailbox hierarchy separator for the operation.</value>
		public char Separator { get; set; }
	}
}
