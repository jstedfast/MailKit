//
// ImapToken.cs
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
using System.Globalization;

using MimeKit.Utils;

namespace MailKit.Net.Imap {
	enum ImapTokenType {
		NoData        = -7,
		Error         = -6,
		Nil           = -5,
		Atom          = -4,
		Flag          = -3,
		QString       = -2,
		Literal       = -1,

		// character tokens:
		Eoln          = (int) '\n',
		OpenParen     = (int) '(',
		CloseParen    = (int) ')',
		Asterisk      = (int) '*',
		OpenBracket   = (int) '[',
		CloseBracket  = (int) ']',
	}

	class ImapToken
	{
		public static readonly ImapToken Plus = new ImapToken (ImapTokenType.Atom, "+");
		public static readonly ImapToken Asterisk = new ImapToken (ImapTokenType.Asterisk, '*');
		public static readonly ImapToken OpenParen = new ImapToken (ImapTokenType.OpenParen, '(');
		public static readonly ImapToken CloseParen = new ImapToken (ImapTokenType.CloseParen, ')');
		public static readonly ImapToken OpenBracket = new ImapToken (ImapTokenType.OpenBracket, '[');
		public static readonly ImapToken CloseBracket = new ImapToken (ImapTokenType.CloseBracket, ']');
		public static readonly ImapToken Nil = new ImapToken (ImapTokenType.Nil, "NIL");
		public static readonly ImapToken Eoln = new ImapToken (ImapTokenType.Eoln, '\n');

		static readonly ImapToken Answered = new ImapToken (ImapTokenType.Flag, "\\Answered");
		static readonly ImapToken Deleted = new ImapToken (ImapTokenType.Flag, "\\Deleted");
		static readonly ImapToken Draft = new ImapToken (ImapTokenType.Flag, "\\Draft");
		static readonly ImapToken Flagged = new ImapToken (ImapTokenType.Flag, "\\Flagged");
		static readonly ImapToken Recent = new ImapToken (ImapTokenType.Flag, "\\Recent");
		static readonly ImapToken Seen = new ImapToken (ImapTokenType.Flag, "\\Seen");
		static readonly ImapToken Wildcard = new ImapToken (ImapTokenType.Flag, "\\*");

		// Indexed by the three lowercase bits (N = 4, I = 2, L = 1).
		static readonly ImapToken[] NilTokens = {
			Nil, new ImapToken (ImapTokenType.Nil, "NIl"),
			new ImapToken (ImapTokenType.Nil, "NiL"), new ImapToken (ImapTokenType.Nil, "Nil"),
			new ImapToken (ImapTokenType.Nil, "nIL"), new ImapToken (ImapTokenType.Nil, "nIl"),
			new ImapToken (ImapTokenType.Nil, "niL"), new ImapToken (ImapTokenType.Nil, "nil")
		};

		static readonly ImapToken Ok = new ImapToken (ImapTokenType.Atom, "OK");
		static readonly ImapToken Fetch = new ImapToken (ImapTokenType.Atom, "FETCH");
		//static readonly ImapToken Annotation = new ImapToken (ImapTokenType.Atom, "ANNOTATION");
		static readonly ImapToken Body = new ImapToken (ImapTokenType.Atom, "BODY");
		static readonly ImapToken BodyStructure = new ImapToken (ImapTokenType.Atom, "BODYSTRUCTURE");
		//static readonly ImapToken EmailId = new ImapToken (ImapTokenType.Atom, "EMAILID");
		static readonly ImapToken Envelope = new ImapToken (ImapTokenType.Atom, "ENVELOPE");
		static readonly ImapToken Flags = new ImapToken (ImapTokenType.Atom, "FLAGS");
		//static readonly ImapToken Header = new ImapToken (ImapTokenType.Atom, "HEADER");
		static readonly ImapToken HeaderFields = new ImapToken (ImapTokenType.Atom, "HEADER.FIELDS");
		static readonly ImapToken InternalDate = new ImapToken (ImapTokenType.Atom, "INTERNALDATE");
		static readonly ImapToken ModSeq = new ImapToken (ImapTokenType.Atom, "MODSEQ");
		static readonly ImapToken References = new ImapToken (ImapTokenType.Atom, "REFERENCES");
		static readonly ImapToken Rfc822Size = new ImapToken (ImapTokenType.Atom, "RFC822.SIZE");
		//static readonly ImapToken SaveDate = new ImapToken (ImapTokenType.Atom, "SAVEDATE");
		//static readonly ImapToken ThreadId = new ImapToken (ImapTokenType.Atom, "THREADID");
		static readonly ImapToken Uid = new ImapToken (ImapTokenType.Atom, "UID");
		static readonly ImapToken XGMLabels = new ImapToken (ImapTokenType.Atom, "X-GM-LABELS");
		static readonly ImapToken XGMMsgId = new ImapToken (ImapTokenType.Atom, "X-GM-MSGID");
		static readonly ImapToken XGMThrId = new ImapToken (ImapTokenType.Atom, "X-GM-THRID");

		public readonly ImapTokenType Type;
		public readonly object Value;

		ImapToken (ImapTokenType type, object value)
		{
			Value = value;
			Type = type;

			//System.Console.WriteLine ("token: {0}", this);
		}

		public static ImapToken Create (ImapTokenType type, char c)
		{
			switch (type) {
			case ImapTokenType.Asterisk: return Asterisk;
			case ImapTokenType.OpenParen: return OpenParen;
			case ImapTokenType.CloseParen: return CloseParen;
			case ImapTokenType.OpenBracket: return OpenBracket;
			case ImapTokenType.CloseBracket: return CloseBracket;
			case ImapTokenType.Eoln: return Eoln;
			}

			return new ImapToken (type, c);
		}

		public static ImapToken Create (ImapTokenType type, long literalLength)
		{
			return new ImapToken (type, literalLength);
		}

		static bool EqualsLowercaseAscii (ReadOnlySpan<byte> text, ReadOnlySpan<byte> lowercase)
		{
			if (text.Length != lowercase.Length)
				return false;

			for (int i = 0; i < text.Length; i++) {
				var c = text[i];

				if (c >= 'A' && c <= 'Z')
					c += 0x20;

				if (c != lowercase[i])
					return false;
			}

			return true;
		}

		static ImapToken? GetCommonFlag (ReadOnlySpan<byte> text)
		{
			switch (text.Length) {
			case 2: return text.SequenceEqual ("\\*"u8) ? Wildcard : null;
			case 5: return EqualsLowercaseAscii (text, "\\seen"u8) ? Seen : null;
			case 6: return EqualsLowercaseAscii (text, "\\draft"u8) ? Draft : null;
			case 7: return EqualsLowercaseAscii (text, "\\recent"u8) ? Recent : null;
			case 8:
				if (EqualsLowercaseAscii (text, "\\deleted"u8))
					return Deleted;
				return EqualsLowercaseAscii (text, "\\flagged"u8) ? Flagged : null;
			case 9: return EqualsLowercaseAscii (text, "\\answered"u8) ? Answered : null;
			default: return null;
			}
		}

		static ImapToken? GetCommonAtom (ReadOnlySpan<byte> text)
		{
			switch (text.Length) {
			case 1: return text[0] == '+' ? Plus : null;
			case 2: return text.SequenceEqual ("OK"u8) ? Ok : null;
			case 3:
				if (text.SequenceEqual ("UID"u8))
					return Uid;
				if (EqualsLowercaseAscii (text, "nil"u8))
					return NilTokens[(text[0] == 'n' ? 4 : 0) | (text[1] == 'i' ? 2 : 0) | (text[2] == 'l' ? 1 : 0)];
				return null;
			case 4: return text.SequenceEqual ("BODY"u8) ? Body : null;
			case 5:
				if (text.SequenceEqual ("FETCH"u8))
					return Fetch;
				return text.SequenceEqual ("FLAGS"u8) ? Flags : null;
			case 6: return text.SequenceEqual ("MODSEQ"u8) ? ModSeq : null;
			case 8: return text.SequenceEqual ("ENVELOPE"u8) ? Envelope : null;
			case 10:
				if (text.SequenceEqual ("REFERENCES"u8))
					return References;
				if (text.SequenceEqual ("X-GM-MSGID"u8))
					return XGMMsgId;
				return text.SequenceEqual ("X-GM-THRID"u8) ? XGMThrId : null;
			case 11:
				if (text.SequenceEqual ("RFC822.SIZE"u8))
					return Rfc822Size;
				return text.SequenceEqual ("X-GM-LABELS"u8) ? XGMLabels : null;
			case 12: return text.SequenceEqual ("INTERNALDATE"u8) ? InternalDate : null;
			case 13:
				if (text.SequenceEqual ("BODYSTRUCTURE"u8))
					return BodyStructure;
				return text.SequenceEqual ("HEADER.FIELDS"u8) ? HeaderFields : null;
			default: return null;
			}
		}

		public static ImapToken Create (ImapTokenType type, ByteArrayBuilder builder)
		{
			ImapToken? token = null;

			switch (type) {
			case ImapTokenType.Flag:
				token = GetCommonFlag (builder.AsSpan ());
				break;
			case ImapTokenType.Atom:
				token = GetCommonAtom (builder.AsSpan ());
				break;
			}

			return token ?? new ImapToken (type, builder.ToString ());
		}

		public static ImapToken Create (ImapTokenType type, string value)
		{
			return new ImapToken (type, value);
		}

		public override string ToString ()
		{
			switch (Type) {
			case ImapTokenType.NoData:       return "<no data>";
			case ImapTokenType.Nil:          return (string) Value;
			case ImapTokenType.Atom:         return (string) Value;
			case ImapTokenType.Flag:         return (string) Value;
			case ImapTokenType.QString:      return MimeUtils.Quote ((string) Value);
			case ImapTokenType.Literal:      return string.Format (CultureInfo.InvariantCulture, "{{{0}}}", (long) Value);
			case ImapTokenType.Eoln:         return "'\\n'";
			case ImapTokenType.OpenParen:    return "'('";
			case ImapTokenType.CloseParen:   return "')'";
			case ImapTokenType.Asterisk:     return "'*'";
			case ImapTokenType.OpenBracket:  return "'['";
			case ImapTokenType.CloseBracket: return "']'";
			default:                         return string.Format (CultureInfo.InvariantCulture, "[{0}: '{1}']", Type, Value);
			}
		}
	}
}
