//
// BodyPart.cs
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
using System.Globalization;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

using MimeKit;
using MimeKit.Utils;

namespace MailKit {
	/// <summary>
	/// An abstract body part of a message.
	/// </summary>
	/// <remarks>
	/// Each body part will actually be a <see cref="BodyPartBasic"/>,
	/// <see cref="BodyPartText"/>, <see cref="BodyPartMessage"/>, or
	/// <see cref="BodyPartMultipart"/>.
	/// </remarks>
	/// <example>
	/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartsByUniqueId"/>
	/// </example>
	public abstract class BodyPart
	{
		// Share immutable prefixes without retaining parent parts or following later edits to their specifiers.
		sealed class PartPath
		{
			readonly PartPath? parent;
			readonly string component;
			readonly int length;

			public PartPath (PartPath? parent, string component)
			{
				this.parent = parent;
				this.component = component;
				length = parent == null ? component.Length : parent.length + 1 + component.Length;
			}

			public override string ToString ()
			{
				if (parent == null)
					return component;

				var buffer = new char[length];

				for (PartPath? part = this; part != null; part = part.parent) {
					int start = part.length - part.component.Length;

					part.component.CopyTo (0, buffer, start, part.component.Length);

					if (start > 0)
						buffer[start - 1] = '.';
				}

				return new string (buffer);
			}
		}

		PartPath? partPath;
		string? partSpecifier;

		/// <summary>
		/// Initializes a new instance of the <see cref="MailKit.BodyPart"/> class.
		/// </summary>
		/// <remarks>
		/// Creates a new <see cref="MailKit.BodyPart"/>.
		/// </remarks>
		/// <param name="contentType">The content type.</param>
		/// <param name="partSpecifier">The part specifier.</param>
		/// <exception cref="ArgumentNullException">
		/// <para><paramref name="contentType"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="partSpecifier"/> is <see langword="null" />.</para>
		/// </exception>
		protected BodyPart (ContentType contentType, string partSpecifier)
		{
			if (contentType == null)
				throw new ArgumentNullException (nameof (contentType));

			if (partSpecifier == null)
				throw new ArgumentNullException (nameof (partSpecifier));

			ContentType = contentType;
			PartSpecifier = partSpecifier;
		}

		/// <summary>
		/// Gets the Content-Type of the body part.
		/// </summary>
		/// <remarks>
		/// Gets the Content-Type of the body part.
		/// </remarks>
		/// <value>The content type.</value>
		public ContentType ContentType {
			get; set;
		}

		/// <summary>
		/// Gets the part specifier.
		/// </summary>
		/// <remarks>
		/// Gets the part specifier.
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartsByUniqueIdAndSpecifier"/>
		/// </example>
		/// <value>The part specifier.</value>
		public string PartSpecifier {
			get {
				if (partSpecifier == null && partPath != null)
					partSpecifier = partPath.ToString ();

				return partSpecifier!;
			}
			set {
				partSpecifier = value;
				partPath = null;
			}
		}

		/// <summary>
		/// Dispatches to the specific visit method for this MIME body part.
		/// </summary>
		/// <remarks>
		/// This default implementation for <see cref="MailKit.BodyPart"/> nodes
		/// calls <see cref="MailKit.BodyPartVisitor.VisitBodyPart"/>. Override this
		/// method to call into a more specific method on a derived visitor class
		/// of the <see cref="MailKit.BodyPartVisitor"/> class. However, it should still
		/// support unknown visitors by calling
		/// <see cref="MailKit.BodyPartVisitor.VisitBodyPart"/>.
		/// </remarks>
		/// <param name="visitor">The visitor.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="visitor"/> is <see langword="null" />.
		/// </exception>
		public abstract void Accept (BodyPartVisitor visitor);

		internal static void ValidatePartSpecifier (string partSpecifier)
		{
			if (partSpecifier == null)
				throw new ArgumentNullException (nameof (partSpecifier));

			char pc = '\0';

			for (int i = 0; i < partSpecifier.Length; i++) {
				char c = partSpecifier[i];

				if (!((c >= '0' && c <= '9') || c == '.') || (c == '.' && (pc == '.' || pc == '\0')))
					throw new ArgumentException ("Invalid part-specifier.", nameof (partSpecifier));

				pc = c;
			}

			if (pc == '.')
				throw new ArgumentException ("Invalid part-specifier.", nameof (partSpecifier));
		}

		internal static void Encode (StringBuilder builder, uint value)
		{
			builder.Append (value.ToString (CultureInfo.InvariantCulture));
		}

		internal static void Encode (StringBuilder builder, long value)
		{
			builder.Append (value.ToString (CultureInfo.InvariantCulture));
		}

		internal static void Encode (StringBuilder builder, string? value)
		{
			if (value != null)
				MimeUtils.AppendQuoted (builder, value);
			else
				builder.Append ("NIL");
		}

		internal static void Encode (StringBuilder builder, Uri? location)
		{
			// Note: Uri.ToString() returns an unescaped string which may no longer be well-formed.
			if (location != null)
				MimeUtils.AppendQuoted (builder, location.OriginalString);
			else
				builder.Append ("NIL");
		}

		internal static void Encode (StringBuilder builder, string[]? values)
		{
			if (values == null) {
				builder.Append ("NIL");
				return;
			}

			builder.Append ('(');

			for (int i = 0; i < values.Length; i++) {
				if (i > 0)
					builder.Append (' ');

				Encode (builder, values[i]);
			}

			builder.Append (')');
		}

		internal static void Encode (StringBuilder builder, IList<Parameter> parameters)
		{
			if (parameters == null || parameters.Count == 0) {
				builder.Append ("NIL");
				return;
			}

			builder.Append ('(');

			for (int i = 0; i < parameters.Count; i++) {
				if (i > 0)
					builder.Append (' ');

				Encode (builder, parameters[i].Name);
				builder.Append (' ');
				Encode (builder, parameters[i].Value);
			}

			builder.Append (')');
		}

		internal static void Encode (StringBuilder builder, ContentDisposition? disposition)
		{
			if (disposition == null) {
				builder.Append ("NIL");
				return;
			}

			builder.Append ('(');
			Encode (builder, disposition.Disposition);
			builder.Append (' ');
			Encode (builder, disposition.Parameters);
			builder.Append (')');
		}

		internal static void Encode (StringBuilder builder, ContentType contentType)
		{
			Encode (builder, contentType.MediaType);
			builder.Append (' ');
			Encode (builder, contentType.MediaSubtype);
			builder.Append (' ');
			Encode (builder, contentType.Parameters);
		}

		internal static void Encode (StringBuilder builder, BodyPartCollection parts)
		{
			if (parts == null || parts.Count == 0) {
				builder.Append ("NIL");
				return;
			}

			for (int i = 0; i < parts.Count; i++) {
				if (i > 0)
					builder.Append (' ');

				Encode (builder, parts[i]);
			}
		}

		internal static void Encode (StringBuilder builder, Envelope? envelope)
		{
			if (envelope == null) {
				builder.Append ("NIL");
				return;
			}

			envelope.Encode (builder);
		}

		internal static void Encode (StringBuilder builder, BodyPart? body)
		{
			var parents = new Stack<(BodyPart Part, int Index)> ();

			while (true) {
				if (body == null) {
					builder.Append ("NIL");
				} else {
					builder.Append ('(');

					// Only bypass Encode for built-in types; subclasses may override it.
					if (body.GetType () == typeof (BodyPartMultipart)) {
						var multipart = (BodyPartMultipart) body;

						if (multipart.BodyParts.Count > 0) {
							parents.Push ((multipart, 1));
							body = multipart.BodyParts[0];
							continue;
						}

						builder.Append ("NIL");
						multipart.EncodeFields (builder);
					} else if (body.GetType () == typeof (BodyPartMessage)) {
						var message = (BodyPartMessage) body;

						message.EncodePrefix (builder);
						parents.Push ((message, 0));
						body = message.Body;
						continue;
					} else {
						body.Encode (builder);
					}

					builder.Append (')');
				}

				while (true) {
					if (parents.Count == 0)
						return;

					var parent = parents.Pop ();

					if (parent.Part is BodyPartMultipart multipart) {
						if (parent.Index < multipart.BodyParts.Count) {
							builder.Append (' ');
							parents.Push ((multipart, parent.Index + 1));
							body = multipart.BodyParts[parent.Index];
							break;
						}

						multipart.EncodeFields (builder);
					} else {
						((BodyPartMessage) parent.Part).EncodeSuffix (builder);
					}

					builder.Append (')');
				}
			}
		}

		/// <summary>
		/// Encodes the <see cref="BodyPart"/> into the <see cref="System.Text.StringBuilder"/>.
		/// </summary>
		/// <remarks>
		/// Encodes the <see cref="BodyPart"/> into the <see cref="System.Text.StringBuilder"/>.
		/// </remarks>
		/// <param name="builder">The string builder.</param>
		protected abstract void Encode (StringBuilder builder);

		/// <summary>
		/// Returns a <see cref="System.String"/> that represents the current <see cref="MailKit.BodyPart"/>.
		/// </summary>
		/// <remarks>
		/// <para>Returns a <see cref="System.String"/> that represents the current <see cref="MailKit.BodyPart"/>.</para>
		/// <note type="note">The syntax of the string returned, while similar to IMAP's BODYSTRUCTURE syntax,
		/// is not completely compatible.</note>
		/// </remarks>
		/// <returns>A <see cref="System.String"/> that represents the current <see cref="MailKit.BodyPart"/>.</returns>
		public override string ToString ()
		{
			var builder = new StringBuilder ();

			Encode (builder, this);

			return builder.ToString ();
		}

		static bool IsNIL (string text, int index)
		{
			return string.Compare (text, index, "NIL", 0, 3, StringComparison.Ordinal) == 0;
		}

		static bool TryParse (string text, ref int index, out uint value)
		{
			while (index < text.Length && text[index] == ' ')
				index++;

			int startIndex = index;

			value = 0;

			while (index < text.Length && text[index] >= '0' && text[index] <= '9') {
				uint digit = (uint) (text[index++] - '0');

				if (value > (uint.MaxValue - digit) / 10)
					return false;

				value = (value * 10) + digit;
			}

			return index > startIndex;
		}

		static bool TryParse (string text, ref int index, out long value)
		{
			while (index < text.Length && text[index] == ' ')
				index++;

			int startIndex = index;

			value = 0;

			while (index < text.Length && text[index] >= '0' && text[index] <= '9') {
				long digit = text[index++] - '0';

				if (value > (long.MaxValue - digit) / 10)
					return false;

				value = (value * 10) + digit;
			}

			return index > startIndex;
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

		static bool TryParse (string text, ref int index, out string[]? values)
		{
			values = null;

			while (index < text.Length && text[index] == ' ')
				index++;

			if (index >= text.Length)
				return false;

			if (text[index] != '(') {
				if (index + 3 <= text.Length && IsNIL (text, index)) {
					index += 3;
					return true;
				}

				return false;
			}

			index++;

			if (index >= text.Length)
				return false;

			var list = new List<string> ();

			do {
				if (text[index] == ')')
					break;

				if (!TryParse (text, ref index, out string? value))
					return false;

				if (value != null)
					list.Add (value);
			} while (index < text.Length);

			if (index >= text.Length || text[index] != ')')
				return false;

			values = list.ToArray ();
			index++;

			return true;
		}

		static bool TryParse (string text, ref int index, out Uri? uri)
		{
			uri = null;

			if (!TryParse (text, ref index, out string? nstring))
				return false;

			if (!string.IsNullOrEmpty (nstring)) {
				if (Uri.IsWellFormedUriString (nstring, UriKind.Absolute))
					uri = new Uri (nstring, UriKind.Absolute);
				else if (Uri.IsWellFormedUriString (nstring, UriKind.Relative))
					uri = new Uri (nstring, UriKind.Relative);
				else
					Uri.TryCreate (nstring, UriKind.RelativeOrAbsolute, out uri);
			}

			return true;
		}

		static bool TryParse (string text, ref int index, [NotNullWhen (true)] out IList<Parameter>? parameters)
		{
			parameters = null;

			while (index < text.Length && text[index] == ' ')
				index++;

			if (index >= text.Length)
				return false;

			if (text[index] != '(') {
				if (index + 3 <= text.Length && IsNIL (text, index)) {
					parameters = new List<Parameter> ();
					index += 3;
					return true;
				}

				return false;
			}

			index++;

			if (index >= text.Length)
				return false;

			parameters = new List<Parameter> ();

			do {
				if (text[index] == ')')
					break;

				if (!TryParse (text, ref index, out string? name) || name == null)
					return false;

				if (!TryParse (text, ref index, out string? value) || value == null)
					return false;

				try {
					parameters.Add (new Parameter (name, value));
				} catch (ArgumentException) {
					// invalid parameter name
					return false;
				}
			} while (index < text.Length);

			if (index >= text.Length || text[index] != ')')
				return false;

			index++;

			return true;
		}

		static bool TryAddParameters (ParameterList list, IList<Parameter> parameters)
		{
			try {
				foreach (var param in parameters)
					list.Add (param);
			} catch (ArgumentException) {
				// duplicate parameter name
				return false;
			}

			return true;
		}

		static bool TryParse (string text, ref int index, out ContentDisposition? disposition)
		{
			disposition = null;

			while (index < text.Length && text[index] == ' ')
				index++;

			if (index >= text.Length)
				return false;

			if (text[index] != '(') {
				if (index + 3 <= text.Length && IsNIL (text, index)) {
					index += 3;
					return true;
				}

				return false;
			}

			index++;

			if (!TryParse (text, ref index, out string? value) || value == null)
				return false;

			if (!TryParse (text, ref index, out IList<Parameter>? parameters))
				return false;

			if (index >= text.Length || text[index] != ')')
				return false;

			index++;

			try {
				disposition = new ContentDisposition (value);
			} catch (ArgumentException) {
				// invalid disposition value
				return false;
			}

			return TryAddParameters (disposition.Parameters, parameters);
		}

		static bool TryParse (string text, ref int index, bool multipart, [NotNullWhen (true)] out ContentType? contentType)
		{
			string? type, subtype;

			contentType = null;

			while (index < text.Length && text[index] == ' ')
				index++;

			if (index >= text.Length)
				return false;

			if (!multipart) {
				if (!TryParse (text, ref index, out type))
					return false;
			} else {
				type = "multipart";
			}

			if (!TryParse (text, ref index, out subtype))
				return false;

			if (!TryParse (text, ref index, out IList<Parameter>? parameters))
				return false;

			try {
				contentType = new ContentType (type ?? "application", subtype ?? "octet-stream");
			} catch (ArgumentException) {
				return false;
			}

			return TryAddParameters (contentType.Parameters, parameters);
		}

		static bool TryParseMultipart (string text, ref int index, BodyPartMultipart multipart)
		{
			if (!TryParse (text, ref index, true, out var contentType))
				return false;

			multipart.ContentType = contentType;

			if (!TryParse (text, ref index, out ContentDisposition? disposition))
				return false;

			multipart.ContentDisposition = disposition;

			if (!TryParse (text, ref index, out string[]? languages))
				return false;

			multipart.ContentLanguage = languages;

			if (!TryParse (text, ref index, out Uri? location))
				return false;

			multipart.ContentLocation = location;

			if (index >= text.Length || text[index] != ')')
				return false;

			index++;

			return true;
		}

		static bool TryParseBodyPart (string text, ref int index, string path, out BodyPart? part, out bool hasChildren)
		{
			ContentDisposition? disposition;
			ContentType? contentType;
			string[]? array;
			Uri? location;

			part = null;
			hasChildren = false;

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

			if (index >= text.Length)
				return false;

			if (text[index] == '(' || IsNIL (text, index)) {
				// The subtype is stored after the children and is set by TryParseMultipart.
				var multipart = new BodyPartMultipart (new ContentType ("multipart", "mixed"), path);

				part = multipart;

				if (text[index] == '(') {
					hasChildren = true;
					return true;
				}

				index += "NIL".Length;

				return TryParseMultipart (text, ref index, multipart);
			} else {
				string? id, description, encoding, md5;

				if (!TryParse (text, ref index, false, out contentType))
					return false;

				if (!TryParse (text, ref index, out id))
					return false;

				if (!TryParse (text, ref index, out description))
					return false;

				if (!TryParse (text, ref index, out encoding))
					return false;

				if (!TryParse (text, ref index, out uint octets))
					return false;

				if (!TryParse (text, ref index, out md5))
					return false;

				if (!TryParse (text, ref index, out disposition))
					return false;

				if (!TryParse (text, ref index, out array))
					return false;

				if (!TryParse (text, ref index, out location))
					return false;

				while (index < text.Length && text[index] == ' ')
					index++;

				if (index >= text.Length)
					return false;

				// Note: Determine the type of body part based on the extension data that follows rather than
				// on the Content-Type so that parts round-trip even when the type does not match the class.
				BodyPartBasic basic;

				if (text[index] == ')') {
					basic = new BodyPartBasic (contentType, path);
				} else if (text[index] >= '0' && text[index] <= '9') {
					if (!TryParse (text, ref index, out long lines))
						return false;

					basic = new BodyPartText (contentType, path) { Lines = lines };
				} else {
					if (!Envelope.TryParse (text, ref index, out Envelope? envelope))
						return false;

					basic = new BodyPartMessage (contentType, path) {
						Envelope = envelope
					};

					hasChildren = true;
				}

				basic.ContentId = id;
				basic.ContentDescription = description;
				basic.ContentTransferEncoding = encoding;
				basic.Octets = octets;
				basic.ContentMd5 = md5;
				basic.ContentDisposition = disposition;
				basic.ContentLanguage = array;
				basic.ContentLocation = location;

				part = basic;
			}

			if (hasChildren)
				return true;

			if (index >= text.Length || text[index] != ')')
				return false;

			index++;

			return true;
		}

		internal void SetChildPartSpecifier ((BodyPart Parent, int Index) position)
		{
			var (parent, index) = position;

			// Embedded message bodies keep the message's path; only multipart children add a level.
			if (parent is BodyPartMessage) {
				partSpecifier = parent.partSpecifier;
				partPath = parent.partPath;
			} else {
				if (parent.partPath == null && parent.partSpecifier is { Length: > 0 } prefix)
					parent.partPath = new PartPath (null, prefix);

				partPath = new PartPath (parent.partPath, index.ToString (CultureInfo.InvariantCulture));
				partSpecifier = null;
			}
		}

		static bool TryParse (string text, ref int index, string path, out BodyPart? part)
		{
			var parents = new Stack<(BodyPart Part, int Index)> ();

			part = null;

			do {
				if (!TryParseBodyPart (text, ref index, path, out var body, out bool hasChildren))
					return false;

				if (parents.Count > 0)
					body?.SetChildPartSpecifier (parents.Peek ());

				if (hasChildren && body != null) {
					parents.Push ((body, 1));
					continue;
				}

				do {
					if (parents.Count == 0) {
						part = body;
						return true;
					}

					var (parent, childIndex) = parents.Pop ();

					if (parent is BodyPartMultipart multipart) {
						if (body != null)
							multipart.BodyParts.Add (body);

						while (index < text.Length && text[index] == ' ')
							index++;

						if (index >= text.Length)
							return false;

						if (text[index] == '(') {
							parents.Push ((parent, childIndex + 1));
							break;
						}

						if (!TryParseMultipart (text, ref index, multipart))
							return false;
					} else {
						var message = (BodyPartMessage) parent;

						message.Body = body;

						if (!TryParse (text, ref index, out long lines))
							return false;

						message.Lines = lines;

						if (index >= text.Length || text[index] != ')')
							return false;

						index++;
					}

					body = parent;
				} while (true);
			} while (true);
		}

		/// <summary>
		/// Tries to parse the given text into a new <see cref="MailKit.BodyPart"/> instance.
		/// </summary>
		/// <remarks>
		/// <para>Parses a body part from the specified text.</para>
		/// <note type="note">This syntax, while similar to IMAP's BODYSTRUCTURE syntax, is not completely
		/// compatible.</note>
		/// </remarks>
		/// <returns><see langword="true" /> if the body part was successfully parsed; otherwise, <see langword="false" />.</returns>
		/// <param name="text">The text to parse.</param>
		/// <param name="part">The parsed body part.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="text"/> is <see langword="null" />.
		/// </exception>
		public static bool TryParse (string text, out BodyPart? part)
		{
			if (text == null)
				throw new ArgumentNullException (nameof (text));

			int index = 0;

			return TryParse (text, ref index, string.Empty, out part) && index == text.Length;
		}
	}
}
