//
// Envelope.cs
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
using System.Text;
using System.Linq;
using System.Globalization;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

using MimeKit;
using MimeKit.Utils;

namespace MailKit {
	/// <summary>
	/// A message envelope containing a brief summary of the message.
	/// </summary>
	/// <remarks>
	/// The envelope of a message contains information such as the
	/// date the message was sent, the subject of the message,
	/// the sender of the message, who the message was sent to,
	/// which message(s) the message may be in reply to,
	/// and the message id.
	/// </remarks>
	public class Envelope
	{
		string? inReplyTo;

		/// <summary>
		/// Initializes a new instance of the <see cref="MailKit.Envelope"/> class.
		/// </summary>
		/// <remarks>
		/// Creates a new <see cref="Envelope"/>.
		/// </remarks>
		public Envelope ()
		{
			From = new InternetAddressList ();
			Sender = new InternetAddressList ();
			ReplyTo = new InternetAddressList ();
			To = new InternetAddressList ();
			Cc = new InternetAddressList ();
			Bcc = new InternetAddressList ();
		}

		/// <summary>
		/// Gets the address(es) that the message is from.
		/// </summary>
		/// <remarks>
		/// Gets the address(es) that the message is from.
		/// </remarks>
		/// <value>The address(es) that the message is from.</value>
		public InternetAddressList From {
			get; private set;
		}

		/// <summary>
		/// Gets the actual sender(s) of the message.
		/// </summary>
		/// <remarks>
		/// The senders may differ from the addresses in <see cref="From"/> if
		/// the message was sent by someone on behalf of someone else.
		/// </remarks>
		/// <value>The actual sender(s) of the message.</value>
		public InternetAddressList Sender {
			get; private set;
		}

		/// <summary>
		/// Gets the address(es) that replies should be sent to.
		/// </summary>
		/// <remarks>
		/// The senders of the message may prefer that replies are sent
		/// somewhere other than the address they used to send the message.
		/// </remarks>
		/// <value>The address(es) that replies should be sent to.</value>
		public InternetAddressList ReplyTo {
			get; private set;
		}

		/// <summary>
		/// Gets the list of addresses that the message was sent to.
		/// </summary>
		/// <remarks>
		/// Gets the list of addresses that the message was sent to.
		/// </remarks>
		/// <value>The address(es) that the message was sent to.</value>
		public InternetAddressList To {
			get; private set;
		}

		/// <summary>
		/// Gets the list of addresses that the message was carbon-copied to.
		/// </summary>
		/// <remarks>
		/// Gets the list of addresses that the message was carbon-copied to.
		/// </remarks>
		/// <value>The address(es) that the message was carbon-copied to.</value>
		public InternetAddressList Cc {
			get; private set;
		}

		/// <summary>
		/// Gets the list of addresses that the message was blind-carbon-copied to.
		/// </summary>
		/// <remarks>
		/// Gets the list of addresses that the message was blind-carbon-copied to.
		/// </remarks>
		/// <value>The address(es) that the message was carbon-copied to.</value>
		public InternetAddressList Bcc {
			get; private set;
		}

		/// <summary>
		/// Gets or sets the first Message-Id that the message is replying to.
		/// </summary>
		/// <remarks>
		/// When an IMAP server returns multiple identifiers, this property contains
		/// only the first identifier, without angle brackets.
		/// </remarks>
		/// <value>The Message-Id that the message is replying to.</value>
		public string? InReplyTo {
			get { return inReplyTo; }
			set {
				inReplyTo = value;
				RawInReplyTo = null;
			}
		}

		/// <summary>
		/// Gets the complete In-Reply-To string returned by IMAP, including any additional parents.
		/// </summary>
		internal string? RawInReplyTo { get; private set; }

		/// <summary>
		/// Records the IMAP In-Reply-To value and extracts the first identifier for threading.
		/// </summary>
		internal void SetInReplyTo (string value)
		{
			inReplyTo = MimeUtils.EnumerateReferences (value).FirstOrDefault ();
			RawInReplyTo = value;
		}

		/// <summary>
		/// Gets the date that the message was sent on, if available.
		/// </summary>
		/// <remarks>
		/// Gets the date that the message was sent on, if available.
		/// </remarks>
		/// <value>The date the message was sent.</value>
		public DateTimeOffset? Date {
			get; set;
		}

		/// <summary>
		/// Gets the ID of the message, if available.
		/// </summary>
		/// <remarks>
		/// Gets the ID of the message, if available.
		/// </remarks>
		/// <value>The message identifier.</value>
		public string? MessageId {
			get; set;
		}

		/// <summary>
		/// Gets the subject of the message.
		/// </summary>
		/// <remarks>
		/// Gets the subject of the message.
		/// </remarks>
		/// <value>The subject.</value>
		public string? Subject {
			get; set;
		}

		static void EncodeMailbox (StringBuilder builder, MailboxAddress mailbox)
		{
			builder.Append ('(');

			if (mailbox.Name != null) {
				MimeUtils.AppendQuoted (builder, mailbox.Name);
				builder.Append (' ');
			} else {
				builder.Append ("NIL ");
			}

			if (mailbox.Route.Count != 0) {
				MimeUtils.AppendQuoted (builder, mailbox.Route.ToString ());
				builder.Append (' ');
			} else {
				builder.Append ("NIL ");
			}

			int at = mailbox.Address.LastIndexOf ('@');

			if (at >= 0) {
				var domain = mailbox.Address.Substring (at + 1);
				var user = mailbox.Address.Substring (0, at);

				MimeUtils.AppendQuoted (builder, user);
				builder.Append (' ');
				MimeUtils.AppendQuoted (builder, domain);
			} else {
				// Note: Use an empty domain (rather than NIL) for mailboxes without a domain so
				// that they cannot be confused with group-start markers.
				MimeUtils.AppendQuoted (builder, mailbox.Address);
				builder.Append (" \"\"");
			}

			builder.Append (')');
		}

		static void EncodeInternetAddressListAddresses (StringBuilder builder, InternetAddressList addresses)
		{
			foreach (var addr in addresses) {
				if (addr is MailboxAddress mailbox)
					EncodeMailbox (builder, mailbox);
				else if (addr is GroupAddress group)
					EncodeGroup (builder, group);
			}
		}

		static void EncodeGroup (StringBuilder builder, GroupAddress group)
		{
			builder.Append ("(NIL NIL ");
			MimeUtils.AppendQuoted (builder, group.Name ?? string.Empty);
			builder.Append (" NIL)");

			var parents = new Stack<(InternetAddressList Members, int Index)> ();
			var members = group.Members;
			int index = 0;

			// Nested groups are not valid address syntax; emit their mailboxes in the outer group.
			while (true) {
				if (index == members.Count) {
					if (parents.Count == 0)
						break;

					(members, index) = parents.Pop ();
					continue;
				}

				var address = members[index++];
				if (address is MailboxAddress mailbox) {
					EncodeMailbox (builder, mailbox);
				} else if (address is GroupAddress nested) {
					parents.Push ((members, index));
					members = nested.Members;
					index = 0;
				}
			}

			builder.Append ("(NIL NIL NIL NIL)");
		}

		static void EncodeAddressList (StringBuilder builder, InternetAddressList list)
		{
			builder.Append ('(');
			EncodeInternetAddressListAddresses (builder, list);
			builder.Append (')');
		}

		internal void Encode (StringBuilder builder)
		{
			builder.Append ('(');

			if (Date.HasValue) {
				builder.Append ('"');
				builder.Append (FormatDate (Date.Value));
				builder.Append ("\" ");
			} else {
				builder.Append ("NIL ");
			}

			if (Subject != null) {
				MimeUtils.AppendQuoted (builder, Subject);
				builder.Append (' ');
			} else {
				builder.Append ("NIL ");
			}

			if (From.Count > 0) {
				EncodeAddressList (builder, From);
				builder.Append (' ');
			} else {
				builder.Append ("NIL ");
			}

			if (Sender.Count > 0) {
				EncodeAddressList (builder, Sender);
				builder.Append (' ');
			} else {
				builder.Append ("NIL ");
			}

			if (ReplyTo.Count > 0) {
				EncodeAddressList (builder, ReplyTo);
				builder.Append (' ');
			} else {
				builder.Append ("NIL ");
			}

			if (To.Count > 0) {
				EncodeAddressList (builder, To);
				builder.Append (' ');
			} else {
				builder.Append ("NIL ");
			}

			if (Cc.Count > 0) {
				EncodeAddressList (builder, Cc);
				builder.Append (' ');
			} else {
				builder.Append ("NIL ");
			}

			if (Bcc.Count > 0) {
				EncodeAddressList (builder, Bcc);
				builder.Append (' ');
			} else {
				builder.Append ("NIL ");
			}

			if (InReplyTo != null) {
				MimeUtils.AppendQuoted (builder, '<' + InReplyTo + '>');
				builder.Append (' ');
			} else {
				builder.Append ("NIL ");
			}

			if (MessageId != null) {
				MimeUtils.AppendQuoted (builder, '<' + MessageId + '>');
			} else {
				builder.Append ("NIL");
			}

			builder.Append (')');
		}

		static string FormatDate (DateTimeOffset date)
		{
			// Note: The RFC 5322 date format cannot represent fractional seconds and DateUtils.TryParse()
			// treats years below 100 as 2-digit years, so fall back to the ISO 8601 round-trip format
			// whenever the RFC 5322 format would be lossy.
			if (date.Year >= 1000 && date.Ticks % TimeSpan.TicksPerSecond == 0)
				return DateUtils.FormatDate (date);

			return date.ToString ("o", CultureInfo.InvariantCulture);
		}

		static bool TryParseDate (string text, out DateTimeOffset date)
		{
			if (DateTimeOffset.TryParseExact (text, "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
				return true;

			return DateUtils.TryParse (text, out date);
		}

		static string UnwrapMessageId (string value)
		{
			// Note: The serializer always wraps the msg-id in angle brackets, so simply strip them off.
			if (value.Length >= 2 && value[0] == '<' && value[value.Length - 1] == '>')
				return value.Substring (1, value.Length - 2);

			return MimeUtils.EnumerateReferences (value).FirstOrDefault () ?? value;
		}

		/// <summary>
		/// Returns a <see cref="System.String"/> that represents the current <see cref="MailKit.Envelope"/>.
		/// </summary>
		/// <remarks>
		/// <para>The returned string can be parsed by <see cref="TryParse(string,out Envelope)"/>.</para>
		/// <para>Nested address groups are flattened into their outermost group.</para>
		/// <note type="warning">The syntax of the string returned, while similar to IMAP's ENVELOPE syntax,
		/// is not completely compatible.</note>
		/// </remarks>
		/// <returns>A <see cref="System.String"/> that represents the current <see cref="MailKit.Envelope"/>.</returns>
		public override string ToString ()
		{
			var builder = new StringBuilder ();

			Encode (builder);

			return builder.ToString ();
		}

		static bool IsNIL (string text, int index)
		{
			return string.Compare (text, index, "NIL", 0, 3, StringComparison.Ordinal) == 0;
		}

		static bool TryParse (string text, ref int index, out string? nstring)
		{
			nstring = null;

			while (index < text.Length && text[index] == ' ')
				index++;

			if (index >= text.Length)
				return false;

			if (text[index] != '"') {
				if (index + 3 <= text.Length && IsNIL (text, index)) {
					index += 3;
					return true;
				}

				return false;
			}

			var token = new StringBuilder ();
			bool escaped = false;

			index++;

			while (index < text.Length) {
				if (text[index] == '"' && !escaped)
					break;

				if (escaped || text[index] != '\\') {
					token.Append (text[index]);
					escaped = false;
				} else {
					escaped = true;
				}

				index++;
			}

			if (index >= text.Length)
				return false;

			nstring = token.ToString ();

			index++;

			return true;
		}

		static bool TryParse (string text, ref int index, out InternetAddress? addr)
		{
			addr = null;

			if (text[index] != '(')
				return false;

			index++;

			if (!TryParse (text, ref index, out string? name))
				return false;

			if (!TryParse (text, ref index, out string? route))
				return false;

			if (!TryParse (text, ref index, out string? user))
				return false;

			if (!TryParse (text, ref index, out string? domain))
				return false;

			while (index < text.Length && text[index] == ' ')
				index++;

			if (index >= text.Length || text[index] != ')')
				return false;

			index++;

			if (domain != null) {
				user ??= "NIL";

				// Note: The serializer uses an empty domain for UNIX mailboxes and the special <> mailbox.
				var address = domain.Length == 0 ? user : user + "@" + domain;

				if (route != null && DomainList.TryParse (route, out var domains))
					addr = new MailboxAddress (name, domains, address);
				else
					addr = new MailboxAddress (name, address);
			} else if (user != null) {
				addr = new GroupAddress (user);
			}

			return true;
		}

		static bool TryParse (string text, ref int index, [NotNullWhen (true)] out InternetAddressList? list)
		{
			list = null;

			while (index < text.Length && text[index] == ' ')
				index++;

			if (index >= text.Length)
				return false;

			if (text[index] != '(') {
				if (index + 3 <= text.Length && IsNIL (text, index)) {
					list = new InternetAddressList ();
					index += 3;
					return true;
				}

				return false;
			}

			index++;

			if (index >= text.Length)
				return false;

			list = new InternetAddressList ();
			GroupAddress? group = null;
			int depth = 0;

			do {
				if (text[index] == ')')
					break;

				if (!TryParse (text, ref index, out InternetAddress? addr))
					return false;

				if (addr is GroupAddress nested) {
					if (depth == int.MaxValue)
						return false;

					if (depth++ == 0) {
						group = nested;
						list.Add (group);
					}
				} else if (addr != null) {
					(group?.Members ?? list).Add (addr);
				} else if (depth > 0 && --depth == 0) {
					group = null;
				}

				while (index < text.Length && text[index] == ' ')
					index++;
			} while (index < text.Length);

			// Tolerate unclosed groups, as we do when parsing IMAP envelopes.
			if (index >= text.Length)
				return false;

			index++;

			return true;
		}

		internal static bool TryParse (string text, ref int index, out Envelope? envelope)
		{
			DateTimeOffset? date = null;

			envelope = null;

			while (index < text.Length && text[index] == ' ')
				index++;

			if (index >= text.Length || text[index] != '(') {
				if (index + 3 <= text.Length && IsNIL (text, index)) {
					index += 3;
					return true;
				}

				return false;
			}

			index++;

			if (!TryParse (text, ref index, out string? nstring))
				return false;

			if (nstring != null) {
				if (!TryParseDate (nstring, out DateTimeOffset value))
					return false;

				date = value;
			}

			if (!TryParse (text, ref index, out string? subject))
				return false;

			if (!TryParse (text, ref index, out InternetAddressList? from))
				return false;

			if (!TryParse (text, ref index, out InternetAddressList? sender))
				return false;

			if (!TryParse (text, ref index, out InternetAddressList? replyto))
				return false;

			if (!TryParse (text, ref index, out InternetAddressList? to))
				return false;

			if (!TryParse (text, ref index, out InternetAddressList? cc))
				return false;

			if (!TryParse (text, ref index, out InternetAddressList? bcc))
				return false;

			if (!TryParse (text, ref index, out string? inreplyto))
				return false;

			if (!TryParse (text, ref index, out string? messageid))
				return false;

			if (index >= text.Length || text[index] != ')')
				return false;

			index++;

			envelope = new Envelope {
				Date = date,
				Subject = subject,
				From = from,
				Sender = sender,
				ReplyTo = replyto,
				To = to,
				Cc = cc,
				Bcc = bcc,
				InReplyTo = inreplyto != null ? UnwrapMessageId (inreplyto) : null,
				MessageId = messageid != null ? UnwrapMessageId (messageid) : null
			};

			return true;
		}

		/// <summary>
		/// Tries to parse the given text into a new <see cref="MailKit.Envelope"/> instance.
		/// </summary>
		/// <remarks>
		/// <para>Parses an Envelope value from the specified text.</para>
		/// <para>Nested address groups are flattened into their outermost group.</para>
		/// <note type="warning">This syntax, while similar to IMAP's ENVELOPE syntax, is not
		/// completely compatible.</note>
		/// </remarks>
		/// <returns><see langword="true" />, if the envelope was successfully parsed, <see langword="false" /> otherwise.</returns>
		/// <param name="text">The text to parse.</param>
		/// <param name="envelope">The parsed envelope.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="text"/> is <see langword="null" />.
		/// </exception>
		public static bool TryParse (string text, out Envelope? envelope)
		{
			if (text == null)
				throw new ArgumentNullException (nameof (text));

			int index = 0;

			return TryParse (text, ref index, out envelope) && index == text.Length;
		}
	}
}
