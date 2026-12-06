//
// ImapFolderSearch.cs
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
using System.Linq;
using System.Text;
using System.Threading;
using System.Globalization;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

using MailKit.Search;

namespace MailKit.Net.Imap
{
	public partial class ImapFolder
	{
		static bool IsAscii (string text)
		{
			for (int i = 0; i < text.Length; i++) {
				if (text[i] > 127)
					return false;
			}

			return true;
		}

		static string FormatDateTime (DateTime date)
		{
			return date.ToString ("d-MMM-yyyy", CultureInfo.InvariantCulture);
		}

		bool IsBadCharset (ImapCommand ic, string? charset)
		{
			// Note: if `charset` is null, then the charset is actually US-ASCII...
			return ic.Response == ImapCommandResponse.No &&
				ic.RespCodes.Any (rc => rc.Type == ImapResponseCodeType.BadCharset) &&
				charset != null && !Engine.SupportedCharsets.Contains (charset);
		}

		void AddTextArgument (StringBuilder builder, List<object> args, string text, ref string? charset)
		{
			if (IsAscii (text)) {
				builder.Append ("%S");
				args.Add (text);
				return;
			}

			if (Engine.SupportedCharsets.Contains ("UTF-8")) {
				builder.Append ("%S");
				charset = "UTF-8";
				args.Add (text);
				return;
			}

			// force the text into US-ASCII...
			var buffer = new byte[text.Length];
			for (int i = 0; i < text.Length; i++)
				buffer[i] = (byte) text[i];

			builder.Append ("%L");
			args.Add (buffer);
		}

		void AddKeywordArgument (StringBuilder builder, List<object> args, string text, ref string? charset)
		{
			// Note: Technically, the IMAP RFC states that keywords are not allowed to start with '\',
			// but some non-rfc-compliant IMAP servers do it anyway, so we need to allow it here.
			// See https://github.com/jstedfast/MailKit/issues/1906 for details.
			int startIndex = text[0] == '\\' ? 1 : 0;
			bool isAtom = true;

			for (int i = startIndex; i < text.Length; i++) {
				if (!ImapCommand.IsAtom (text[i])) {
					isAtom = false;
					break;
				}
			}

			if (isAtom) {
				builder.Append ("%s");
				args.Add (text);
			} else {
				AddTextArgument (builder, args, text, ref charset);
			}
		}

		void BuildQuery (StringBuilder builder, SearchQuery query, List<object> args, bool parens, ref string? charset)
		{
			AnnotationSearchQuery annotation;
			NumericSearchQuery numeric;
			FilterSearchQuery filter;
			HeaderSearchQuery header;
			BinarySearchQuery binary;
			UnarySearchQuery unary;
			DateSearchQuery date;
			TextSearchQuery text;
			UidSearchQuery uid;

			switch (query.Term) {
			case SearchTerm.All:
				builder.Append ("ALL");
				break;
			case SearchTerm.And:
				binary = (BinarySearchQuery) query;
				if (parens)
					builder.Append ('(');
				BuildQuery (builder, binary.Left, args, false, ref charset);
				builder.Append (' ');
				BuildQuery (builder, binary.Right, args, false, ref charset);
				if (parens)
					builder.Append (')');
				break;
			case SearchTerm.Annotation:
				if (!Engine.Capabilities.Contains (ImapCapability.Annotate))
					throw new NotSupportedException ("The ANNOTATION search term is not supported by the IMAP server.");

				annotation = (AnnotationSearchQuery) query;
				builder.Append ("ANNOTATION %S %S %S");
				args.Add (annotation.Entry.Entry);
				args.Add (annotation.Attribute.Specifier);
				args.Add (annotation.Value);
				break;
			case SearchTerm.Answered:
				builder.Append ("ANSWERED");
				break;
			case SearchTerm.BccContains:
				text = (TextSearchQuery) query;
				builder.Append ("BCC ");
				AddTextArgument (builder, args, text.Text, ref charset);
				break;
			case SearchTerm.BodyContains:
				text = (TextSearchQuery) query;
				builder.Append ("BODY ");
				AddTextArgument (builder, args, text.Text, ref charset);
				break;
			case SearchTerm.CcContains:
				text = (TextSearchQuery) query;
				builder.Append ("CC ");
				AddTextArgument (builder, args, text.Text, ref charset);
				break;
			case SearchTerm.Deleted:
				builder.Append ("DELETED");
				break;
			case SearchTerm.DeliveredAfter:
				date = (DateSearchQuery) query;
				builder.Append ("SINCE ");
				builder.Append (FormatDateTime (date.Date));
				break;
			case SearchTerm.DeliveredBefore:
				date = (DateSearchQuery) query;
				builder.Append ("BEFORE ");
				builder.Append (FormatDateTime (date.Date));
				break;
			case SearchTerm.DeliveredOn:
				date = (DateSearchQuery) query;
				builder.Append ("ON ");
				builder.Append (FormatDateTime (date.Date));
				break;
			case SearchTerm.Draft:
				builder.Append ("DRAFT");
				break;
			case SearchTerm.Filter:
				if (!Engine.Capabilities.Contains (ImapCapability.Filters))
					throw new NotSupportedException ("The FILTER search term is not supported by the IMAP server.");

				filter = (FilterSearchQuery) query;
				builder.Append ("FILTER %S");
				args.Add (filter.Name);
				break;
			case SearchTerm.Flagged:
				builder.Append ("FLAGGED");
				break;
			case SearchTerm.FromContains:
				text = (TextSearchQuery) query;
				builder.Append ("FROM ");
				AddTextArgument (builder, args, text.Text, ref charset);
				break;
			case SearchTerm.Fuzzy:
				if (!Engine.Capabilities.Contains (ImapCapability.FuzzySearch))
					throw new NotSupportedException ("The FUZZY search term is not supported by the IMAP server.");

				builder.Append ("FUZZY ");
				unary = (UnarySearchQuery) query;
				BuildQuery (builder, unary.Operand, args, true, ref charset);
				break;
			case SearchTerm.HeaderContains:
				header = (HeaderSearchQuery) query;
				builder.Append ("HEADER %S ");
				args.Add (header.Field);
				AddTextArgument (builder, args, header.Value, ref charset);
				break;
			case SearchTerm.Keyword:
				text = (TextSearchQuery) query;
				builder.Append ("KEYWORD ");
				AddKeywordArgument (builder, args, text.Text, ref charset);
				break;
			case SearchTerm.LargerThan:
				numeric = (NumericSearchQuery) query;
				builder.Append ("LARGER ");
				builder.Append (numeric.Value.ToString (CultureInfo.InvariantCulture));
				break;
			case SearchTerm.MessageContains:
				text = (TextSearchQuery) query;
				builder.Append ("TEXT ");
				AddTextArgument (builder, args, text.Text, ref charset);
				break;
			case SearchTerm.ModSeq:
				numeric = (NumericSearchQuery) query;
				builder.Append ("MODSEQ ");
				builder.Append (numeric.Value.ToString (CultureInfo.InvariantCulture));
				break;
			case SearchTerm.New:
				builder.Append ("NEW");
				break;
			case SearchTerm.Not:
				builder.Append ("NOT ");
				unary = (UnarySearchQuery) query;
				BuildQuery (builder, unary.Operand, args, true, ref charset);
				break;
			case SearchTerm.NotAnswered:
				builder.Append ("UNANSWERED");
				break;
			case SearchTerm.NotDeleted:
				builder.Append ("UNDELETED");
				break;
			case SearchTerm.NotDraft:
				builder.Append ("UNDRAFT");
				break;
			case SearchTerm.NotFlagged:
				builder.Append ("UNFLAGGED");
				break;
			case SearchTerm.NotKeyword:
				text = (TextSearchQuery) query;
				builder.Append ("UNKEYWORD ");
				AddKeywordArgument (builder, args, text.Text, ref charset);
				break;
			case SearchTerm.NotRecent:
				builder.Append ("OLD");
				break;
			case SearchTerm.NotSeen:
				builder.Append ("UNSEEN");
				break;
			case SearchTerm.Older:
				if (!Engine.Capabilities.Contains (ImapCapability.Within))
					throw new NotSupportedException ("The OLDER search term is not supported by the IMAP server.");

				numeric = (NumericSearchQuery) query;
				builder.Append ("OLDER ");
				builder.Append (numeric.Value.ToString (CultureInfo.InvariantCulture));
				break;
			case SearchTerm.Or:
				builder.Append ("OR ");
				binary = (BinarySearchQuery) query;
				BuildQuery (builder, binary.Left, args, true, ref charset);
				builder.Append (' ');
				BuildQuery (builder, binary.Right, args, true, ref charset);
				break;
			case SearchTerm.Recent:
				builder.Append ("RECENT");
				break;
			case SearchTerm.SaveDateSupported:
				if (!Engine.Capabilities.Contains (ImapCapability.SaveDate))
					throw new NotSupportedException ("The SAVEDATESUPPORTED search term is not supported by the IMAP server.");

				builder.Append ("SAVEDATESUPPORTED");
				break;
			case SearchTerm.SavedBefore:
				if (!Engine.Capabilities.Contains (ImapCapability.SaveDate))
					throw new NotSupportedException ("The SAVEDBEFORE search term is not supported by the IMAP server.");

				date = (DateSearchQuery) query;
				builder.Append ("SAVEDBEFORE ");
				builder.Append (FormatDateTime (date.Date));
				break;
			case SearchTerm.SavedOn:
				if (!Engine.Capabilities.Contains (ImapCapability.SaveDate))
					throw new NotSupportedException ("The SAVEDON search term is not supported by the IMAP server.");

				date = (DateSearchQuery) query;
				builder.Append ("SAVEDON ");
				builder.Append (FormatDateTime (date.Date));
				break;
			case SearchTerm.SavedSince:
				if (!Engine.Capabilities.Contains (ImapCapability.SaveDate))
					throw new NotSupportedException ("The SAVEDSINCE search term is not supported by the IMAP server.");

				date = (DateSearchQuery) query;
				builder.Append ("SAVEDSINCE ");
				builder.Append (FormatDateTime (date.Date));
				break;
			case SearchTerm.Seen:
				builder.Append ("SEEN");
				break;
			case SearchTerm.SentBefore:
				date = (DateSearchQuery) query;
				builder.Append ("SENTBEFORE ");
				builder.Append (FormatDateTime (date.Date));
				break;
			case SearchTerm.SentOn:
				date = (DateSearchQuery) query;
				builder.Append ("SENTON ");
				builder.Append (FormatDateTime (date.Date));
				break;
			case SearchTerm.SentSince:
				date = (DateSearchQuery) query;
				builder.Append ("SENTSINCE ");
				builder.Append (FormatDateTime (date.Date));
				break;
			case SearchTerm.SmallerThan:
				numeric = (NumericSearchQuery) query;
				builder.Append ("SMALLER ");
				builder.Append (numeric.Value.ToString (CultureInfo.InvariantCulture));
				break;
			case SearchTerm.SubjectContains:
				text = (TextSearchQuery) query;
				builder.Append ("SUBJECT ");
				AddTextArgument (builder, args, text.Text, ref charset);
				break;
			case SearchTerm.ToContains:
				text = (TextSearchQuery) query;
				builder.Append ("TO ");
				AddTextArgument (builder, args, text.Text, ref charset);
				break;
			case SearchTerm.Uid:
				uid = (UidSearchQuery) query;
				builder.Append ("UID ");
				builder.Append (UniqueIdSet.ToString (uid.Uids));
				break;
			case SearchTerm.Younger:
				if (!Engine.Capabilities.Contains (ImapCapability.Within))
					throw new NotSupportedException ("The YOUNGER search term is not supported by the IMAP server.");

				numeric = (NumericSearchQuery) query;
				builder.Append ("YOUNGER ");
				builder.Append (numeric.Value.ToString (CultureInfo.InvariantCulture));
				break;
			case SearchTerm.GMailMessageId:
				if (!Engine.Capabilities.Contains (ImapCapability.GMailExt1))
					throw new NotSupportedException ("The X-GM-MSGID search term is not supported by the IMAP server.");

				numeric = (NumericSearchQuery) query;
				builder.Append ("X-GM-MSGID ");
				builder.Append (numeric.Value.ToString (CultureInfo.InvariantCulture));
				break;
			case SearchTerm.GMailThreadId:
				if (!Engine.Capabilities.Contains (ImapCapability.GMailExt1))
					throw new NotSupportedException ("The X-GM-THRID search term is not supported by the IMAP server.");

				numeric = (NumericSearchQuery) query;
				builder.Append ("X-GM-THRID ");
				builder.Append (numeric.Value.ToString (CultureInfo.InvariantCulture));
				break;
			case SearchTerm.GMailLabels:
				if (!Engine.Capabilities.Contains (ImapCapability.GMailExt1))
					throw new NotSupportedException ("The X-GM-LABELS search term is not supported by the IMAP server.");

				text = (TextSearchQuery) query;
				builder.Append ("X-GM-LABELS ");
				AddTextArgument (builder, args, text.Text, ref charset);
				break;
			case SearchTerm.GMailRaw:
				if (!Engine.Capabilities.Contains (ImapCapability.GMailExt1))
					throw new NotSupportedException ("The X-GM-RAW search term is not supported by the IMAP server.");

				text = (TextSearchQuery) query;
				builder.Append ("X-GM-RAW ");
				AddTextArgument (builder, args, text.Text, ref charset);
				break;
			}
		}

		string BuildQueryExpression (SearchQuery query, List<object> args, out string? charset)
		{
			var builder = new StringBuilder ();

			charset = null;

			BuildQuery (builder, query, args, false, ref charset);

			return builder.ToString ();
		}

		string BuildSortOrder (IList<OrderBy> orderBy, List<object> args)
		{
			var builder = new StringBuilder ();

			builder.Append ('(');
			for (int i = 0; i < orderBy.Count; i++) {
				if (builder.Length > 1)
					builder.Append (' ');

				if (orderBy[i].Order == SortOrder.Descending)
					builder.Append ("REVERSE ");

				switch (orderBy[i].Type) {
				case OrderByType.Annotation:
					if (!Engine.Capabilities.Contains (ImapCapability.Annotate))
						throw new NotSupportedException ("The ANNOTATION search term is not supported by the IMAP server.");

					var annotation = (OrderByAnnotation) orderBy[i];
					builder.Append ("ANNOTATION %S %S");
					args.Add (annotation.Entry.Entry);
					args.Add (annotation.Attribute.Specifier);
					break;
				case OrderByType.Arrival:     builder.Append ("ARRIVAL"); break;
				case OrderByType.Index:       throw new NotSupportedException ("IMAP does not support INDEX as a secondary sort key.");
				case OrderByType.Cc:          builder.Append ("CC"); break;
				case OrderByType.Date:        builder.Append ("DATE"); break;
				case OrderByType.DisplayFrom:
					if (!Engine.Capabilities.Contains (ImapCapability.SortDisplay))
						throw new NotSupportedException ("The IMAP server does not support the SORT=DISPLAY extension.");

					builder.Append ("DISPLAYFROM");
					break;
				case OrderByType.DisplayTo:
					if (!Engine.Capabilities.Contains (ImapCapability.SortDisplay))
						throw new NotSupportedException ("The IMAP server does not support the SORT=DISPLAY extension.");

					builder.Append ("DISPLAYTO");
					break;
				case OrderByType.From:        builder.Append ("FROM"); break;
				case OrderByType.Size:        builder.Append ("SIZE"); break;
				case OrderByType.Subject:     builder.Append ("SUBJECT"); break;
				case OrderByType.To:          builder.Append ("TO"); break;
				}
			}
			builder.Append (')');

			return builder.ToString ();
		}

		static void ParseESearchResults (ImapEngine engine, ImapCommand ic, SearchResults results)
		{
			var token = engine.ReadToken (ic.CancellationToken);
			UniqueId? minValue = null, maxValue = null;
			var folder = ic.Folder!;
			bool hasCount = false;
			int parenDepth = 0;
			//bool uid = false;
			string atom, tag;

			if (token.Type == ImapTokenType.OpenParen) {
				// optional search correlator
				do {
					token = engine.ReadToken (ic.CancellationToken);

					if (token.Type == ImapTokenType.CloseParen)
						break;

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					atom = (string) token.Value;

					if (atom.Equals ("TAG", StringComparison.OrdinalIgnoreCase)) {
						token = engine.ReadToken (ic.CancellationToken);

						ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapTokenType.QString, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

						tag = (string) token.Value;

						if (tag != ic.Tag)
							throw new ImapProtocolException ("Unexpected TAG value in untagged ESEARCH response: " + tag, ProtocolErrorType.InvalidResponse);
					}
				} while (true);

				token = engine.ReadToken (ic.CancellationToken);
			}

			if (token.Type == ImapTokenType.Atom && ((string) token.Value).Equals ("UID", StringComparison.OrdinalIgnoreCase)) {
				token = engine.ReadToken (ic.CancellationToken);
				//uid = true;
			}

			do {
				if (token.Type == ImapTokenType.CloseParen) {
					if (parenDepth == 0)
						throw ImapEngine.UnexpectedToken (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					token = engine.ReadToken (ic.CancellationToken);
					parenDepth--;
				}

				if (token.Type == ImapTokenType.Eoln) {
					// unget the eoln token
					engine.UngetToken (token);
					break;
				}

				if (token.Type == ImapTokenType.OpenParen) {
					token = engine.ReadToken (ic.CancellationToken);
					parenDepth++;
				}

				ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

				atom = (string) token.Value;

				token = engine.ReadToken (ic.CancellationToken);

				if (atom.Equals ("RELEVANCY", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					results.Relevancy = new List<byte> ();

					do {
						var number = engine.Stream!.TryReadNumber (true, ic.CancellationToken, 100);
						if (number.HasValue) {
							results.Relevancy.Add ((byte) number.Value);
							continue;
						}

						token = engine.ReadToken (ic.CancellationToken);

						if (token.Type == ImapTokenType.CloseParen)
							break;

						var score = ImapEngine.ParseNumber (token, true, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

						if (score > 100)
							throw ImapEngine.UnexpectedToken (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

						results.Relevancy.Add ((byte) score);
					} while (true);
				} else if (atom.Equals ("MODSEQ", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					results.ModSeq = ImapEngine.ParseNumber64 (token, false, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
				} else if (atom.Equals ("COUNT", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					var count = ImapEngine.ParseNumber (token, false, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					results.Count = (int) count;
					hasCount = true;
				} else if (atom.Equals ("MIN", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					var min = ImapEngine.ParseNumber (token, true, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					results.Min = new UniqueId (folder.UidValidity, min);
				} else if (atom.Equals ("MAX", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					var max = ImapEngine.ParseNumber (token, true, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					results.Max = new UniqueId (folder.UidValidity, max);
				} else if (atom.Equals ("ALL", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					var uids = ImapEngine.ParseUidSet (token, folder.UidValidity, out minValue, out maxValue, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					if (!hasCount)
						results.Count = uids.Count;

					results.UniqueIds = uids;
				} else if (atom.Equals ("PARTIAL", StringComparison.OrdinalIgnoreCase)) {
					// RFC 9394: PARTIAL (<range> <uid-set or NIL>)
					ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					token = engine.ReadToken (ic.CancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					if (!PartialRange.TryParse ((string) token.Value, out var range))
						throw ImapEngine.UnexpectedToken (ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					results.Partial = range;

					token = engine.ReadToken (ic.CancellationToken);

					// Note: a NIL token indicates that no results correspond to the requested range.
					if (token.Type != ImapTokenType.Nil)
						results.UniqueIds = ImapEngine.ParseUidSet (token, folder.UidValidity, out _, out _, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					token = engine.ReadToken (ic.CancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);
				} else {
					throw ImapEngine.UnexpectedToken (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);
				}

				token = engine.ReadToken (ic.CancellationToken);
			} while (true);

			if (!results.Min.HasValue)
				results.Min = minValue;

			if (!results.Max.HasValue)
				results.Max = maxValue;
		}

		static async Task ParseESearchResultsAsync (ImapEngine engine, ImapCommand ic, SearchResults results)
		{
			var token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);
			UniqueId? minValue = null, maxValue = null;
			var folder = ic.Folder!;
			bool hasCount = false;
			int parenDepth = 0;
			//bool uid = false;
			string atom, tag;

			if (token.Type == ImapTokenType.OpenParen) {
				// optional search correlator
				do {
					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					if (token.Type == ImapTokenType.CloseParen)
						break;

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					atom = (string) token.Value;

					if (atom.Equals ("TAG", StringComparison.OrdinalIgnoreCase)) {
						token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

						ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapTokenType.QString, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

						tag = (string) token.Value;

						if (tag != ic.Tag)
							throw new ImapProtocolException ("Unexpected TAG value in untagged ESEARCH response: " + tag, ProtocolErrorType.InvalidResponse);
					}
				} while (true);

				token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);
			}

			if (token.Type == ImapTokenType.Atom && ((string) token.Value).Equals ("UID", StringComparison.OrdinalIgnoreCase)) {
				token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);
				//uid = true;
			}

			do {
				if (token.Type == ImapTokenType.CloseParen) {
					if (parenDepth == 0)
						throw ImapEngine.UnexpectedToken (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);
					parenDepth--;
				}

				if (token.Type == ImapTokenType.Eoln) {
					// unget the eoln token
					engine.UngetToken (token);
					break;
				}

				if (token.Type == ImapTokenType.OpenParen) {
					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);
					parenDepth++;
				}

				ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

				atom = (string) token.Value;

				token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

				if (atom.Equals ("RELEVANCY", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					results.Relevancy = new List<byte> ();

					do {
						var number = await engine.Stream!.TryReadNumberAsync (true, ic.CancellationToken, 100).ConfigureAwait (false);
						if (number.HasValue) {
							results.Relevancy.Add ((byte) number.Value);
							continue;
						}

						token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

						if (token.Type == ImapTokenType.CloseParen)
							break;

						var score = ImapEngine.ParseNumber (token, true, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

						if (score > 100)
							throw ImapEngine.UnexpectedToken (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

						results.Relevancy.Add ((byte) score);
					} while (true);
				} else if (atom.Equals ("MODSEQ", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					results.ModSeq = ImapEngine.ParseNumber64 (token, false, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
				} else if (atom.Equals ("COUNT", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					var count = ImapEngine.ParseNumber (token, false, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					results.Count = (int) count;
					hasCount = true;
				} else if (atom.Equals ("MIN", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					var min = ImapEngine.ParseNumber (token, true, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					results.Min = new UniqueId (folder.UidValidity, min);
				} else if (atom.Equals ("MAX", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					var max = ImapEngine.ParseNumber (token, true, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					results.Max = new UniqueId (folder.UidValidity, max);
				} else if (atom.Equals ("ALL", StringComparison.OrdinalIgnoreCase)) {
					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					var uids = ImapEngine.ParseUidSet (token, folder.UidValidity, out minValue, out maxValue, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					if (!hasCount)
						results.Count = uids.Count;

					results.UniqueIds = uids;
				} else if (atom.Equals ("PARTIAL", StringComparison.OrdinalIgnoreCase)) {
					// RFC 9394: PARTIAL (<range> <uid-set or NIL>)
					ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);

					if (!PartialRange.TryParse ((string) token.Value, out var range))
						throw ImapEngine.UnexpectedToken (ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					results.Partial = range;

					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					// Note: a NIL token indicates that no results correspond to the requested range.
					if (token.Type != ImapTokenType.Nil)
						results.UniqueIds = ImapEngine.ParseUidSet (token, folder.UidValidity, out _, out _, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);
				} else {
					throw ImapEngine.UnexpectedToken (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ESEARCH", token);
				}

				token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);
			} while (true);

			if (!results.Min.HasValue)
				results.Min = minValue;

			if (!results.Max.HasValue)
				results.Max = maxValue;
		}

		static Task UntaggedESearchHandler (ImapEngine engine, ImapCommand ic, int index, bool doAsync)
		{
			var results = (SearchResults) ic.UserData!;

			if (doAsync)
				return ParseESearchResultsAsync (engine, ic, results);

			ParseESearchResults (engine, ic, results);

			return Task.CompletedTask;
		}

		static void ParseSearchResults (ImapEngine engine, ImapCommand ic, SearchResults results)
		{
			var folder = ic.Folder!;
			var uids = results.UniqueIds;
			uint min = uint.MaxValue;
			uint uid, max = 0;
			ImapToken token;

			do {
				// keep reading UIDs until we get to the end of the line or until we get a "(MODSEQ ####)"
				var number = engine.Stream!.TryReadNumber (true, ic.CancellationToken);

				if (number.HasValue) {
					uid = number.Value;
				} else {
					token = engine.PeekToken (ic.CancellationToken);

					if (token.Type == ImapTokenType.Eoln || token.Type == ImapTokenType.OpenParen)
						break;

					token = engine.ReadToken (ic.CancellationToken);
					uid = ImapEngine.ParseNumber (token, true, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "SEARCH", token);
				}

				uids.Add (new UniqueId (folder.UidValidity, uid));
				min = Math.Min (min, uid);
				max = Math.Max (max, uid);
			} while (true);

			if (token.Type == ImapTokenType.OpenParen) {
				engine.ReadToken (ic.CancellationToken);

				do {
					token = engine.ReadToken (ic.CancellationToken);

					if (token.Type == ImapTokenType.CloseParen)
						break;

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "SEARCH", token);

					var atom = (string) token.Value;

					if (atom.Equals ("MODSEQ", StringComparison.OrdinalIgnoreCase)) {
						token = engine.ReadToken (ic.CancellationToken);

						results.ModSeq = ImapEngine.ParseNumber64 (token, false, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					}

					token = engine.PeekToken (ic.CancellationToken);
				} while (token.Type != ImapTokenType.Eoln);
			}

			results.UniqueIds = uids;
			results.Count = uids.Count;
			if (uids.Count > 0) {
				results.Min = new UniqueId (folder.UidValidity, min);
				results.Max = new UniqueId (folder.UidValidity, max);
			}
		}

		static async Task ParseSearchResultsAsync (ImapEngine engine, ImapCommand ic, SearchResults results)
		{
			var folder = ic.Folder!;
			var uids = results.UniqueIds;
			uint min = uint.MaxValue;
			uint uid, max = 0;
			ImapToken token;

			do {
				// keep reading UIDs until we get to the end of the line or until we get a "(MODSEQ ####)"
				var number = await engine.Stream!.TryReadNumberAsync (true, ic.CancellationToken).ConfigureAwait (false);

				if (number.HasValue) {
					uid = number.Value;
				} else {
					token = await engine.PeekTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					if (token.Type == ImapTokenType.Eoln || token.Type == ImapTokenType.OpenParen)
						break;

					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);
					uid = ImapEngine.ParseNumber (token, true, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "SEARCH", token);
				}

				uids.Add (new UniqueId (folder.UidValidity, uid));
				min = Math.Min (min, uid);
				max = Math.Max (max, uid);
			} while (true);

			if (token.Type == ImapTokenType.OpenParen) {
				await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

				do {
					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					if (token.Type == ImapTokenType.CloseParen)
						break;

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "SEARCH", token);

					var atom = (string) token.Value;

					if (atom.Equals ("MODSEQ", StringComparison.OrdinalIgnoreCase)) {
						token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

						results.ModSeq = ImapEngine.ParseNumber64 (token, false, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					}

					token = await engine.PeekTokenAsync (ic.CancellationToken).ConfigureAwait (false);
				} while (token.Type != ImapTokenType.Eoln);
			}

			results.UniqueIds = uids;
			results.Count = uids.Count;
			if (uids.Count > 0) {
				results.Min = new UniqueId (folder.UidValidity, min);
				results.Max = new UniqueId (folder.UidValidity, max);
			}
		}

		static Task UntaggedSearchHandler (ImapEngine engine, ImapCommand ic, int index, bool doAsync)
		{
			var results = (SearchResults) ic.UserData!;

			if (doAsync)
				return ParseSearchResultsAsync (engine, ic, results);

			ParseSearchResults (engine, ic, results);

			return Task.CompletedTask;
		}

		ImapCommand QueueSearchCommand (string query, CancellationToken cancellationToken)
		{
			if (query == null)
				throw new ArgumentNullException (nameof (query));

			query = query.Trim ();

			if (query.Length == 0)
				throw new ArgumentException ("Cannot search using an empty query.", nameof (query));

			CheckState (true, false);

			var command = "UID SEARCH " + query + "\r\n";
			var ic = new ImapCommand (Engine, cancellationToken, this, command);
			if (Engine.Capabilities.Contains (ImapCapability.ESearch))
				ic.RegisterUntaggedHandler ("ESEARCH", UntaggedESearchHandler);

			// Note: always register the untagged SEARCH handler because some servers will brokenly
			// respond with "* SEARCH ..." instead of "* ESEARCH ..." even when using the extended
			// search syntax.
			ic.RegisterUntaggedHandler ("SEARCH", UntaggedSearchHandler);
			ic.UserData = new SearchResults (UidValidity, SortOrder.Ascending);

			Engine.QueueCommand (ic);

			return ic;
		}

		SearchResults ProcessSearchResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("SEARCH");

			return (SearchResults) ic.UserData!;
		}

		/// <summary>
		/// Search the folder for messages matching the specified query.
		/// </summary>
		/// <remarks>
		/// Sends a <c>UID SEARCH</c> command with the specified query passed directly to the IMAP server
		/// with no interpretation by MailKit. This means that the query may contain any arguments that a
		/// <c>UID SEARCH</c> command is allowed to have according to the IMAP specifications and any
		/// extensions that are supported, including <c>RETURN</c> parameters.
		/// </remarks>
		/// <returns>An array of matching UIDs.</returns>
		/// <param name="query">The search query.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="query"/> is an empty string.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public virtual SearchResults Search (string query, CancellationToken cancellationToken = default)
		{
			var ic = QueueSearchCommand (query, cancellationToken);

			Engine.Run (ic);

			return ProcessSearchResponse (ic);
		}

		/// <summary>
		/// Asynchronously search the folder for messages matching the specified query.
		/// </summary>
		/// <remarks>
		/// Sends a <c>UID SEARCH</c> command with the specified query passed directly to the IMAP server
		/// with no interpretation by MailKit. This means that the query may contain any arguments that a
		/// <c>UID SEARCH</c> command is allowed to have according to the IMAP specifications and any
		/// extensions that are supported, including <c>RETURN</c> parameters.
		/// </remarks>
		/// <returns>An array of matching UIDs.</returns>
		/// <param name="query">The search query.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="query"/> is an empty string.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public virtual async Task<SearchResults> SearchAsync (string query, CancellationToken cancellationToken = default)
		{
			var ic = QueueSearchCommand (query, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			return ProcessSearchResponse (ic);
		}

		ImapCommand QueueSearchCommand (SearchOptions options, SearchQuery query, PartialRange? partialRange, CancellationToken cancellationToken, out string? charset)
		{
			if (query == null)
				throw new ArgumentNullException (nameof (query));

			CheckState (true, false);

			if (options != SearchOptions.None && !Engine.Capabilities.Contains (ImapCapability.ESearch))
				throw new NotSupportedException ("The IMAP server does not support the ESEARCH extension.");

			if (partialRange.HasValue) {
				// Note: RFC 9394 advertises the "PARTIAL" capability while RFC 5267 defines the same PARTIAL
				// search return option under the "CONTEXT=SEARCH" capability.
				if (!Engine.Capabilities.Contains (ImapCapability.Partial) &&
					(!Engine.Capabilities.Contains (ImapCapability.Context) || !Engine.SupportedContexts.Contains ("SEARCH")))
					throw new NotSupportedException ("The IMAP server does not support the PARTIAL extension.");

				// Note: Negative partial ranges were introduced in RFC 9394 and are not defined by RFC 5267.
				if (partialRange.Value.First < 0 && !Engine.Capabilities.Contains (ImapCapability.Partial))
					throw new NotSupportedException ("The IMAP server does not support negative partial ranges.");
			}

			var args = new List<object> ();
			var optimized = query.Optimize (new ImapSearchQueryOptimizer ());
			var expr = BuildQueryExpression (optimized, args, out charset);
			var command = new StringBuilder ("UID SEARCH ");

			if (Engine.Capabilities.Contains (ImapCapability.ESearch) || partialRange.HasValue) {
				command.Append ("RETURN (");

				if (options != SearchOptions.All && options != SearchOptions.None) {
					if ((options & SearchOptions.All) != 0)
						command.Append ("ALL ");
					if ((options & SearchOptions.Relevancy) != 0)
						command.Append ("RELEVANCY ");
					if ((options & SearchOptions.Count) != 0)
						command.Append ("COUNT ");
					if ((options & SearchOptions.Min) != 0)
						command.Append ("MIN ");
					if ((options & SearchOptions.Max) != 0)
						command.Append ("MAX ");

					if (partialRange.HasValue) {
						command.Append ("PARTIAL ");
						command.Append (partialRange.Value);
					} else if (command[command.Length - 1] == ' ') {
						command.Length--;
					}
				} else if (partialRange.HasValue) {
					// Note: A single command MUST NOT contain more than one PARTIAL or ALL search return
					// option; the SearchOptions.All flag is rejected before we get this far.
					command.Append ("PARTIAL ");
					command.Append (partialRange.Value);
				} else {
					command.Append ("ALL");
				}

				command.Append (") ");
			}

			if (charset != null && args.Count > 0 && !Engine.UTF8Enabled) {
				command.Append ("CHARSET ");
				command.Append (charset);
				command.Append (' ');
			}

			command.Append (expr);
			command.Append ("\r\n");

			var ic = new ImapCommand (Engine, cancellationToken, this, command.ToString (), args.ToArray ()) {
				UserData = new SearchResults (UidValidity, SortOrder.Ascending)
			};

			if (Engine.Capabilities.Contains (ImapCapability.ESearch) || partialRange.HasValue)
				ic.RegisterUntaggedHandler ("ESEARCH", UntaggedESearchHandler);

			// Note: always register the untagged SEARCH handler because some servers will brokenly
			// respond with "* SEARCH ..." instead of "* ESEARCH ..." even when using the extended
			// search syntax.
			ic.RegisterUntaggedHandler ("SEARCH", UntaggedSearchHandler);

			Engine.QueueCommand (ic);

			return ic;
		}

		bool TryProcessSearchResponse (ImapCommand ic, string? charset, bool retry, [NotNullWhen (true)] out SearchResults? results)
		{
			ProcessResponseCodes (ic, null);

			if (ic.Response != ImapCommandResponse.Ok) {
				if (retry && IsBadCharset (ic, charset)) {
					results = null;
					return false;
				}

				throw ImapCommandException.Create ("SEARCH", ic);
			}

			results = (SearchResults) ic.UserData!;

			return true;
		}

		SearchResults Search (SearchOptions options, SearchQuery query, PartialRange? partialRange, bool retry, CancellationToken cancellationToken)
		{
			var ic = QueueSearchCommand (options, query, partialRange, cancellationToken, out string? charset);

			Engine.Run (ic);

			if (TryProcessSearchResponse (ic, charset, retry, out var results))
				return results;

			return Search (options, query, partialRange, false, cancellationToken);
		}

		/// <summary>
		/// Search the folder for messages matching the specified query.
		/// </summary>
		/// <remarks>
		/// Searches the folder for messages matching the specified query,
		/// returning only the specified search results.
		/// </remarks>
		/// <returns>The search results.</returns>
		/// <param name="options">The search options.</param>
		/// <param name="query">The search query.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the ESEARCH extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override SearchResults Search (SearchOptions options, SearchQuery query, CancellationToken cancellationToken = default)
		{
			return Search (options, query, null, true, cancellationToken);
		}

		async Task<SearchResults> SearchAsync (SearchOptions options, SearchQuery query, PartialRange? partialRange, bool retry, CancellationToken cancellationToken)
		{
			var ic = QueueSearchCommand (options, query, partialRange, cancellationToken, out string? charset);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			if (TryProcessSearchResponse (ic, charset, retry, out var results))
				return results;

			return await SearchAsync (options, query, partialRange, false, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Asynchronously search the folder for messages matching the specified query.
		/// </summary>
		/// <remarks>
		/// Searches the folder for messages matching the specified query,
		/// returning only the specified search results.
		/// </remarks>
		/// <returns>The search results.</returns>
		/// <param name="options">The search options.</param>
		/// <param name="query">The search query.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the ESEARCH extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<SearchResults> SearchAsync (SearchOptions options, SearchQuery query, CancellationToken cancellationToken = default)
		{
			return SearchAsync (options, query, null, true, cancellationToken);
		}

		/// <summary>
		/// Search the folder for messages matching the specified query, returning only the specified range of results.
		/// </summary>
		/// <remarks>
		/// <para>Searches the folder for messages matching the specified query, returning only the
		/// search results within the specified range.</para>
		/// <para>Positive positions within the <paramref name="partialRange"/> range are relative to the oldest matching
		/// message while negative positions are relative to the newest matching message. For example, a range of
		/// <c>1:500</c> will return the oldest 500 results while a range of <c>-1:-500</c> will return the newest
		/// 500 results.</para>
		/// <note type="note">If the range specified by <paramref name="partialRange"/> references results beyond the end
		/// of the complete set of matching messages, then the results will only contain the unique identifiers that
		/// fall within the range (if any).</note>
		/// </remarks>
		/// <returns>The search results.</returns>
		/// <param name="options">The search options.</param>
		/// <param name="query">The search query.</param>
		/// <param name="partialRange">The partial range of search results to return.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="options"/> contains the <see cref="SearchOptions.All"/> flag, which cannot be combined
		/// with a partial range.
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the ESEARCH extension.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the PARTIAL extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override SearchResults Search (SearchOptions options, SearchQuery query, PartialRange partialRange, CancellationToken cancellationToken = default)
		{
			if ((options & SearchOptions.All) != 0)
				throw new ArgumentException ("The SearchOptions.All flag cannot be combined with a partial range.", nameof (options));

			return Search (options, query, partialRange, true, cancellationToken);
		}

		/// <summary>
		/// Asynchronously search the folder for messages matching the specified query, returning only the specified range of results.
		/// </summary>
		/// <remarks>
		/// <para>Asynchronously searches the folder for messages matching the specified query, returning only the
		/// search results within the specified range.</para>
		/// <para>Positive positions within the <paramref name="partialRange"/> range are relative to the oldest matching
		/// message while negative positions are relative to the newest matching message. For example, a range of
		/// <c>1:500</c> will return the oldest 500 results while a range of <c>-1:-500</c> will return the newest
		/// 500 results.</para>
		/// <note type="note">If the range specified by <paramref name="partialRange"/> references results beyond the end
		/// of the complete set of matching messages, then the results will only contain the unique identifiers that
		/// fall within the range (if any).</note>
		/// </remarks>
		/// <returns>The search results.</returns>
		/// <param name="options">The search options.</param>
		/// <param name="query">The search query.</param>
		/// <param name="partialRange">The partial range of search results to return.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="options"/> contains the <see cref="SearchOptions.All"/> flag, which cannot be combined
		/// with a partial range.
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the ESEARCH extension.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the PARTIAL extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<SearchResults> SearchAsync (SearchOptions options, SearchQuery query, PartialRange partialRange, CancellationToken cancellationToken = default)
		{
			if ((options & SearchOptions.All) != 0)
				throw new ArgumentException ("The SearchOptions.All flag cannot be combined with a partial range.", nameof (options));

			return SearchAsync (options, query, partialRange, true, cancellationToken);
		}

		ImapCommand QueueSortCommand (string query, CancellationToken cancellationToken)
		{
			if (query == null)
				throw new ArgumentNullException (nameof (query));

			query = query.Trim ();

			if (query.Length == 0)
				throw new ArgumentException ("Cannot sort using an empty query.", nameof (query));

			if (!Engine.Capabilities.Contains (ImapCapability.Sort))
				throw new NotSupportedException ("The IMAP server does not support the SORT extension.");

			CheckState (true, false);

			var command = "UID SORT " + query + "\r\n";
			var ic = new ImapCommand (Engine, cancellationToken, this, command);
			if (Engine.Capabilities.Contains (ImapCapability.ESort))
				ic.RegisterUntaggedHandler ("ESEARCH", UntaggedESearchHandler);
			ic.RegisterUntaggedHandler ("SORT", UntaggedSearchHandler);
			ic.UserData = new SearchResults (UidValidity);

			Engine.QueueCommand (ic);

			return ic;
		}

		SearchResults ProcessSortResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("SORT");

			return (SearchResults) ic.UserData!;
		}

		/// <summary>
		/// Sort messages matching the specified query.
		/// </summary>
		/// <remarks>
		/// Sends a <c>UID SORT</c> command with the specified query passed directly to the IMAP server
		/// with no interpretation by MailKit. This means that the query may contain any arguments that a
		/// <c>UID SORT</c> command is allowed to have according to the IMAP specifications and any
		/// extensions that are supported, including <c>RETURN</c> parameters.
		/// </remarks>
		/// <returns>An array of matching UIDs.</returns>
		/// <param name="query">The search query.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="query"/> is an empty string.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the SORT extension.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public virtual SearchResults Sort (string query, CancellationToken cancellationToken = default)
		{
			var ic = QueueSortCommand (query, cancellationToken);

			Engine.Run (ic);

			return ProcessSortResponse (ic);
		}

		/// <summary>
		/// Asynchronously sort messages matching the specified query.
		/// </summary>
		/// <remarks>
		/// Sends a <c>UID SORT</c> command with the specified query passed directly to the IMAP server
		/// with no interpretation by MailKit. This means that the query may contain any arguments that a
		/// <c>UID SORT</c> command is allowed to have according to the IMAP specifications and any
		/// extensions that are supported, including <c>RETURN</c> parameters.
		/// </remarks>
		/// <returns>An array of matching UIDs.</returns>
		/// <param name="query">The search query.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="query"/> is an empty string.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the SORT extension.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public virtual async Task<SearchResults> SortAsync (string query, CancellationToken cancellationToken = default)
		{
			var ic = QueueSortCommand (query, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			return ProcessSortResponse (ic);
		}

		ImapCommand QueueSortCommand (SearchQuery query, IList<OrderBy> orderBy, CancellationToken cancellationToken, out string? charset)
		{
			if (query == null)
				throw new ArgumentNullException (nameof (query));

			if (orderBy == null)
				throw new ArgumentNullException (nameof (orderBy));

			if (orderBy.Count == 0)
				throw new ArgumentException ("No sort order provided.", nameof (orderBy));

			CheckState (true, false);

			if (!Engine.Capabilities.Contains (ImapCapability.Sort))
				throw new NotSupportedException ("The IMAP server does not support the SORT extension.");

			var args = new List<object> ();
			var optimized = query.Optimize (new ImapSearchQueryOptimizer ());
			var order = BuildSortOrder (orderBy, args);
			var expr = BuildQueryExpression (optimized, args, out charset);
			var command = new StringBuilder ("UID SORT ");

			if (Engine.Capabilities.Contains (ImapCapability.ESort))
				command.Append ("RETURN (ALL) ");

			command.Append (order);
			command.Append (' ');
			command.Append (charset ?? "US-ASCII");
			command.Append (' ');
			command.Append (expr);
			command.Append ("\r\n");

			var ic = new ImapCommand (Engine, cancellationToken, this, command.ToString (), args.ToArray ()) {
				UserData = new SearchResults (UidValidity)
			};

			if (Engine.Capabilities.Contains (ImapCapability.ESort))
				ic.RegisterUntaggedHandler ("ESEARCH", UntaggedESearchHandler);
			else
				ic.RegisterUntaggedHandler ("SORT", UntaggedSearchHandler);

			Engine.QueueCommand (ic);

			return ic;
		}

		bool TryProcessSortResponse (ImapCommand ic, string? charset, bool retry, [NotNullWhen (true)] out IList<UniqueId>? results)
		{
			ProcessResponseCodes (ic, null);

			if (ic.Response != ImapCommandResponse.Ok) {
				if (retry && IsBadCharset (ic, charset)) {
					results = null;
					return false;
				}

				throw ImapCommandException.Create ("SORT", ic);
			}

			results = ((SearchResults) ic.UserData!).UniqueIds;

			return true;
		}

		IList<UniqueId> Sort (SearchQuery query, IList<OrderBy> orderBy, bool retry, CancellationToken cancellationToken)
		{
			if (IsIndexOrder (orderBy))
				return Sort (SearchOptions.None, query, orderBy, null, retry, cancellationToken).UniqueIds;

			var ic = QueueSortCommand (query, orderBy, cancellationToken, out string? charset);

			Engine.Run (ic);

			if (TryProcessSortResponse (ic, charset, retry, out IList<UniqueId>? results))
				return results;

			return Sort (query, orderBy, false, cancellationToken);
		}

		/// <summary>
		/// Sort messages matching the specified query.
		/// </summary>
		/// <remarks>
		/// The returned array of unique identifiers will be sorted in the preferred order and
		/// can be used with <see cref="IMailFolder.GetMessage(UniqueId,CancellationToken,ITransferProgress)"/>.
		/// </remarks>
		/// <returns>An array of matching UIDs in the specified sort order.</returns>
		/// <param name="query">The search query.</param>
		/// <param name="orderBy">The sort order.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="query"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="orderBy"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="orderBy"/> is empty.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The server does not support the SORT extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override IList<UniqueId> Sort (SearchQuery query, IList<OrderBy> orderBy, CancellationToken cancellationToken = default)
		{
			return Sort (query, orderBy, true, cancellationToken);
		}

		async Task<IList<UniqueId>> SortAsync (SearchQuery query, IList<OrderBy> orderBy, bool retry, CancellationToken cancellationToken)
		{
			if (IsIndexOrder (orderBy)) {
				var matches = await SortAsync (SearchOptions.None, query, orderBy, null, retry, cancellationToken).ConfigureAwait (false);

				return matches.UniqueIds;
			}

			var ic = QueueSortCommand (query, orderBy, cancellationToken, out string? charset);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			if (TryProcessSortResponse (ic, charset, retry, out IList<UniqueId>? results))
				return results;

			return await SortAsync (query, orderBy, false, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Asynchronously sort messages matching the specified query.
		/// </summary>
		/// <remarks>
		/// The returned array of unique identifiers will be sorted in the preferred order and
		/// can be used with <see cref="IMailFolder.GetMessage(UniqueId,CancellationToken,ITransferProgress)"/>.
		/// </remarks>
		/// <returns>An array of matching UIDs in the specified sort order.</returns>
		/// <param name="query">The search query.</param>
		/// <param name="orderBy">The sort order.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="query"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="orderBy"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="orderBy"/> is empty.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The server does not support the SORT extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<IList<UniqueId>> SortAsync (SearchQuery query, IList<OrderBy> orderBy, CancellationToken cancellationToken = default)
		{
			return SortAsync (query, orderBy, true, cancellationToken);
		}

		ImapCommand QueueSortCommand (SearchOptions options, SearchQuery query, IList<OrderBy> orderBy, PartialRange? partialRange, CancellationToken cancellationToken, out string? charset)
		{
			if (query == null)
				throw new ArgumentNullException (nameof (query));

			if (orderBy == null)
				throw new ArgumentNullException (nameof (orderBy));

			if (orderBy.Count == 0)
				throw new ArgumentException ("No sort order provided.", nameof (orderBy));

			CheckState (true, false);

			if (options != SearchOptions.None && !Engine.Capabilities.Contains (ImapCapability.ESort))
				throw new NotSupportedException ("The IMAP server does not support the ESORT extension.");

			if (partialRange.HasValue) {
				// Note: RFC 5267 strictly defines the PARTIAL sort return option under the "CONTEXT=SORT"
				// capability. In practice, however, servers such as Dovecot share their search return option
				// implementation between the SEARCH and SORT commands and advertise only "CONTEXT=SEARCH"
				// and/or "PARTIAL" while accepting the PARTIAL return option for both commands.
				if (!Engine.Capabilities.Contains (ImapCapability.Partial) && !Engine.Capabilities.Contains (ImapCapability.Context))
					throw new NotSupportedException ("The IMAP server does not support the PARTIAL extension.");

				// Note: Negative partial ranges were introduced in RFC 9394 and are not defined by RFC 5267.
				if (partialRange.Value.First < 0 && !Engine.Capabilities.Contains (ImapCapability.Partial))
					throw new NotSupportedException ("The IMAP server does not support negative partial ranges.");
			}

			var args = new List<object> ();
			var optimized = query.Optimize (new ImapSearchQueryOptimizer ());
			var order = BuildSortOrder (orderBy, args);
			var expr = BuildQueryExpression (optimized, args, out charset);
			var command = new StringBuilder ("UID SORT ");

			if (Engine.Capabilities.Contains (ImapCapability.ESort) || partialRange.HasValue) {
				command.Append ("RETURN (");

				if (options != SearchOptions.All && options != SearchOptions.None) {
					if ((options & SearchOptions.All) != 0)
						command.Append ("ALL ");
					if ((options & SearchOptions.Relevancy) != 0)
						command.Append ("RELEVANCY ");
					if ((options & SearchOptions.Count) != 0)
						command.Append ("COUNT ");
					if ((options & SearchOptions.Min) != 0)
						command.Append ("MIN ");
					if ((options & SearchOptions.Max) != 0)
						command.Append ("MAX ");

					if (partialRange.HasValue) {
						command.Append ("PARTIAL ");
						command.Append (partialRange.Value);
					} else if (command[command.Length - 1] == ' ') {
						command.Length--;
					}
				} else if (partialRange.HasValue) {
					// Note: A single command MUST NOT contain more than one PARTIAL or ALL search return
					// option; the SearchOptions.All flag is rejected before we get this far.
					command.Append ("PARTIAL ");
					command.Append (partialRange.Value);
				} else {
					command.Append ("ALL");
				}

				command.Append (") ");
			}

			command.Append (order);
			command.Append (' ');
			command.Append (charset ?? "US-ASCII");
			command.Append (' ');
			command.Append (expr);
			command.Append ("\r\n");

			var ic = new ImapCommand (Engine, cancellationToken, this, command.ToString (), args.ToArray ()) {
				UserData = new SearchResults (UidValidity)
			};

			if (Engine.Capabilities.Contains (ImapCapability.ESort) || partialRange.HasValue)
				ic.RegisterUntaggedHandler ("ESEARCH", UntaggedESearchHandler);
			else
				ic.RegisterUntaggedHandler ("SORT", UntaggedSearchHandler);

			Engine.QueueCommand (ic);

			return ic;
		}

		bool TryProcessSortResponse (ImapCommand ic, string? charset, bool retry, [NotNullWhen (true)] out SearchResults? results)
		{
			ProcessResponseCodes (ic, null);

			if (ic.Response != ImapCommandResponse.Ok) {
				if (retry && IsBadCharset (ic, charset)) {
					results = null;
					return false;
				}

				throw ImapCommandException.Create ("SORT", ic);
			}

			results = (SearchResults) ic.UserData!;

			return true;
		}

		static bool IsIndexOrder (IList<OrderBy> orderBy)
		{
			return orderBy != null && orderBy.Count > 0 && orderBy[0]?.Type == OrderByType.Index;
		}

		static PartialRange? GetIndexSearchRange (PartialRange? range, SortOrder order)
		{
			if (order == SortOrder.Descending && range.HasValue)
				return new PartialRange (-range.Value.First, -range.Value.Last);

			return range;
		}

		static SearchResults OrderSearchResults (SearchResults results, SortOrder order, PartialRange? range)
		{
			var uids = (UniqueIdSet) results.UniqueIds;
			var scores = results.Relevancy;

			if (scores != null) {
				if (uids.Count > 0 && scores.Count != uids.Count)
					throw new ImapProtocolException ("The relevancy scores do not match the number of search results.");

				// Without returned UIDs, SEARCH scores are in mailbox order.
				var currentOrder = uids.Count == 0 ? SortOrder.Ascending : uids.SortOrder;

				if (scores.Count > 1 && currentOrder != order) {
					if (currentOrder == SortOrder.None) {
						var pairs = uids.Zip (scores, (uid, score) => (uid, score));

						results.Relevancy = (order == SortOrder.Ascending ? pairs.OrderBy (x => x.uid.Id) :
							pairs.OrderByDescending (x => x.uid.Id)).Select (x => x.score).ToArray ();
					} else {
						for (int i = 0, j = scores.Count - 1; i < j; i++, j--)
							(scores[i], scores[j]) = (scores[j], scores[i]);
					}
				}
			}

			uids.Sort (order);

			if (results.Partial.HasValue)
				results.Partial = range;

			return results;
		}

		SearchResults Sort (SearchOptions options, SearchQuery query, IList<OrderBy> orderBy, PartialRange? partialRange, bool retry, CancellationToken cancellationToken)
		{
			if (IsIndexOrder (orderBy)) {
				var order = orderBy[0].Order;
				var matches = Search (options, query, GetIndexSearchRange (partialRange, order), retry, cancellationToken);

				return OrderSearchResults (matches, order, partialRange);
			}

			var ic = QueueSortCommand (options, query, orderBy, partialRange, cancellationToken, out string? charset);

			Engine.Run (ic);

			if (TryProcessSortResponse (ic, charset, retry, out SearchResults? results))
				return results;

			return Sort (options, query, orderBy, partialRange, false, cancellationToken);
		}

		/// <summary>
		/// Sort messages matching the specified query.
		/// </summary>
		/// <remarks>
		/// Searches the folder for messages matching the specified query, returning the search results in the specified sort order.
		/// </remarks>
		/// <returns>The search results.</returns>
		/// <param name="options">The search options.</param>
		/// <param name="query">The search query.</param>
		/// <param name="orderBy">The sort order.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="query"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="orderBy"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="orderBy"/> is empty.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the ESORT extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override SearchResults Sort (SearchOptions options, SearchQuery query, IList<OrderBy> orderBy, CancellationToken cancellationToken = default)
		{
			return Sort (options, query, orderBy, null, true, cancellationToken);
		}

		async Task<SearchResults> SortAsync (SearchOptions options, SearchQuery query, IList<OrderBy> orderBy, PartialRange? partialRange, bool retry, CancellationToken cancellationToken)
		{
			if (IsIndexOrder (orderBy)) {
				var order = orderBy[0].Order;
				var matches = await SearchAsync (options, query, GetIndexSearchRange (partialRange, order), retry, cancellationToken).ConfigureAwait (false);
				return OrderSearchResults (matches, order, partialRange);
			}

			var ic = QueueSortCommand (options, query, orderBy, partialRange, cancellationToken, out string? charset);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			if (TryProcessSortResponse (ic, charset, retry, out SearchResults? results))
				return results;

			return await SortAsync (options, query, orderBy, partialRange, false, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Asynchronously sort messages matching the specified query.
		/// </summary>
		/// <remarks>
		/// Searches the folder for messages matching the specified query, returning the search results in the specified sort order.
		/// </remarks>
		/// <returns>The search results.</returns>
		/// <param name="options">The search options.</param>
		/// <param name="query">The search query.</param>
		/// <param name="orderBy">The sort order.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="query"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="orderBy"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="orderBy"/> is empty.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the ESORT extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<SearchResults> SortAsync (SearchOptions options, SearchQuery query, IList<OrderBy> orderBy, CancellationToken cancellationToken = default)
		{
			return SortAsync (options, query, orderBy, null, true, cancellationToken);
		}

		/// <summary>
		/// Sort messages matching the specified query, returning only the specified range of results.
		/// </summary>
		/// <remarks>
		/// <para>Searches the folder for messages matching the specified query, returning only the
		/// search results within the specified range in the specified sort order.</para>
		/// <para>Positive positions within the <paramref name="partialRange"/> range are relative to the first result
		/// in the sort order while negative positions are relative to the last result. For example, a range of
		/// <c>1:50</c> will return the first 50 results in the specified sort order.</para>
		/// <note type="note">If the range specified by <paramref name="partialRange"/> references results beyond the end
		/// of the complete set of matching messages, then the results will only contain the unique identifiers that
		/// fall within the range (if any).</note>
		/// </remarks>
		/// <returns>The search results.</returns>
		/// <param name="options">The search options.</param>
		/// <param name="query">The search query.</param>
		/// <param name="orderBy">The sort order.</param>
		/// <param name="partialRange">The partial range of search results to return.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="options"/> contains the <see cref="SearchOptions.All"/> flag, which cannot be combined
		/// with a partial range.</para>
		/// <para>-or-</para>
		/// <para><paramref name="orderBy"/> is empty.</para>
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="query"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="orderBy"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the ESORT extension.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the PARTIAL extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override SearchResults Sort (SearchOptions options, SearchQuery query, IList<OrderBy> orderBy, PartialRange partialRange, CancellationToken cancellationToken = default)
		{
			if ((options & SearchOptions.All) != 0)
				throw new ArgumentException ("The SearchOptions.All flag cannot be combined with a partial range.", nameof (options));

			return Sort (options, query, orderBy, partialRange, true, cancellationToken);
		}

		/// <summary>
		/// Asynchronously sort messages matching the specified query, returning only the specified range of results.
		/// </summary>
		/// <remarks>
		/// <para>Asynchronously searches the folder for messages matching the specified query, returning only the
		/// search results within the specified range in the specified sort order.</para>
		/// <para>Positive positions within the <paramref name="partialRange"/> range are relative to the first result
		/// in the sort order while negative positions are relative to the last result. For example, a range of
		/// <c>1:50</c> will return the first 50 results in the specified sort order.</para>
		/// <note type="note">If the range specified by <paramref name="partialRange"/> references results beyond the end
		/// of the complete set of matching messages, then the results will only contain the unique identifiers that
		/// fall within the range (if any).</note>
		/// </remarks>
		/// <returns>The search results.</returns>
		/// <param name="options">The search options.</param>
		/// <param name="query">The search query.</param>
		/// <param name="orderBy">The sort order.</param>
		/// <param name="partialRange">The partial range of search results to return.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="options"/> contains the <see cref="SearchOptions.All"/> flag, which cannot be combined
		/// with a partial range.</para>
		/// <para>-or-</para>
		/// <para><paramref name="orderBy"/> is empty.</para>
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="query"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="orderBy"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the ESORT extension.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the PARTIAL extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<SearchResults> SortAsync (SearchOptions options, SearchQuery query, IList<OrderBy> orderBy, PartialRange partialRange, CancellationToken cancellationToken = default)
		{
			if ((options & SearchOptions.All) != 0)
				throw new ArgumentException ("The SearchOptions.All flag cannot be combined with a partial range.", nameof (options));

			return SortAsync (options, query, orderBy, partialRange, true, cancellationToken);
		}

		ImapCommand QueueThreadCommand (ThreadingAlgorithm algorithm, SearchQuery query, CancellationToken cancellationToken, out string? charset)
		{
			if (!Engine.Capabilities.Contains (ImapCapability.Thread))
				throw new NotSupportedException ("The IMAP server does not support the THREAD extension.");

			if (!Engine.ThreadingAlgorithms.Contains (algorithm))
				throw new ArgumentOutOfRangeException (nameof (algorithm), "The specified threading algorithm is not supported.");

			if (query == null)
				throw new ArgumentNullException (nameof (query));

			CheckState (true, false);

			var method = algorithm.ToString ().ToUpperInvariant ();
			var args = new List<object> ();
			var optimized = query.Optimize (new ImapSearchQueryOptimizer ());
			var expr = BuildQueryExpression (optimized, args, out charset);
			var command = $"UID THREAD {method} {charset ?? "US-ASCII"} {expr}\r\n";

			var ic = new ImapCommand (Engine, cancellationToken, this, command, args.ToArray ());
			ic.RegisterUntaggedHandler ("THREAD", ImapUtils.UntaggedThreadHandler);

			Engine.QueueCommand (ic);

			return ic;
		}

		bool TryProcessThreadResponse (ImapCommand ic, string? charset, bool retry, [NotNullWhen (true)] out IList<MessageThread>? threads)
		{
			ProcessResponseCodes (ic, null);

			if (ic.Response != ImapCommandResponse.Ok) {
				if (retry && IsBadCharset (ic, charset)) {
					threads = null;
					return false;
				}

				throw ImapCommandException.Create ("THREAD", ic);
			}

			threads = (IList<MessageThread>) ic.UserData! ?? Array.Empty<MessageThread> ();

			return true;
		}

		IList<MessageThread> Thread (ThreadingAlgorithm algorithm, SearchQuery query, bool retry, CancellationToken cancellationToken)
		{
			var ic = QueueThreadCommand (algorithm, query, cancellationToken, out string? charset);

			Engine.Run (ic);

			if (TryProcessThreadResponse (ic, charset, retry, out IList<MessageThread>? threads))
				return threads;

			return Thread (algorithm, query, false, cancellationToken);
		}

		/// <summary>
		/// Thread the messages in the folder that match the search query using the specified threading algorithm.
		/// </summary>
		/// <remarks>
		/// The <see cref="MessageThread.UniqueId"/> can be used with methods such as
		/// <see cref="IMailFolder.GetMessage(UniqueId,CancellationToken,ITransferProgress)"/>.
		/// </remarks>
		/// <returns>An array of message threads.</returns>
		/// <param name="algorithm">The threading algorithm to use.</param>
		/// <param name="query">The search query.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="algorithm"/> is not supported.
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The server does not support the THREAD extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override IList<MessageThread> Thread (ThreadingAlgorithm algorithm, SearchQuery query, CancellationToken cancellationToken = default)
		{
			return Thread (algorithm, query, true, cancellationToken);
		}

		async Task<IList<MessageThread>> ThreadAsync (ThreadingAlgorithm algorithm, SearchQuery query, bool retry, CancellationToken cancellationToken)
		{
			var ic = QueueThreadCommand (algorithm, query, cancellationToken, out string? charset);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			if (TryProcessThreadResponse (ic, charset, retry, out IList<MessageThread>? threads))
				return threads;

			return await ThreadAsync (algorithm, query, false, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Asynchronously thread the messages in the folder that match the search query using the specified threading algorithm.
		/// </summary>
		/// <remarks>
		/// The <see cref="MessageThread.UniqueId"/> can be used with methods such as
		/// <see cref="IMailFolder.GetMessage(UniqueId,CancellationToken,ITransferProgress)"/>.
		/// </remarks>
		/// <returns>An array of message threads.</returns>
		/// <param name="algorithm">The threading algorithm to use.</param>
		/// <param name="query">The search query.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="algorithm"/> is not supported.
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="query"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The server does not support the THREAD extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<IList<MessageThread>> ThreadAsync (ThreadingAlgorithm algorithm, SearchQuery query, CancellationToken cancellationToken = default)
		{
			return ThreadAsync (algorithm, query, true, cancellationToken);
		}

		ImapCommand? QueueThreadCommand (IList<UniqueId> uids, ThreadingAlgorithm algorithm, SearchQuery query, CancellationToken cancellationToken, out string? charset)
		{
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			if (!Engine.Capabilities.Contains (ImapCapability.Thread))
				throw new NotSupportedException ("The IMAP server does not support the THREAD extension.");

			if (!Engine.ThreadingAlgorithms.Contains (algorithm))
				throw new ArgumentOutOfRangeException (nameof (algorithm), "The specified threading algorithm is not supported.");

			if (query == null)
				throw new ArgumentNullException (nameof (query));

			CheckState (true, false);

			if (uids.Count == 0) {
				charset = null;
				return null;
			}

			var method = algorithm.ToString ().ToUpperInvariant ();
			var set = UniqueIdSet.ToString (uids);
			var args = new List<object> ();
			var optimized = query.Optimize (new ImapSearchQueryOptimizer ());
			var expr = BuildQueryExpression (optimized, args, out charset);
			var command = $"UID THREAD {method} {charset ?? "US-ASCII"} UID {set} {expr}\r\n";

			var ic = new ImapCommand (Engine, cancellationToken, this, command, args.ToArray ());
			ic.RegisterUntaggedHandler ("THREAD", ImapUtils.UntaggedThreadHandler);

			Engine.QueueCommand (ic);

			return ic;
		}

		IList<MessageThread> Thread (IList<UniqueId> uids, ThreadingAlgorithm algorithm, SearchQuery query, bool retry, CancellationToken cancellationToken)
		{
			var ic = QueueThreadCommand (uids, algorithm, query, cancellationToken, out string? charset);

			if (ic == null)
				return Array.Empty<MessageThread> ();

			Engine.Run (ic);

			if (TryProcessThreadResponse (ic, charset!, retry, out IList<MessageThread>? threads))
				return threads;

			return Thread (uids, algorithm, query, false, cancellationToken);
		}

		/// <summary>
		/// Thread the messages in the folder that match the search query using the specified threading algorithm.
		/// </summary>
		/// <remarks>
		/// The <see cref="MessageThread.UniqueId"/> can be used with methods such as
		/// <see cref="IMailFolder.GetMessage(UniqueId,CancellationToken,ITransferProgress)"/>.
		/// </remarks>
		/// <returns>An array of message threads.</returns>
		/// <param name="uids">The subset of UIDs</param>
		/// <param name="algorithm">The threading algorithm to use.</param>
		/// <param name="query">The search query.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="algorithm"/> is not supported.
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="query"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uids"/> is empty.</para>
		/// <para>-or-</para>
		/// <para>One or more of the <paramref name="uids"/> is invalid.</para>
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The server does not support the THREAD extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override IList<MessageThread> Thread (IList<UniqueId> uids, ThreadingAlgorithm algorithm, SearchQuery query, CancellationToken cancellationToken = default)
		{
			return Thread (uids, algorithm, query, true, cancellationToken);
		}

		async Task<IList<MessageThread>> ThreadAsync (IList<UniqueId> uids, ThreadingAlgorithm algorithm, SearchQuery query, bool retry, CancellationToken cancellationToken)
		{
			var ic = QueueThreadCommand (uids, algorithm, query, cancellationToken, out string? charset);

			if (ic == null)
				return Array.Empty<MessageThread> ();

			await Engine.RunAsync (ic).ConfigureAwait (false);

			if (TryProcessThreadResponse (ic, charset!, retry, out IList<MessageThread>? threads))
				return threads;

			return await ThreadAsync (uids, algorithm, query, false, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Asynchronously thread the messages in the folder that match the search query using the specified threading algorithm.
		/// </summary>
		/// <remarks>
		/// The <see cref="MessageThread.UniqueId"/> can be used with methods such as
		/// <see cref="IMailFolder.GetMessage(UniqueId,CancellationToken,ITransferProgress)"/>.
		/// </remarks>
		/// <returns>An array of message threads.</returns>
		/// <param name="uids">The subset of UIDs</param>
		/// <param name="algorithm">The threading algorithm to use.</param>
		/// <param name="query">The search query.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="algorithm"/> is not supported.
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="query"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uids"/> is empty.</para>
		/// <para>-or-</para>
		/// <para>One or more of the <paramref name="uids"/> is invalid.</para>
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>One or more search terms in the <paramref name="query"/> are not supported by the IMAP server.</para>
		/// <para>-or-</para>
		/// <para>The server does not support the THREAD extension.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<IList<MessageThread>> ThreadAsync (IList<UniqueId> uids, ThreadingAlgorithm algorithm, SearchQuery query, CancellationToken cancellationToken = default)
		{
			return ThreadAsync (uids, algorithm, query, true, cancellationToken);
		}
	}
}
