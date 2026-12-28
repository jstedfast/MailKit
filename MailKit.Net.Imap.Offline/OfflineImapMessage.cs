//
// OfflineImapMessage.cs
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
using System.Text.Json.Serialization;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// A mailbox membership, not necessarily accompanied by a downloaded message.
	/// </summary>
	/// <remarks>
	/// Two memberships can refer to the same email while retaining different UIDs and flags.
	/// </remarks>
	public sealed class OfflineImapMessage
	{
		/// <summary>
		/// Create an offline message record.
		/// </summary>
		/// <remarks>
		/// The record starts without a folder key or an IMAP UID. Creating it does
		/// not fetch the message or store its content in the cache.
		/// </remarks>
		public OfflineImapMessage ()
		{
		}

		// Unfiled and legacy rows use their own key. Copies share the original
		// part namespace, not its mutable flags, mailbox, or UID.
		[JsonInclude, JsonIgnore (Condition = JsonIgnoreCondition.WhenWritingDefault)]
		internal Guid PartCacheKey { get; set; }

		/// <summary>
		/// Get or set the UID last observed at the next mailbox index.
		/// </summary>
		/// <remarks>
		/// This records that two messages were adjacent on the server, even if their UIDs
		/// were not consecutive. The next cached row alone does not establish adjacency.
		/// </remarks>
		/// <value>The UID of the following message in the same mailbox, or zero if unknown.</value>
		[JsonInclude, JsonPropertyName ("NextNewerUid"), JsonIgnore (Condition = JsonIgnoreCondition.WhenWritingDefault)]
		internal uint NextMessageUid { get; set; }

		// Without a complete FLAGS response, deltas establish only the bits
		// and keywords they touched. UserDefined marks a complete keyword set.
		[JsonInclude, JsonIgnore (Condition = JsonIgnoreCondition.WhenWritingDefault)]
		internal MessageFlags KnownFlags { get; set; }

		/// <summary>
		/// Gets whether this membership is seen, or null if neither a flags fetch nor a local edit established that bit.
		/// </summary>
		[JsonIgnore]
		public bool? IsSeen => (Fields & MessageSummaryItems.Flags) != 0 || (KnownFlags & MessageFlags.Seen) != 0 ?
			(Flags & MessageFlags.Seen) != 0 : (bool?) null;

		/// <summary>
		/// Gets whether the membership is marked deleted, or null if the flag is unknown.
		/// </summary>
		[JsonIgnore]
		internal bool? IsDeleted => (Flags & MessageFlags.Deleted) != 0 ? true :
			(Fields & MessageSummaryItems.Flags) != 0 || (KnownFlags & MessageFlags.Deleted) != 0 ? false : (bool?) null;

		[JsonInclude, JsonIgnore (Condition = JsonIgnoreCondition.WhenWritingNull)]
		internal List<string>? AbsentKeywords { get; set; }

		internal OfflineImapMessage Clone ()
		{
			var copy = (OfflineImapMessage) MemberwiseClone ();
			copy.Keywords = new List<string> (Keywords);
			copy.AbsentKeywords = AbsentKeywords != null ? new List<string> (AbsentKeywords) : null;
			copy.References = References != null ? new List<string> (References) : null;

			if (HeaderValues != null) {
				copy.HeaderValues = new Dictionary<string, List<string>> (StringComparer.OrdinalIgnoreCase);

				foreach (var pair in HeaderValues)
					copy.HeaderValues.Add (pair.Key, new List<string> (pair.Value));
			}

			return copy;
		}

		/// <summary>
		/// Summary fields received from the server, including explicit NIL values.
		/// </summary>
		/// <remarks>
		/// A set bit records a returned field even if the corresponding value was absent.
		/// Older caches may have stored values without a field mask.
		/// </remarks>
		/// <value>The recorded summary field mask.</value>
		public MessageSummaryItems Fields { get; set; }

		/// <summary>
		/// Cached message preview, if available.
		/// </summary>
		/// <remarks>
		/// Check <see cref="Fields"/> to distinguish a NIL preview from one not yet fetched.
		/// </remarks>
		/// <value>The cached preview text, or <see langword="null"/> if unavailable.</value>
		public string? PreviewText { get; set; }

		/// <summary>
		/// Values of requested headers by uppercase field name. An empty list means the field was absent.
		/// </summary>
		/// <remarks>
		/// A missing key means the cache has not recorded a result for that header.
		/// Multiple occurrences of a header are retained in order.
		/// </remarks>
		/// <value>The named header results, or <see langword="null"/> if none have been cached.</value>
		public Dictionary<string, List<string>>? HeaderValues { get; set; }

		/// <summary>
		/// Stable local identifier.
		/// </summary>
		/// <remarks>
		/// Use this local identifier when referring to the item across snapshots rather than
		/// relying on its position in a list.
		/// </remarks>
		/// <value>The stable local key of this message membership.</value>
		public Guid Key { get; set; }

		/// <summary>
		/// Local mailbox identifier.
		/// </summary>
		/// <remarks>
		/// This identifies a cached mailbox, not its current name on the server.
		/// </remarks>
		/// <value>The local key of the folder containing this message.</value>
		public Guid FolderKey { get; set; }

		/// <summary>
		/// Remote UID, or zero before assignment.
		/// </summary>
		/// <remarks>
		/// Zero indicates that a server UID has not yet been assigned. Use the local key for
		/// pending messages.
		/// </remarks>
		/// <value>The message UID in this folder, or zero if not yet assigned.</value>
		public uint Uid { get; set; }

		/// <summary>
		/// Message flags.
		/// </summary>
		/// <remarks>
		/// These flags apply to this membership. An optimistic snapshot includes pending local flag
		/// changes.
		/// </remarks>
		/// <value>The system flags on this message membership.</value>
		public MessageFlags Flags { get; set; }

		/// <summary>
		/// User-defined keywords.
		/// </summary>
		/// <remarks>
		/// These are user-defined message flags associated with the cached membership.
		/// </remarks>
		/// <value>The user-defined flags on this message membership.</value>
		public List<string> Keywords { get; set; } = new List<string> ();

		/// <summary>
		/// Serialized message envelope.
		/// </summary>
		/// <remarks>
		/// When available, the serialized value can be read with Envelope.TryParse without fetching
		/// the MIME content.
		/// </remarks>
		/// <value>The serialized message envelope, or <see langword="null"/> if not cached.</value>
		public string? Envelope { get; set; }

		/// <summary>
		/// The complete In-Reply-To value from IMAP. Older envelopes retained only the first identifier.
		/// </summary>
		[JsonInclude, JsonIgnore (Condition = JsonIgnoreCondition.WhenWritingNull)]
		internal string? RawInReplyTo { get; set; }

		/// <summary>
		/// Serialized MIME body structure.
		/// </summary>
		/// <remarks>
		/// The serialized MIME structure describes the parts but does not indicate that their
		/// content has been downloaded.
		/// </remarks>
		/// <value>The serialized MIME body structure, or <see langword="null"/> if not cached.</value>
		public string? BodyStructure { get; set; }

		/// <summary>
		/// Optional server message identifier.
		/// </summary>
		/// <remarks>
		/// This account-wide identifier is distinct from the Message-Id header and mailbox-local UID.
		/// Without OBJECTID, Gmail's X-GM-MSGID is stored as <c>gmail:</c> followed by its decimal value.
		/// This prefixed cache identity is not an EMAILID search argument.
		/// </remarks>
		/// <value>The message identifier, or <see langword="null"/> if unknown.</value>
		public string? EmailId { get; set; }

		/// <summary>
		/// Optional server thread identifier.
		/// </summary>
		/// <remarks>
		/// Without OBJECTID, Gmail's X-GM-THRID is stored as <c>gmail:</c> followed by its decimal value.
		/// This prefixed cache identity is not a THREADID search argument.
		/// </remarks>
		/// <value>The thread identifier, or <see langword="null"/> if unknown.</value>
		public string? ThreadId { get; set; }

		/// <summary>
		/// Internet Message-Id; not necessarily unique.
		/// </summary>
		/// <remarks>
		/// Multiple messages can have the same Message-Id. Do not use it as a membership key.
		/// </remarks>
		/// <value>The Internet Message-Id, or <see langword="null"/> if unknown.</value>
		public string? MessageId { get; set; }

		/// <summary>
		/// Internet Message-Ids from the References header, when fetched.
		/// </summary>
		/// <remarks>
		/// These identifiers describe the reply chain when the References header has been fetched.
		/// </remarks>
		/// <value>The message identifiers from the References header, or <see langword="null"/> if unavailable.</value>
		public List<string>? References { get; set; }

		/// <summary>
		/// Server delivery date.
		/// </summary>
		/// <remarks>
		/// The server delivery date need not match the date in the message envelope.
		/// </remarks>
		/// <value>The IMAP internal date, or <see langword="null"/> if unknown.</value>
		public DateTimeOffset? InternalDate { get; set; }

		/// <summary>
		/// Message size in octets.
		/// </summary>
		/// <remarks>
		/// The size can be known even when the message body is not present locally.
		/// </remarks>
		/// <value>The message size in octets, or <see langword="null"/> if unknown.</value>
		public long? Size { get; set; }

		/// <summary>
		/// Remote modification sequence.
		/// </summary>
		/// <remarks>
		/// This value may be unavailable on servers that do not track modification sequences.
		/// </remarks>
		/// <value>The message modification sequence, or <see langword="null"/> if unknown.</value>
		public ulong? ModSeq { get; set; }
	}
}
