//
// ImapFolderFetch.cs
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
using System.IO;
using System.Text;
using System.Buffers;
using System.Threading;
using System.Globalization;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

using MimeKit;
using MimeKit.IO;
using MimeKit.Text;
using MimeKit.Utils;

using MailKit.Search;

namespace MailKit.Net.Imap
{
	public partial class ImapFolder
	{
		const int PreviewHtmlLength = 16 * 1024;
		const int PreviewTextLength = 512;
		const int BufferSize = 4096;

		sealed class IndexRange : IList<int>, IReadOnlyList<int>
		{
			readonly int start;

			public IndexRange (int min, int max)
			{
				start = min;
				Count = max >= min ? (max - min) + 1 : 0;
			}

			public int Count { get; }

			public bool IsReadOnly => true;

			public int this[int index] {
				get {
					if (index < 0 || index >= Count)
						throw new ArgumentOutOfRangeException (nameof (index));

					return start + index;
				}
				set => throw new NotSupportedException ();
			}

			public int IndexOf (int item)
			{
				return item >= start && item - start < Count ? item - start : -1;
			}

			public bool Contains (int item)
			{
				return IndexOf (item) != -1;
			}

			public void CopyTo (int[] array, int arrayIndex)
			{
				if (array == null)
					throw new ArgumentNullException (nameof (array));

				if (arrayIndex < 0 || arrayIndex > array.Length - Count)
					throw new ArgumentOutOfRangeException (nameof (arrayIndex));

				for (int i = 0; i < Count; i++)
					array[arrayIndex + i] = start + i;
			}

			public IEnumerator<int> GetEnumerator ()
			{
				for (int i = 0; i < Count; i++)
					yield return start + i;
			}

			System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator ()
			{
				return GetEnumerator ();
			}

			public void Add (int item) => throw new NotSupportedException ();
			public void Clear () => throw new NotSupportedException ();
			public void Insert (int index, int item) => throw new NotSupportedException ();
			public bool Remove (int item) => throw new NotSupportedException ();
			public void RemoveAt (int index) => throw new NotSupportedException ();
		}

		class FetchSummaryContext
		{
			public readonly List<IMessageSummary> Messages;

			public FetchSummaryContext (int capacity)
			{
				Messages = new List<IMessageSummary> (capacity);
			}

			// Returns the matching list position, or the bitwise complement of the insertion position.
			int BinarySearch (int index)
			{
				int min = 0, max = Messages.Count;

				if (max == 0 || index > Messages[max - 1].Index)
					return ~max;

				while (min < max) {
					int i = min + ((max - min) / 2);

					if (index == Messages[i].Index)
						return i;

					if (index > Messages[i].Index) {
						min = i + 1;
					} else {
						max = i;
					}
				}

				return ~min;
			}

			public MessageSummary GetOrAdd (int index)
			{
				int i = BinarySearch (index);

				if (i >= 0)
					return (MessageSummary) Messages[i];

				var message = new MessageSummary (index);
				Messages.Insert (~i, message);

				return message;
			}

			public bool TryGetValue (int index, [NotNullWhen (true)] out MessageSummary? message)
			{
				int i;

				if ((i = BinarySearch (index)) < 0) {
					message = null;
					return false;
				}

				message = (MessageSummary) Messages[i];

				return true;
			}

			public void OnMessageExpunged (object? sender, MessageEventArgs args)
			{
				int index = BinarySearch (args.Index);

				if (index < 0)
					return;

				Messages.RemoveAt (index);

				for (int i = index; i < Messages.Count; i++) {
					var message = (MessageSummary) Messages[i];
					message.Index--;
				}
			}
		}

		static void ReadLiteralData (ImapEngine engine, CancellationToken cancellationToken)
		{
			var buf = ArrayPool<byte>.Shared.Rent (BufferSize);
			int nread;

			try {
				do {
					nread = engine.Stream!.Read (buf, 0, BufferSize, cancellationToken);
				} while (nread > 0);
			} finally {
				ArrayPool<byte>.Shared.Return (buf);
			}
		}

		static async Task ReadLiteralDataAsync (ImapEngine engine, CancellationToken cancellationToken)
		{
			var buf = ArrayPool<byte>.Shared.Rent (BufferSize);
			int nread;

			try {
				do {
					nread = await engine.Stream!.ReadAsync (buf, 0, BufferSize, cancellationToken).ConfigureAwait (false);
				} while (nread > 0);
			} finally {
				ArrayPool<byte>.Shared.Return (buf);
			}
		}

		static void SkipParenthesizedList (ImapEngine engine, CancellationToken cancellationToken)
		{
			int depth = 1;

			do {
				var token = engine.PeekToken (cancellationToken);

				if (token.Type == ImapTokenType.Eoln)
					return;

				// token is safe to read, so pop it off the queue
				token = engine.ReadToken (cancellationToken);

				if (token.Type == ImapTokenType.CloseParen) {
					depth--;
				} else if (token.Type == ImapTokenType.OpenParen) {
					depth++;
				} else if (token.Type == ImapTokenType.Literal) {
					// consume the literal string
					ReadLiteralData (engine, cancellationToken);
				}
			} while (depth > 0);
		}

		static async Task SkipParenthesizedListAsync (ImapEngine engine, CancellationToken cancellationToken)
		{
			int depth = 1;

			do {
				var token = await engine.PeekTokenAsync (cancellationToken).ConfigureAwait (false);

				if (token.Type == ImapTokenType.Eoln)
					return;

				// token is safe to read, so pop it off the queue
				token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

				if (token.Type == ImapTokenType.CloseParen) {
					depth--;
				} else if (token.Type == ImapTokenType.OpenParen) {
					depth++;
				} else if (token.Type == ImapTokenType.Literal) {
					// consume the literal string
					await ReadLiteralDataAsync (engine, cancellationToken).ConfigureAwait (false);
				}
			} while (depth > 0);
		}

		static DateTimeOffset? ReadDateTimeOffsetToken (ImapEngine engine, string atom, CancellationToken cancellationToken)
		{
			var token = engine.ReadToken (cancellationToken);

			switch (token.Type) {
			case ImapTokenType.QString:
			case ImapTokenType.Atom:
				return ImapUtils.ParseInternalDate ((string) token.Value);
			case ImapTokenType.Nil:
				return null;
			default:
				throw ImapEngine.UnexpectedToken (ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
			}
		}

		static async Task<DateTimeOffset?> ReadDateTimeOffsetTokenAsync (ImapEngine engine, string atom, CancellationToken cancellationToken)
		{
			var token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

			switch (token.Type) {
			case ImapTokenType.QString:
			case ImapTokenType.Atom:
				return ImapUtils.ParseInternalDate ((string) token.Value);
			case ImapTokenType.Nil:
				return null;
			default:
				throw ImapEngine.UnexpectedToken (ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
			}
		}

		delegate void FetchSummaryItemsCompletedCallback (MessageSummary message);

		static MessageIdList ParseReferences (HeaderList headers)
		{
			if (!headers.TryGetHeader (HeaderId.References, out var header))
				return new MessageIdList ();

			var rawValue = header.RawValue;

			return MessageSummary.CreateParsedReferences (MimeUtils.EnumerateReferences (rawValue, 0, rawValue.Length));
		}

		void ParseSummaryItems (ImapEngine engine, MessageSummary message, FetchSummaryItemsCompletedCallback completed, CancellationToken cancellationToken)
		{
			var token = engine.ReadToken (cancellationToken);

			ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

			do {
				token = engine.ReadToken (cancellationToken);

				if (token.Type == ImapTokenType.CloseParen || token.Type == ImapTokenType.Eoln)
					break;

				bool parenthesized = false;
				if (engine.QuirksMode == ImapQuirksMode.Domino && token.Type == ImapTokenType.OpenParen) {
					// Note: Lotus Domino IMAP will (sometimes?) encapsulate the `ENVELOPE` segment of the
					// response within an extra set of parenthesis.
					//
					// See https://github.com/jstedfast/MailKit/issues/943 for details.
					token = engine.ReadToken (cancellationToken);
					parenthesized = true;
				}

				ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

				var atom = (string) token.Value;
				string format;
				ulong value64;
				uint value;

				if (atom.Equals ("INTERNALDATE", StringComparison.OrdinalIgnoreCase)) {
					message.InternalDate = ReadDateTimeOffsetToken (engine, atom, cancellationToken);
					message.Fields |= MessageSummaryItems.InternalDate;
				} else if (atom.Equals ("SAVEDATE", StringComparison.OrdinalIgnoreCase)) {
					message.SaveDate = ReadDateTimeOffsetToken (engine, atom, cancellationToken);
					message.Fields |= MessageSummaryItems.SaveDate;
				} else if (atom.Equals ("RFC822.SIZE", StringComparison.OrdinalIgnoreCase)) {
					token = engine.ReadToken (cancellationToken);

					message.Size = ImapEngine.ParseNumber63 (token, false, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					message.Fields |= MessageSummaryItems.Size;
				} else if (atom.Equals ("BODYSTRUCTURE", StringComparison.OrdinalIgnoreCase)) {
					format = string.Format (ImapEngine.GenericItemSyntaxErrorFormat, "BODYSTRUCTURE", "{0}");
					message.Body = ImapUtils.ParseBody (engine, format, string.Empty, cancellationToken);
					message.Fields |= MessageSummaryItems.BodyStructure;
				} else if (atom.Equals ("BODY", StringComparison.OrdinalIgnoreCase)) {
					token = engine.PeekToken (cancellationToken);
					format = ImapEngine.FetchBodySyntaxErrorFormat;

					if (token.Type == ImapTokenType.OpenBracket) {
						var referencesField = false;
						var headerFields = false;

						// consume the '['
						token = engine.ReadToken (cancellationToken);

						ImapEngine.AssertToken (token, ImapTokenType.OpenBracket, format, token);

						// References and/or other headers were requested...

						do {
							token = engine.ReadToken (cancellationToken);

							if (token.Type == ImapTokenType.CloseBracket)
								break;

							if (token.Type == ImapTokenType.OpenParen) {
								do {
									token = engine.ReadToken (cancellationToken);

									if (token.Type == ImapTokenType.CloseParen)
										break;

									// the header field names will generally be atoms or qstrings but may also be literals
									engine.UngetToken (token);

									var field = ImapUtils.ReadStringToken (engine, format, cancellationToken);

									if (headerFields && !referencesField && field.Equals ("REFERENCES", StringComparison.OrdinalIgnoreCase))
										referencesField = true;
								} while (true);
							} else {
								ImapEngine.AssertToken (token, ImapTokenType.Atom, format, token);

								atom = (string) token.Value;

								if (atom.Equals ("HEADER", StringComparison.OrdinalIgnoreCase)) {
									// if we're fetching *all* headers, then it will include the References header (if it exists)
									referencesField = true;
									headerFields = false;
								} else {
									headerFields = atom.Equals ("HEADER.FIELDS", StringComparison.OrdinalIgnoreCase);
								}
							}
						} while (true);

						ImapEngine.AssertToken (token, ImapTokenType.CloseBracket, format, token);

						token = engine.ReadToken (cancellationToken);

						ImapEngine.AssertToken (token, ImapTokenType.Literal, format, token);

						try {
							message.Headers = engine.ParseHeaders (engine.Stream!, cancellationToken);
						} catch (FormatException) {
							message.Headers = new HeaderList ();
						}

						// consume any remaining literal data... (typically extra blank lines)
						ReadLiteralData (engine, cancellationToken);

						message.References = ParseReferences (message.Headers);
						message.Fields |= MessageSummaryItems.Headers;

						if (referencesField)
							message.Fields |= MessageSummaryItems.References;
					} else {
						message.Body = ImapUtils.ParseBody (engine, format, string.Empty, cancellationToken);
						message.Fields |= MessageSummaryItems.Body;
					}
				} else if (atom.Equals ("ENVELOPE", StringComparison.OrdinalIgnoreCase)) {
					message.Envelope = ImapUtils.ParseEnvelope (engine, cancellationToken);
					message.Fields |= MessageSummaryItems.Envelope;
				} else if (atom.Equals ("FLAGS", StringComparison.OrdinalIgnoreCase)) {
					message.Flags = ImapUtils.ParseFlagsList (engine, atom, (HashSet<string>) message.Keywords, cancellationToken);
					message.Fields |= MessageSummaryItems.Flags;
				} else if (atom.Equals ("MODSEQ", StringComparison.OrdinalIgnoreCase)) {
					token = engine.ReadToken (cancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					token = engine.ReadToken (cancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					// Note: Some IMAP servers (such as Zoho Mail) will return a MODSEQ of -1 in some cases (not sure why).
					//
					// If we get an invalid value, just ignore it.
					//
					// See https://github.com/jstedfast/MailKit/issues/1686 for details.
					if (ImapEngine.TryParseNumber64 (token, out value64)) {
						message.Fields |= MessageSummaryItems.ModSeq;
						message.ModSeq = value64;

						if (value64 > HighestModSeq)
							UpdateHighestModSeq (value64);
					}

					token = engine.ReadToken (cancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
				} else if (atom.Equals ("UID", StringComparison.OrdinalIgnoreCase)) {
					value = engine.ReadNonZeroNumber (atom, cancellationToken);

					message.UniqueId = new UniqueId (UidValidity, value);
					message.Fields |= MessageSummaryItems.UniqueId;
				} else if (atom.Equals ("EMAILID", StringComparison.OrdinalIgnoreCase)) {
					token = engine.ReadToken (cancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					token = engine.ReadToken (cancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					message.Fields |= MessageSummaryItems.EmailId;
					message.EmailId = (string) token.Value;

					token = engine.ReadToken (cancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
				} else if (atom.Equals ("THREADID", StringComparison.OrdinalIgnoreCase)) {
					token = engine.ReadToken (cancellationToken);

					if (token.Type == ImapTokenType.OpenParen) {
						token = engine.ReadToken (cancellationToken);

						ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

						message.Fields |= MessageSummaryItems.ThreadId;
						message.ThreadId = (string) token.Value;

						token = engine.ReadToken (cancellationToken);

						ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					} else {
						ImapEngine.AssertToken (token, ImapTokenType.Nil, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

						message.Fields |= MessageSummaryItems.ThreadId;
						message.ThreadId = null;
					}
				} else if (atom.Equals ("X-GM-MSGID", StringComparison.OrdinalIgnoreCase)) {
					token = engine.ReadToken (cancellationToken);

					value64 = ImapEngine.ParseNumber64 (token, true, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					message.Fields |= MessageSummaryItems.GMailMessageId;
					message.GMailMessageId = value64;
				} else if (atom.Equals ("X-GM-THRID", StringComparison.OrdinalIgnoreCase)) {
					token = engine.ReadToken (cancellationToken);

					value64 = ImapEngine.ParseNumber64 (token, true, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					message.Fields |= MessageSummaryItems.GMailThreadId;
					message.GMailThreadId = value64;
				} else if (atom.Equals ("X-GM-LABELS", StringComparison.OrdinalIgnoreCase)) {
					message.GMailLabels = ImapUtils.ParseLabelsList (engine, cancellationToken);
					message.Fields |= MessageSummaryItems.GMailLabels;
				} else if (atom.Equals ("ANNOTATION", StringComparison.OrdinalIgnoreCase)) {
					message.Annotations = ImapUtils.ParseAnnotations (engine, cancellationToken);
					message.Fields |= MessageSummaryItems.Annotations;
				} else if (atom.Equals ("PREVIEW", StringComparison.OrdinalIgnoreCase)) {
					format = string.Format (ImapEngine.GenericItemSyntaxErrorFormat, "PREVIEW", "{0}");
					message.PreviewText = ImapUtils.ReadNStringToken (engine, format, false, cancellationToken);
					message.Fields |= MessageSummaryItems.PreviewText;
				} else {
					// Unexpected or unknown token (such as XAOL.SPAM.REASON or XAOL-MSGID). Simply read 1 more token (the argument) and ignore.
					token = engine.ReadToken (cancellationToken);

					if (token.Type == ImapTokenType.OpenParen)
						SkipParenthesizedList (engine, cancellationToken);
				}

				if (parenthesized) {
					// Note: This is the second half of the Lotus Domino IMAP server work-around.
					token = engine.ReadToken (cancellationToken);
					ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);
				}
			} while (true);

			ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

			completed (message);
		}

		async Task ParseSummaryItemsAsync (ImapEngine engine, MessageSummary message, FetchSummaryItemsCompletedCallback completed, CancellationToken cancellationToken)
		{
			var token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

			ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

			do {
				token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

				if (token.Type == ImapTokenType.CloseParen || token.Type == ImapTokenType.Eoln)
					break;

				bool parenthesized = false;
				if (engine.QuirksMode == ImapQuirksMode.Domino && token.Type == ImapTokenType.OpenParen) {
					// Note: Lotus Domino IMAP will (sometimes?) encapsulate the `ENVELOPE` segment of the
					// response within an extra set of parenthesis.
					//
					// See https://github.com/jstedfast/MailKit/issues/943 for details.
					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);
					parenthesized = true;
				}

				ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

				var atom = (string) token.Value;
				string format;
				ulong value64;
				uint value;

				if (atom.Equals ("INTERNALDATE", StringComparison.OrdinalIgnoreCase)) {
					message.InternalDate = await ReadDateTimeOffsetTokenAsync (engine, atom, cancellationToken).ConfigureAwait (false);
					message.Fields |= MessageSummaryItems.InternalDate;
				} else if (atom.Equals ("SAVEDATE", StringComparison.OrdinalIgnoreCase)) {
					message.SaveDate = await ReadDateTimeOffsetTokenAsync (engine, atom, cancellationToken).ConfigureAwait (false);
					message.Fields |= MessageSummaryItems.SaveDate;
				} else if (atom.Equals ("RFC822.SIZE", StringComparison.OrdinalIgnoreCase)) {
					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					message.Size = ImapEngine.ParseNumber63 (token, false, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					message.Fields |= MessageSummaryItems.Size;
				} else if (atom.Equals ("BODYSTRUCTURE", StringComparison.OrdinalIgnoreCase)) {
					format = string.Format (ImapEngine.GenericItemSyntaxErrorFormat, "BODYSTRUCTURE", "{0}");
					message.Body = await ImapUtils.ParseBodyAsync (engine, format, string.Empty, cancellationToken).ConfigureAwait (false);
					message.Fields |= MessageSummaryItems.BodyStructure;
				} else if (atom.Equals ("BODY", StringComparison.OrdinalIgnoreCase)) {
					token = await engine.PeekTokenAsync (cancellationToken).ConfigureAwait (false);
					format = ImapEngine.FetchBodySyntaxErrorFormat;

					if (token.Type == ImapTokenType.OpenBracket) {
						var referencesField = false;
						var headerFields = false;

						// consume the '['
						token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

						ImapEngine.AssertToken (token, ImapTokenType.OpenBracket, format, token);

						// References and/or other headers were requested...

						do {
							token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

							if (token.Type == ImapTokenType.CloseBracket)
								break;

							if (token.Type == ImapTokenType.OpenParen) {
								do {
									token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

									if (token.Type == ImapTokenType.CloseParen)
										break;

									// the header field names will generally be atoms or qstrings but may also be literals
									engine.UngetToken (token);

									var field = await ImapUtils.ReadStringTokenAsync (engine, format, cancellationToken).ConfigureAwait (false);

									if (headerFields && !referencesField && field.Equals ("REFERENCES", StringComparison.OrdinalIgnoreCase))
										referencesField = true;
								} while (true);
							} else {
								ImapEngine.AssertToken (token, ImapTokenType.Atom, format, token);

								atom = (string) token.Value;

								if (atom.Equals ("HEADER", StringComparison.OrdinalIgnoreCase)) {
									// if we're fetching *all* headers, then it will include the References header (if it exists)
									referencesField = true;
									headerFields = false;
								} else {
									headerFields = atom.Equals ("HEADER.FIELDS", StringComparison.OrdinalIgnoreCase);
								}
							}
						} while (true);

						ImapEngine.AssertToken (token, ImapTokenType.CloseBracket, format, token);

						token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

						ImapEngine.AssertToken (token, ImapTokenType.Literal, format, token);

						try {
							message.Headers = await engine.ParseHeadersAsync (engine.Stream!, cancellationToken).ConfigureAwait (false);
						} catch (FormatException) {
							message.Headers = new HeaderList ();
						}

						// consume any remaining literal data... (typically extra blank lines)
						await ReadLiteralDataAsync (engine, cancellationToken).ConfigureAwait (false);

						message.References = ParseReferences (message.Headers);
						message.Fields |= MessageSummaryItems.Headers;

						if (referencesField)
							message.Fields |= MessageSummaryItems.References;
					} else {
						message.Body = await ImapUtils.ParseBodyAsync (engine, format, string.Empty, cancellationToken).ConfigureAwait (false);
						message.Fields |= MessageSummaryItems.Body;
					}
				} else if (atom.Equals ("ENVELOPE", StringComparison.OrdinalIgnoreCase)) {
					message.Envelope = await ImapUtils.ParseEnvelopeAsync (engine, cancellationToken).ConfigureAwait (false);
					message.Fields |= MessageSummaryItems.Envelope;
				} else if (atom.Equals ("FLAGS", StringComparison.OrdinalIgnoreCase)) {
					message.Flags = await ImapUtils.ParseFlagsListAsync (engine, atom, (HashSet<string>) message.Keywords, cancellationToken).ConfigureAwait (false);
					message.Fields |= MessageSummaryItems.Flags;
				} else if (atom.Equals ("MODSEQ", StringComparison.OrdinalIgnoreCase)) {
					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					// Note: Some IMAP servers (such as Zoho Mail) will return a MODSEQ of -1 in some cases (not sure why).
					//
					// If we get an invalid value, just ignore it.
					//
					// See https://github.com/jstedfast/MailKit/issues/1686 for details.
					if (ImapEngine.TryParseNumber64 (token, out value64)) {
						message.Fields |= MessageSummaryItems.ModSeq;
						message.ModSeq = value64;

						if (value64 > HighestModSeq)
							UpdateHighestModSeq (value64);
					}

					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
				} else if (atom.Equals ("UID", StringComparison.OrdinalIgnoreCase)) {
					value = await engine.ReadNonZeroNumberAsync (atom, cancellationToken).ConfigureAwait (false);

					message.UniqueId = new UniqueId (UidValidity, value);
					message.Fields |= MessageSummaryItems.UniqueId;
				} else if (atom.Equals ("EMAILID", StringComparison.OrdinalIgnoreCase)) {
					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					message.Fields |= MessageSummaryItems.EmailId;
					message.EmailId = (string) token.Value;

					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
				} else if (atom.Equals ("THREADID", StringComparison.OrdinalIgnoreCase)) {
					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					if (token.Type == ImapTokenType.OpenParen) {
						token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

						ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

						message.Fields |= MessageSummaryItems.ThreadId;
						message.ThreadId = (string) token.Value;

						token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

						ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					} else {
						ImapEngine.AssertToken (token, ImapTokenType.Nil, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

						message.Fields |= MessageSummaryItems.ThreadId;
						message.ThreadId = null;
					}
				} else if (atom.Equals ("X-GM-MSGID", StringComparison.OrdinalIgnoreCase)) {
					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					value64 = ImapEngine.ParseNumber64 (token, true, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					message.Fields |= MessageSummaryItems.GMailMessageId;
					message.GMailMessageId = value64;
				} else if (atom.Equals ("X-GM-THRID", StringComparison.OrdinalIgnoreCase)) {
					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					value64 = ImapEngine.ParseNumber64 (token, true, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					message.Fields |= MessageSummaryItems.GMailThreadId;
					message.GMailThreadId = value64;
				} else if (atom.Equals ("X-GM-LABELS", StringComparison.OrdinalIgnoreCase)) {
					message.GMailLabels = await ImapUtils.ParseLabelsListAsync (engine, cancellationToken).ConfigureAwait (false);
					message.Fields |= MessageSummaryItems.GMailLabels;
				} else if (atom.Equals ("ANNOTATION", StringComparison.OrdinalIgnoreCase)) {
					message.Annotations = await ImapUtils.ParseAnnotationsAsync (engine, cancellationToken).ConfigureAwait (false);
					message.Fields |= MessageSummaryItems.Annotations;
				} else if (atom.Equals ("PREVIEW", StringComparison.OrdinalIgnoreCase)) {
					format = string.Format (ImapEngine.GenericItemSyntaxErrorFormat, "PREVIEW", "{0}");
					message.PreviewText = await ImapUtils.ReadNStringTokenAsync (engine, format, false, cancellationToken).ConfigureAwait (false);
					message.Fields |= MessageSummaryItems.PreviewText;
				} else {
					// Unexpected or unknown token (such as XAOL.SPAM.REASON or XAOL-MSGID). Simply read 1 more token (the argument) and ignore.
					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					if (token.Type == ImapTokenType.OpenParen)
						await SkipParenthesizedListAsync (engine, cancellationToken).ConfigureAwait (false);
				}

				if (parenthesized) {
					// Note: This is the second half of the Lotus Domino IMAP server work-around.
					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);
					ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);
				}
			} while (true);

			ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

			completed (message);
		}

		Task UntaggedFetchSummaryItemsHandler (ImapEngine engine, ImapCommand ic, int index, bool doAsync)
		{
			var ctx = (FetchSummaryContext) ic.UserData!;
			var message = ctx.GetOrAdd (index);

			if (doAsync)
				return ParseSummaryItemsAsync (engine, message, OnMessageSummaryFetched, ic.CancellationToken);

			ParseSummaryItems (engine, message, OnMessageSummaryFetched, ic.CancellationToken);

			return Task.CompletedTask;
		}

		static bool IsEmptyExclude (HeaderSet headers, bool requestReferences)
		{
			// return whether or not we've got an empty set of excluded headers or if the user has requested the References header *and* asked us to exclude only the References header.
			return headers.Exclude && (headers.Count == 0 || (headers.Count == 1 && requestReferences && headers.Contains ("REFERENCES")));
		}

		static string FormatHeaderField (string field)
		{
			foreach (char c in field) {
				if (!ImapCommand.IsAtom (c)) {
					// HeaderSet guarantees printable ASCII. Escape '%' for the enclosing command format.
					return MimeUtils.Quote (field).Replace ("%", "%%");
				}
			}

			return field;
		}

		internal static string FormatSummaryItems (ImapEngine engine, IFetchRequest request, out bool previewText, bool isNotify = false)
		{
			var items = request.Items;

			if (!engine.Capabilities.Contains (ImapCapability.Preview) && (items & MessageSummaryItems.PreviewText) != 0) {
				// if the user wants the preview text, we will also need the UIDs and BODYSTRUCTUREs
				// so that we can request a preview of the body text in subsequent FETCH requests.
				items |= MessageSummaryItems.BodyStructure | MessageSummaryItems.UniqueId;
				items &= ~MessageSummaryItems.PreviewText;
				previewText = true;
			} else {
				previewText = false;
			}

			if ((items & MessageSummaryItems.BodyStructure) != 0 && (items & MessageSummaryItems.Body) != 0) {
				// don't query both the BODY and BODYSTRUCTURE, that's just dumb...
				items &= ~MessageSummaryItems.Body;
			}

			if (engine.QuirksMode != ImapQuirksMode.GMail && !isNotify) {
				if (items == MessageSummaryItems.All)
					return "ALL";

				if (items == MessageSummaryItems.Full)
					return "FULL";

				if (items == MessageSummaryItems.Fast)
					return "FAST";
			}

			var tokens = new List<string> ();

			// now add on any additional summary items...
			if ((items & MessageSummaryItems.UniqueId) != 0)
				tokens.Add ("UID");
			if ((items & MessageSummaryItems.Flags) != 0)
				tokens.Add ("FLAGS");
			if ((items & MessageSummaryItems.InternalDate) != 0)
				tokens.Add ("INTERNALDATE");
			if ((items & MessageSummaryItems.Size) != 0)
				tokens.Add ("RFC822.SIZE");
			if ((items & MessageSummaryItems.Envelope) != 0)
				tokens.Add ("ENVELOPE");
			if ((items & MessageSummaryItems.BodyStructure) != 0)
				tokens.Add ("BODYSTRUCTURE");
			if ((items & MessageSummaryItems.Body) != 0)
				tokens.Add ("BODY");

			if (engine.Capabilities.Contains (ImapCapability.CondStore)) {
				if ((items & MessageSummaryItems.ModSeq) != 0)
					tokens.Add ("MODSEQ");
			}

			if (engine.Capabilities.Contains (ImapCapability.Annotate)) {
				if ((items & MessageSummaryItems.Annotations) != 0)
					tokens.Add ("ANNOTATION (/* (value size))");
			}

			if (engine.Capabilities.Contains (ImapCapability.ObjectID)) {
				if ((items & MessageSummaryItems.EmailId) != 0)
					tokens.Add ("EMAILID");
				if ((items & MessageSummaryItems.ThreadId) != 0)
					tokens.Add ("THREADID");
			}

			if (engine.Capabilities.Contains (ImapCapability.SaveDate)) {
				if ((items & MessageSummaryItems.SaveDate) != 0)
					tokens.Add ("SAVEDATE");
			}

			if (engine.Capabilities.Contains (ImapCapability.Preview)) {
				if ((items & MessageSummaryItems.PreviewText) != 0) {
#if ENABLE_LAZY_PREVIEW_API
					if (request.PreviewOptions == PreviewOptions.Lazy)
						tokens.Add ("PREVIEW (LAZY)");
					else
						tokens.Add ("PREVIEW");
#else
					tokens.Add ("PREVIEW");
#endif
				}
			}

			if (engine.Capabilities.Contains (ImapCapability.GMailExt1)) {
				// now for the GMail extension items
				if ((items & MessageSummaryItems.GMailMessageId) != 0)
					tokens.Add ("X-GM-MSGID");
				if ((items & MessageSummaryItems.GMailThreadId) != 0)
					tokens.Add ("X-GM-THRID");
				if ((items & MessageSummaryItems.GMailLabels) != 0)
					tokens.Add ("X-GM-LABELS");
			}

			if (request.Headers != null) {
				bool requestReferences = (items & MessageSummaryItems.References) != 0;

				if (IsEmptyExclude (request.Headers, requestReferences)) {
					tokens.Add ("BODY.PEEK[HEADER]");
				} else if (request.Headers.Exclude) {
					var headerFields = new StringBuilder ("BODY.PEEK[HEADER.FIELDS.NOT (");

					foreach (var header in request.Headers) {
						if (requestReferences && header.Equals ("REFERENCES", StringComparison.Ordinal))
							continue;

						headerFields.Append (FormatHeaderField (header));
						headerFields.Append (' ');
					}

					headerFields[headerFields.Length - 1] = ')';
					headerFields.Append (']');

					tokens.Add (headerFields.ToString ());
				} else {
					var headerFields = new StringBuilder ("BODY.PEEK[HEADER.FIELDS (");

					foreach (var header in request.Headers) {
						headerFields.Append (FormatHeaderField (header));
						headerFields.Append (' ');
					}

					if (requestReferences && !request.Headers.Contains ("REFERENCES"))
						headerFields.Append ("REFERENCES ");

					headerFields[headerFields.Length - 1] = ')';
					headerFields.Append (']');

					tokens.Add (headerFields.ToString ());
				}
			} else if ((items & MessageSummaryItems.Headers) != 0) {
				tokens.Add ("BODY.PEEK[HEADER]");
			} else if ((items & MessageSummaryItems.References) != 0) {
				tokens.Add ("BODY.PEEK[HEADER.FIELDS (REFERENCES)]");
			}

			if (tokens.Count == 1 && !isNotify)
				return tokens[0];

			return string.Format ("({0})", string.Join (" ", tokens));
		}

		class FetchPreviewTextContext : FetchStreamContextBase
		{
			static readonly PlainTextPreviewer textPreviewer = new PlainTextPreviewer ();
			static readonly HtmlTextPreviewer htmlPreviewer = new HtmlTextPreviewer ();

			readonly FetchSummaryContext ctx;
			readonly ImapFolder folder;

			public FetchPreviewTextContext (ImapFolder folder, FetchSummaryContext ctx) : base (null)
			{
				this.folder = folder;
				this.ctx = ctx;
			}

			public override void Add (Section section, CancellationToken cancellationToken)
			{
				if (!ctx.TryGetValue (section.Index, out var message))
					return;

				var body = message.TextBody;
				TextPreviewer previewer;

				if (body == null) {
					previewer = htmlPreviewer;
					body = message.HtmlBody;
				} else {
					previewer = textPreviewer;
				}

				if (body == null)
					return;

				var charset = body.ContentType.Charset ?? "utf-8";
				ContentEncoding encoding;

				if (string.IsNullOrEmpty (body.ContentTransferEncoding) || !MimeUtils.TryParse (body.ContentTransferEncoding, out encoding))
					encoding = ContentEncoding.Unspecified;

				using (var memory = new MemoryStream ()) {
					var content = new MimeContent (section.Stream, encoding);

					content.DecodeTo (memory, cancellationToken);
					memory.Position = 0;

					try {
						message.PreviewText = previewer.GetPreviewText (memory, charset);
					} catch (DecoderFallbackException) {
						memory.Position = 0;

						message.PreviewText = previewer.GetPreviewText (memory, TextEncodings.Latin1);
					}

					message.Fields |= MessageSummaryItems.PreviewText;
					folder.OnMessageSummaryFetched (message);
				}

				return;
			}

			public override void SetUniqueId (int index, UniqueId uid, CancellationToken cancellationToken)
			{
				// no-op
			}
		}

		void ProcessFetchResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("FETCH");
		}

		ImapCommand QueueFetchPreviewTextCommand (FetchSummaryContext sctx, KeyValuePair<string, UniqueIdSet> pair, int octets, CancellationToken cancellationToken)
		{
			var uids = pair.Value;
			string specifier;

			if (!string.IsNullOrEmpty (pair.Key))
				specifier = pair.Key;
			else
				specifier = "TEXT";

			var command = string.Format (CultureInfo.InvariantCulture, "UID FETCH {0} (BODY.PEEK[{1}]<0.{2}>)\r\n", uids, specifier, octets);
			var ic = new ImapCommand (Engine, cancellationToken, this, command);
			var ctx = new FetchPreviewTextContext (this, sctx);

			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx;

			Engine.QueueCommand (ic);

			return ic;
		}

		void FetchPreviewText (FetchSummaryContext sctx, Dictionary<string, UniqueIdSet> bodies, int octets, CancellationToken cancellationToken)
		{
			foreach (var pair in bodies) {
				var ic = QueueFetchPreviewTextCommand (sctx, pair, octets, cancellationToken);
				var ctx = (FetchPreviewTextContext) ic.UserData!;

				try {
					Engine.Run (ic);

					ProcessFetchResponse (ic);
				} finally {
					ctx.Dispose ();
				}
			}
		}

		async Task FetchPreviewTextAsync (FetchSummaryContext sctx, Dictionary<string, UniqueIdSet> bodies, int octets, CancellationToken cancellationToken)
		{
			foreach (var pair in bodies) {
				var ic = QueueFetchPreviewTextCommand (sctx, pair, octets, cancellationToken);
				var ctx = (FetchPreviewTextContext) ic.UserData!;

				try {
					await Engine.RunAsync (ic).ConfigureAwait (false);

					ProcessFetchResponse (ic);
				} finally {
					ctx.Dispose ();
				}
			}
		}

		void CreateFetchPreviewTextMappings (FetchSummaryContext sctx, out Dictionary<string, UniqueIdSet> textBodies, out Dictionary<string, UniqueIdSet> htmlBodies)
		{
			textBodies = new Dictionary<string, UniqueIdSet> ();
			htmlBodies = new Dictionary<string, UniqueIdSet> ();

			foreach (var item in sctx.Messages) {
				Dictionary<string, UniqueIdSet> bodies;
				var message = (MessageSummary) item;
				var body = message.TextBody;

				if (body == null) {
					body = message.HtmlBody;
					bodies = htmlBodies;
				} else {
					bodies = textBodies;
				}

				if (body == null || body.Octets == 0) {
					message.Fields |= MessageSummaryItems.PreviewText;
					message.PreviewText = string.Empty;
					OnMessageSummaryFetched (message);
					continue;
				}

				if (!bodies.TryGetValue (body.PartSpecifier, out var uids)) {
					uids = new UniqueIdSet (SortOrder.Ascending);
					bodies.Add (body.PartSpecifier, uids);
				}

				uids.Add (message.UniqueId);
			}
		}

		void GetPreviewText (FetchSummaryContext sctx, CancellationToken cancellationToken)
		{
			CreateFetchPreviewTextMappings (sctx, out var textBodies, out var htmlBodies);

			MessageExpunged += sctx.OnMessageExpunged;

			try {
				FetchPreviewText (sctx, textBodies, PreviewTextLength, cancellationToken);
				FetchPreviewText (sctx, htmlBodies, PreviewHtmlLength, cancellationToken);
			} finally {
				MessageExpunged -= sctx.OnMessageExpunged;
			}
		}

		async Task GetPreviewTextAsync (FetchSummaryContext sctx, CancellationToken cancellationToken)
		{
			CreateFetchPreviewTextMappings (sctx, out var textBodies, out var htmlBodies);

			MessageExpunged += sctx.OnMessageExpunged;

			try {
				await FetchPreviewTextAsync (sctx, textBodies, PreviewTextLength, cancellationToken).ConfigureAwait (false);
				await FetchPreviewTextAsync (sctx, htmlBodies, PreviewHtmlLength, cancellationToken).ConfigureAwait (false);
			} finally {
				MessageExpunged -= sctx.OnMessageExpunged;
			}
		}

		internal static bool IsEmptyFetchRequest (IFetchRequest request)
		{
			return request.Items == MessageSummaryItems.None && (request.Headers == null || (request.Headers.Count == 0 && !request.Headers.Exclude));
		}

		bool CheckCanFetch (IList<UniqueId> uids, IFetchRequest request)
		{
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			if (request == null)
				throw new ArgumentNullException (nameof (request));

			if (request.ChangedSince.HasValue && !supportsModSeq)
				throw new NotSupportedException ("The ImapFolder does not support mod-sequences.");

			if (request.PartialRange.HasValue && !Engine.Capabilities.Contains (ImapCapability.Partial))
				throw new NotSupportedException ("The IMAP server does not support the PARTIAL extension.");

			CheckState (true, false);

			return uids.Count > 0 && !IsEmptyFetchRequest (request);
		}

		string CreateFetchCommand (IList<UniqueId> uids, IFetchRequest request, out bool previewText)
		{
			var query = FormatSummaryItems (Engine, request, out previewText);
			var command = new StringBuilder ("UID FETCH %s ");

			command.Append (query);

			if (request.ChangedSince.HasValue || request.PartialRange.HasValue) {
				command.Append (" (");

				if (request.ChangedSince.HasValue) {
					command.AppendFormat (CultureInfo.InvariantCulture, "CHANGEDSINCE {0}", request.ChangedSince.Value);

					if (Engine.QResyncEnabled)
						command.Append (" VANISHED");

					if (request.PartialRange.HasValue)
						command.Append (' ');
				}

				if (request.PartialRange.HasValue)
					command.Append ("PARTIAL ").Append (request.PartialRange.Value);

				command.Append (')');
			}

			command.Append ("\r\n");

			return command.ToString ();
		}

		IEnumerable<ImapCommand> CreateFetchCommands (IList<UniqueId> uids, IFetchRequest request, string command, CancellationToken cancellationToken)
		{
			var commands = Engine.CreateCommands (cancellationToken, this, command, uids);

			if (request.PartialRange.HasValue) {
				// Note: The PARTIAL fetch modifier applies to each FETCH command individually, so splitting the
				// set of UIDs into multiple FETCH commands would change the semantics of the request.
				var list = new List<ImapCommand> (commands);

				if (list.Count > 1)
					throw new NotSupportedException ("The set of unique identifiers is too large to fetch with a partial range.");

				return list;
			}

			return commands;
		}

		static int EstimateInitialCapacity (IList<UniqueId> uids)
		{
			if (uids is UniqueIdRange || uids is UniqueIdSet) {
				// UniqueIdRange is likely to refer to UIDs that have not yet been assigned or have been expunged,
				// so cap our maximum initial capacity to 1024 (a reasonable limit?).
				return Math.Min (uids.Count, 1024);
			}

			// If the user supplied an exact set of UIDs, then we'll assume they all exist
			// and therefore we can use the capacity of `uids` as our initial capacity.
			return uids.Count;
		}

		/// <summary>
		/// Fetches the message summaries for the specified message UIDs.
		/// </summary>
		/// <remarks>
		/// <para>Fetches the message summaries for the specified message UIDs.</para>
		/// <para>It should be noted that if another client has modified any message
		/// in the folder, the IMAP server may choose to return information that was
		/// not explicitly requested. It is therefore important to be prepared to
		/// handle both additional fields on a <see cref="IMessageSummary"/> for
		/// messages that were requested as well as summaries for messages that were
		/// not requested at all.</para>
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartsByUniqueId"/>
		/// </example>
		/// <returns>An enumeration of summaries for the requested messages.</returns>
		/// <param name="uids">The UIDs.</param>
		/// <param name="request">The fetch request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// One or more of the <paramref name="uids"/> is invalid.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>The <see cref="ImapFolder"/> does not support mod-sequences.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the PARTIAL extension.</para>
		/// <para>-or-</para>
		/// <para>The set of unique identifiers is too large to fetch with a partial range.</para>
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
		public override IList<IMessageSummary> Fetch (IList<UniqueId> uids, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			if (!CheckCanFetch (uids, request))
				return Array.Empty<IMessageSummary> ();

			var command = CreateFetchCommand (uids, request, out bool previewText);
			var ctx = new FetchSummaryContext (EstimateInitialCapacity (uids));

			MessageExpunged += ctx.OnMessageExpunged;

			try {
				foreach (var ic in CreateFetchCommands (uids, request, command, cancellationToken)) {
					var chunk = ic.UniqueIds!;

					ic.RegisterUntaggedHandler ("FETCH", UntaggedFetchSummaryItemsHandler);
					ic.UserData = ctx;

					request.OnStarted (this, chunk);

					ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
					Engine.QueueCommand (ic);

					Engine.Run (ic);

					ProcessFetchResponse (ic);

					request.OnCompleted (this, chunk);
				}
			} finally {
				MessageExpunged -= ctx.OnMessageExpunged;
			}

			if (previewText)
				GetPreviewText (ctx, cancellationToken);

			return ctx.Messages.AsReadOnly ();
		}

		/// <summary>
		/// Asynchronously fetches the message summaries for the specified message UIDs.
		/// </summary>
		/// <remarks>
		/// <para>Fetches the message summaries for the specified message UIDs.</para>
		/// <para>It should be noted that if another client has modified any message
		/// in the folder, the IMAP server may choose to return information that was
		/// not explicitly requested. It is therefore important to be prepared to
		/// handle both additional fields on a <see cref="IMessageSummary"/> for
		/// messages that were requested as well as summaries for messages that were
		/// not requested at all.</para>
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartsByUniqueId"/>
		/// </example>
		/// <returns>An enumeration of summaries for the requested messages.</returns>
		/// <param name="uids">The UIDs.</param>
		/// <param name="request">The fetch request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// One or more of the <paramref name="uids"/> is invalid.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>The <see cref="ImapFolder"/> does not support mod-sequences.</para>
		/// <para>-or-</para>
		/// <para>The IMAP server does not support the PARTIAL extension.</para>
		/// <para>-or-</para>
		/// <para>The set of unique identifiers is too large to fetch with a partial range.</para>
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
		public override async Task<IList<IMessageSummary>> FetchAsync (IList<UniqueId> uids, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			if (!CheckCanFetch (uids, request))
				return Array.Empty<IMessageSummary> ();

			var command = CreateFetchCommand (uids, request, out bool previewText);
			var ctx = new FetchSummaryContext (EstimateInitialCapacity (uids));

			MessageExpunged += ctx.OnMessageExpunged;

			try {
				foreach (var ic in CreateFetchCommands (uids, request, command, cancellationToken)) {
					var chunk = ic.UniqueIds!;

					ic.RegisterUntaggedHandler ("FETCH", UntaggedFetchSummaryItemsHandler);
					ic.UserData = ctx;

					request.OnStarted (this, chunk);

					ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
					Engine.QueueCommand (ic);

					await Engine.RunAsync (ic).ConfigureAwait (false);

					ProcessFetchResponse (ic);

					request.OnCompleted (this, chunk);
				}
			} finally {
				MessageExpunged -= ctx.OnMessageExpunged;
			}

			if (previewText)
				await GetPreviewTextAsync (ctx, cancellationToken).ConfigureAwait (false);

			return ctx.Messages.AsReadOnly ();
		}

		bool CheckCanFetch (IList<int> indexes, IFetchRequest request)
		{
			if (indexes == null)
				throw new ArgumentNullException (nameof (indexes));

			if (request == null)
				throw new ArgumentNullException (nameof (request));

			if (request.ChangedSince.HasValue && !supportsModSeq)
				throw new NotSupportedException ("The ImapFolder does not support mod-sequences.");

			if (request.PartialRange.HasValue)
				throw new NotSupportedException ("The PARTIAL extension only supports UID-based FETCH requests.");

			CheckState (true, false);
			CheckAllowIndexes ();

			return indexes.Count > 0 && !IsEmptyFetchRequest (request);
		}

		ImapCommand QueueFetchCommand (IList<int> indexes, IFetchRequest request, CancellationToken cancellationToken, out bool previewText)
		{
			var query = FormatSummaryItems (Engine, request, out previewText);
			var set = ImapUtils.FormatIndexSet (Engine, indexes);
			var changedSince = string.Empty;

			if (request.ChangedSince.HasValue)
				changedSince = string.Format (CultureInfo.InvariantCulture, " (CHANGEDSINCE {0})", request.ChangedSince.Value);

			var command = string.Format ("FETCH {0} {1}{2}\r\n", set, query, changedSince);
			var ic = new ImapCommand (Engine, cancellationToken, this, command);
			var ctx = new FetchSummaryContext (indexes.Count);

			ic.RegisterUntaggedHandler ("FETCH", UntaggedFetchSummaryItemsHandler);
			ic.UserData = ctx;

			request.OnStarted (this, indexes);

			ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
			Engine.QueueCommand (ic);

			return ic;
		}

		/// <summary>
		/// Fetches the message summaries for the specified message indexes.
		/// </summary>
		/// <remarks>
		/// <para>Fetches the message summaries for the specified message indexes.</para>
		/// <para>It should be noted that if another client has modified any message
		/// in the folder, the IMAP server may choose to return information that was
		/// not explicitly requested. It is therefore important to be prepared to
		/// handle both additional fields on a <see cref="IMessageSummary"/> for
		/// messages that were requested as well as summaries for messages that were
		/// not requested at all.</para>
		/// </remarks>
		/// <returns>An enumeration of summaries for the requested messages.</returns>
		/// <param name="indexes">The indexes.</param>
		/// <param name="request">The fetch request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="indexes"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// One or more of the <paramref name="indexes"/> is invalid.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>The <see cref="ImapFolder"/> does not support mod-sequences.</para>
		/// <para>-or-</para>
		/// <para>The fetch request included a partial range, which is only supported for UID-based FETCH requests.</para>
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
		public override IList<IMessageSummary> Fetch (IList<int> indexes, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			if (!CheckCanFetch (indexes, request))
				return Array.Empty<IMessageSummary> ();

			var ic = QueueFetchCommand (indexes, request, cancellationToken, out bool previewText);
			var ctx = (FetchSummaryContext) ic.UserData!;

			Engine.Run (ic);

			ProcessFetchResponse (ic);

			request.OnCompleted (this, indexes);

			if (previewText)
				GetPreviewText (ctx, cancellationToken);

			return ctx.Messages.AsReadOnly ();
		}

		/// <summary>
		/// Asynchronously fetches the message summaries for the specified message indexes.
		/// </summary>
		/// <remarks>
		/// <para>Fetches the message summaries for the specified message indexes.</para>
		/// <para>It should be noted that if another client has modified any message
		/// in the folder, the IMAP server may choose to return information that was
		/// not explicitly requested. It is therefore important to be prepared to
		/// handle both additional fields on a <see cref="IMessageSummary"/> for
		/// messages that were requested as well as summaries for messages that were
		/// not requested at all.</para>
		/// </remarks>
		/// <returns>An enumeration of summaries for the requested messages.</returns>
		/// <param name="indexes">The indexes.</param>
		/// <param name="request">The fetch request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="indexes"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// One or more of the <paramref name="indexes"/> is invalid.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>The <see cref="ImapFolder"/> does not support mod-sequences.</para>
		/// <para>-or-</para>
		/// <para>The fetch request included a partial range, which is only supported for UID-based FETCH requests.</para>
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
		public override async Task<IList<IMessageSummary>> FetchAsync (IList<int> indexes, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			if (!CheckCanFetch (indexes, request))
				return Array.Empty<IMessageSummary> ();

			var ic = QueueFetchCommand (indexes, request, cancellationToken, out bool previewText);
			var ctx = (FetchSummaryContext) ic.UserData!;

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessFetchResponse (ic);

			request.OnCompleted (this, indexes);

			if (previewText)
				await GetPreviewTextAsync (ctx, cancellationToken).ConfigureAwait (false);

			return ctx.Messages.AsReadOnly ();
		}

		static string GetFetchRange (int min, int max)
		{
			var minValue = (min + 1).ToString (CultureInfo.InvariantCulture);

			if (min == max)
				return minValue;

			var maxValue = max != -1 ? (max + 1).ToString (CultureInfo.InvariantCulture) : "*";

			return string.Format (CultureInfo.InvariantCulture, "{0}:{1}", minValue, maxValue);
		}

		IList<int> GetFetchIndexes (int min, int max)
		{
			int last = Count - 1;

			if (max == -1) {
				// Note: "min:*" always includes the last message, even if min is beyond the end of the folder.
				return new IndexRange (Math.Min (min, last), last);
			}

			return new IndexRange (min, Math.Min (max, last));
		}

		bool CheckCanFetch (int min, int max, IFetchRequest request)
		{
			if (min < 0)
				throw new ArgumentOutOfRangeException (nameof (min));

			if (max != -1 && max < min)
				throw new ArgumentOutOfRangeException (nameof (max));

			if (request == null)
				throw new ArgumentNullException (nameof (request));

			if (request.ChangedSince.HasValue && !supportsModSeq)
				throw new NotSupportedException ("The ImapFolder does not support mod-sequences.");

			if (request.PartialRange.HasValue)
				throw new NotSupportedException ("The PARTIAL extension only supports UID-based FETCH requests.");

			CheckState (true, false);
			CheckAllowIndexes ();

			return Count > 0 && !IsEmptyFetchRequest (request);
		}

		ImapCommand QueueFetchCommand (int min, int max, IFetchRequest request, CancellationToken cancellationToken, out bool previewText, out IList<int> indexes)
		{
			int capacity = Math.Max (max < 0 || max > Count ? Count : max, min) - min;
			var query = FormatSummaryItems (Engine, request, out previewText);
			var set = GetFetchRange (min, max);
			var changedSince = string.Empty;

			if (request.ChangedSince.HasValue)
				changedSince = string.Format (CultureInfo.InvariantCulture, " (CHANGEDSINCE {0})", request.ChangedSince.Value);

			var command = string.Format ("FETCH {0} {1}{2}\r\n", set, query, changedSince);
			var ic = new ImapCommand (Engine, cancellationToken, this, command);
			var ctx = new FetchSummaryContext (capacity);

			ic.RegisterUntaggedHandler ("FETCH", UntaggedFetchSummaryItemsHandler);
			ic.UserData = ctx;

			indexes = GetFetchIndexes (min, max);
			request.OnStarted (this, indexes);

			ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
			Engine.QueueCommand (ic);

			return ic;
		}

		/// <summary>
		/// Fetches the message summaries for the messages between the two indexes, inclusive.
		/// </summary>
		/// <remarks>
		/// <para>Fetches the message summaries for the messages between the two
		/// indexes, inclusive.</para>
		/// <para>It should be noted that if another client has modified any message
		/// in the folder, the IMAP server may choose to return information that was
		/// not explicitly requested. It is therefore important to be prepared to
		/// handle both additional fields on a <see cref="IMessageSummary"/> for
		/// messages that were requested as well as summaries for messages that were
		/// not requested at all.</para>
		/// </remarks>
		/// <returns>An enumeration of summaries for the requested messages.</returns>
		/// <param name="min">The minimum index.</param>
		/// <param name="max">The maximum index, or <c>-1</c> to specify no upper bound.</param>
		/// <param name="request">The fetch request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="min"/> is out of range.</para>
		/// <para>-or-</para>
		/// <para><paramref name="max"/> is out of range.</para>
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="request"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>The <see cref="ImapFolder"/> does not support mod-sequences.</para>
		/// <para>-or-</para>
		/// <para>The fetch request included a partial range, which is only supported for UID-based FETCH requests.</para>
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
		public override IList<IMessageSummary> Fetch (int min, int max, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			if (!CheckCanFetch (min, max, request))
				return Array.Empty<IMessageSummary> ();

			var ic = QueueFetchCommand (min, max, request, cancellationToken, out bool previewText, out var indexes);
			var ctx = (FetchSummaryContext) ic.UserData!;

			Engine.Run (ic);

			ProcessFetchResponse (ic);

			request.OnCompleted (this, indexes);

			if (previewText)
				GetPreviewText (ctx, cancellationToken);

			return ctx.Messages.AsReadOnly ();
		}

		/// <summary>
		/// Asynchronously fetches the message summaries for the messages between the two indexes, inclusive.
		/// </summary>
		/// <remarks>
		/// <para>Fetches the message summaries for the messages between the two
		/// indexes, inclusive.</para>
		/// <para>It should be noted that if another client has modified any message
		/// in the folder, the IMAP server may choose to return information that was
		/// not explicitly requested. It is therefore important to be prepared to
		/// handle both additional fields on a <see cref="IMessageSummary"/> for
		/// messages that were requested as well as summaries for messages that were
		/// not requested at all.</para>
		/// </remarks>
		/// <returns>An enumeration of summaries for the requested messages.</returns>
		/// <param name="min">The minimum index.</param>
		/// <param name="max">The maximum index, or <c>-1</c> to specify no upper bound.</param>
		/// <param name="request">The fetch request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="min"/> is out of range.</para>
		/// <para>-or-</para>
		/// <para><paramref name="max"/> is out of range.</para>
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="request"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>The <see cref="ImapFolder"/> does not support mod-sequences.</para>
		/// <para>-or-</para>
		/// <para>The fetch request included a partial range, which is only supported for UID-based FETCH requests.</para>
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
		public override async Task<IList<IMessageSummary>> FetchAsync (int min, int max, IFetchRequest request, CancellationToken cancellationToken = default)
		{
			if (!CheckCanFetch (min, max, request))
				return Array.Empty<IMessageSummary> ();

			var ic = QueueFetchCommand (min, max, request, cancellationToken, out bool previewText, out var indexes);
			var ctx = (FetchSummaryContext) ic.UserData!;

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessFetchResponse (ic);

			request.OnCompleted (this, indexes);

			if (previewText)
				await GetPreviewTextAsync (ctx, cancellationToken).ConfigureAwait (false);

			return ctx.Messages.AsReadOnly ();
		}

		/// <summary>
		/// Create a backing stream for use with the GetMessage, GetBodyPart, and GetStream methods.
		/// </summary>
		/// <remarks>
		/// <para>Allows subclass implementations to override the type of stream
		/// created for use with the GetMessage, GetBodyPart and GetStream methods.</para>
		/// <para>This could be useful for subclass implementations that intend to implement
		/// support for caching and/or for subclass implementations that want to use
		/// temporary file streams instead of memory-based streams for larger amounts of
		/// message data.</para>
		/// <para>Subclasses that implement caching using this API should wait for
		/// <see cref="CommitStream"/> before adding the stream to their cache.</para>
		/// <para>Streams returned by this method SHOULD clean up any allocated resources
		/// such as deleting temporary files from the file system.</para>
		/// <note type="note">The <paramref name="uid"/> will not be available for the various
		/// GetMessage(), GetBodyPart() and GetStream() methods that take a message index rather
		/// than a <see cref="UniqueId"/>. It may also not be available if the IMAP server
		/// response does not specify the <c>UID</c> value prior to sending the <c>literal-string</c>
		/// token containing the message stream.</note>
		/// </remarks>
		/// <seealso cref="CommitStream"/>
		/// <returns>The stream.</returns>
		/// <param name="uid">The unique identifier of the message, if available.</param>
		/// <param name="section">The section of the message that is being fetched.</param>
		/// <param name="offset">The starting offset of the message section being fetched.</param>
		/// <param name="length">The length of the stream being fetched, measured in bytes.</param>
		protected virtual Stream CreateStream (UniqueId? uid, string section, long offset, long length)
		{
			if (length > 4096)
				return new MemoryBlockStream ();

			return new MemoryStream ((int) length);
		}

		/// <summary>
		/// Commit a stream returned by <see cref="CreateStream"/>.
		/// </summary>
		/// <remarks>
		/// <para>Commits a stream returned by <see cref="CreateStream"/>.</para>
		/// <para>This method is called only after both the message data has successfully
		/// been written to the stream returned by <see cref="CreateStream"/> and a
		/// <see cref="UniqueId"/> has been obtained for the associated message.</para>
		/// <para>For subclasses implementing caching, this method should be used for
		/// committing the stream to their cache.</para>
		/// <note type="note">Subclass implementations may take advantage of the fact that
		/// <see cref="CommitStream"/> allows returning a new <see cref="System.IO.Stream"/>
		/// reference if they move a file on the file system and wish to return a new
		/// <see cref="System.IO.FileStream"/> based on the new path, for example.</note>
		/// </remarks>
		/// <seealso cref="CreateStream"/>
		/// <returns>The stream.</returns>
		/// <param name="stream">The stream.</param>
		/// <param name="uid">The unique identifier of the message.</param>
		/// <param name="section">The section of the message that the stream represents.</param>
		/// <param name="offset">The starting offset of the message section.</param>
		/// <param name="length">The length of the stream, measured in bytes.</param>
		protected virtual Stream CommitStream (Stream stream, UniqueId uid, string section, long offset, long length)
		{
			return stream;
		}

		HeaderList ParseHeaders (Stream stream, CancellationToken cancellationToken)
		{
			try {
				return Engine.ParseHeaders (stream, cancellationToken);
			} finally {
				stream.Dispose ();
			}
		}

		async Task<HeaderList> ParseHeadersAsync (Stream stream, CancellationToken cancellationToken)
		{
			try {
				return await Engine.ParseHeadersAsync (stream, cancellationToken).ConfigureAwait (false);
			} finally {
				stream.Dispose ();
			}
		}

		static MimeContentStorage GetContentStorage (Stream stream)
		{
			if (stream.CanSeek && (stream is MemoryStream || stream is MemoryBlockStream))
				return MimeContentStorage.Source;

			return MimeContentStorage.Memory;
		}

		MimeMessage ParseMessage (Stream stream, CancellationToken cancellationToken)
		{
			var storage = GetContentStorage (stream);

			try {
				return Engine.ParseMessage (stream, storage, cancellationToken);
			} finally {
				if (storage == MimeContentStorage.Memory)
					stream.Dispose ();
			}
		}

		async Task<MimeMessage> ParseMessageAsync (Stream stream, CancellationToken cancellationToken)
		{
			var storage = GetContentStorage (stream);

			try {
				return await Engine.ParseMessageAsync (stream, storage, cancellationToken).ConfigureAwait (false);
			} finally {
				if (storage == MimeContentStorage.Memory)
					stream.Dispose ();
			}
		}

		MimeEntity ParseEntity (Stream stream, MimeContentStorage storage, CancellationToken cancellationToken)
		{
			try {
				return Engine.ParseEntity (stream, storage, cancellationToken);
			} finally {
				if (storage == MimeContentStorage.Memory)
					stream.Dispose ();
			}
		}

		async Task<MimeEntity> ParseEntityAsync (Stream stream, MimeContentStorage storage, CancellationToken cancellationToken)
		{
			try {
				return await Engine.ParseEntityAsync (stream, storage, cancellationToken).ConfigureAwait (false);
			} finally {
				if (storage == MimeContentStorage.Memory)
					stream.Dispose ();
			}
		}

		class Section
		{
			public readonly int Index;
			public UniqueId? UniqueId;
			public readonly Stream Stream;
			public readonly string Name;
			public readonly long Offset;
			public readonly long Length;

			public Section (Stream stream, int index, UniqueId? uid, string name, long offset, long length)
			{
				Stream = stream;
				Offset = offset;
				Length = length;
				UniqueId = uid;
				Index = index;
				Name = name;
			}
		}

		abstract class FetchStreamContextBase : IDisposable
		{
			public readonly List<Section> Sections = new List<Section> ();
			readonly ITransferProgress? progress;

			protected FetchStreamContextBase (ITransferProgress? progress)
			{
				this.progress = progress;
			}

			public abstract void Add (Section section, CancellationToken cancellationToken);

			public virtual Task AddAsync (Section section, CancellationToken cancellationToken)
			{
				Add (section, cancellationToken);

				return Task.CompletedTask;
			}

			public virtual bool Contains (int index, string specifier, [NotNullWhen (true)] out Section? section)
			{
				section = null;
				return false;
			}

			public abstract void SetUniqueId (int index, UniqueId uid, CancellationToken cancellationToken);

			public virtual Task SetUniqueIdAsync (int index, UniqueId uid, CancellationToken cancellationToken)
			{
				SetUniqueId (index, uid, cancellationToken);

				return Task.CompletedTask;
			}

			public void Report (long nread, long total)
			{
				if (progress == null)
					return;

				progress.Report (nread, total);
			}

			public void Dispose ()
			{
				for (int i = 0; i < Sections.Count; i++) {
					var section = Sections[i];

					try {
						section.Stream.Dispose ();
					} catch (IOException) {
					}
				}
			}
		}

		class FetchStreamContext : FetchStreamContextBase
		{
			public FetchStreamContext (ITransferProgress? progress) : base (progress)
			{
			}

			public override void Add (Section section, CancellationToken cancellationToken)
			{
				Sections.Add (section);
			}

			public bool TryGetSection (UniqueId uid, string specifier, [NotNullWhen (true)] out Section? section, bool remove = false)
			{
				for (int i = 0; i < Sections.Count; i++) {
					var item = Sections[i];

					if (!item.UniqueId.HasValue || item.UniqueId.Value != uid)
						continue;

					if (item.Name.Equals (specifier, StringComparison.OrdinalIgnoreCase)) {
						if (remove)
							Sections.RemoveAt (i);

						section = item;
						return true;
					}
				}

				section = null;

				return false;
			}

			public bool TryGetSection (int index, string specifier, [NotNullWhen (true)] out Section? section, bool remove = false)
			{
				for (int i = 0; i < Sections.Count; i++) {
					var item = Sections[i];

					if (item.Index != index)
						continue;

					if (item.Name.Equals (specifier, StringComparison.OrdinalIgnoreCase)) {
						if (remove)
							Sections.RemoveAt (i);

						section = item;
						return true;
					}
				}

				section = null;

				return false;
			}

			public override void SetUniqueId (int index, UniqueId uid, CancellationToken cancellationToken)
			{
				for (int i = 0; i < Sections.Count; i++) {
					if (Sections[i].Index == index)
						Sections[i].UniqueId = uid;
				}
			}
		}

		void FetchStream (ImapEngine engine, ImapCommand ic, int index)
		{
			var token = engine.ReadToken (ic.CancellationToken);
			var ctx = (FetchStreamContextBase) ic.UserData!;
			var sectionBuilder = new StringBuilder ();
			IList<Annotation>? annotations = null;
			MessageFlags flags = MessageFlags.None;
			HashSet<string>? keywords = null;
			IList<string>? labels = null;
			long nread = 0, size = 0;
			UniqueId? uid = null;
			ulong? modseq = null;
			Stream stream;
			string name;
			byte[] buf;
			int n;

			ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

			do {
				token = engine.ReadToken (ic.CancellationToken);

				if (token.Type == ImapTokenType.Eoln) {
					// Note: Most likely the message body was calculated to be 1 or 2 bytes too
					// short (e.g. did not include the trailing <CRLF>) and that is the EOLN we just
					// reached. Ignore it and continue as normal.
					//
					// See https://github.com/jstedfast/MailKit/issues/954 for details.
					token = engine.ReadToken (ic.CancellationToken);
				}

				if (token.Type == ImapTokenType.CloseParen)
					break;

				ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

				var atom = (string) token.Value;
				long offset = 0, length;
				uint value;

				if (atom.Equals ("BODY", StringComparison.OrdinalIgnoreCase)) {
					token = engine.ReadToken (ic.CancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.OpenBracket, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					sectionBuilder.Clear ();

					do {
						token = engine.ReadToken (ic.CancellationToken);

						if (token.Type == ImapTokenType.CloseBracket)
							break;

						if (token.Type == ImapTokenType.OpenParen) {
							sectionBuilder.Append (" (");

							do {
								token = engine.ReadToken (ic.CancellationToken);

								if (token.Type == ImapTokenType.CloseParen)
									break;

								// the header field names will generally be atoms or qstrings but may also be literals
								engine.UngetToken (token);

								var field = ImapUtils.ReadStringToken (engine, ImapEngine.FetchBodySyntaxErrorFormat, ic.CancellationToken);

								sectionBuilder.Append (field);
								sectionBuilder.Append (' ');
							} while (true);

							if (sectionBuilder[sectionBuilder.Length - 1] == ' ')
								sectionBuilder.Length--;

							sectionBuilder.Append (')');
						} else {
							ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

							sectionBuilder.Append ((string) token.Value);
						}
					} while (true);

					ImapEngine.AssertToken (token, ImapTokenType.CloseBracket, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					token = engine.ReadToken (ic.CancellationToken);

					if (token.Type == ImapTokenType.Atom) {
						// this might be a region ("<###>")
						var expr = (string) token.Value;

						if (expr.Length > 2 && expr[0] == '<' && expr[expr.Length - 1] == '>') {
							var region = expr.Substring (1, expr.Length - 2);

							long.TryParse (region, NumberStyles.None, CultureInfo.InvariantCulture, out offset);

							token = engine.ReadToken (ic.CancellationToken);
						}
					}

					name = sectionBuilder.ToString ();

					switch (token.Type) {
					case ImapTokenType.Literal:
						length = (long) token.Value;
						size += length;

						stream = CreateStream (uid, name, offset, length);

						buf = ArrayPool<byte>.Shared.Rent (BufferSize);

						try {
							do {
								n = engine.Stream!.Read (buf, 0, BufferSize, ic.CancellationToken);

								if (n > 0) {
									stream.Write (buf, 0, n);
									nread += n;

									ctx.Report (nread, size);
								} else {
									break;
								}
							} while (true);

							stream.Position = 0;
						} catch {
							stream?.Dispose ();
							throw;
						} finally {
							ArrayPool<byte>.Shared.Return (buf);
						}
						break;
					case ImapTokenType.QString:
					case ImapTokenType.Atom:
						buf = Encoding.UTF8.GetBytes ((string) token.Value);
						length = buf.Length;
						nread += length;
						size += length;

						stream = CreateStream (uid, name, offset, length);

						try {
							stream.Write (buf, 0, buf.Length);
							ctx.Report (nread, size);
							stream.Position = 0;
						} catch {
							stream?.Dispose ();
							throw;
						}
						break;
					case ImapTokenType.Nil:
						stream = CreateStream (uid, name, offset, 0);
						length = 0;
						break;
					case ImapTokenType.CloseParen:
						// Note: Yandex IMAP servers sometimes do not include the BODY[<section>] content value in the FETCH response.
						//
						// See https://github.com/jstedfast/MailKit/issues/1708 for details.
						//
						// Unget the ')' token and pretend we got a NIL token.
						engine.UngetToken (token);
						goto case ImapTokenType.Nil;
					default:
						throw ImapEngine.UnexpectedToken (ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					}

					if (uid.HasValue)
						stream = CommitStream (stream, uid.Value, name, offset, length);

					// prevent leaks in the (invalid) case where a section may be returned twice
					if (ctx.Contains (index, name, out var section))
						section.Stream.Dispose ();

					section = new Section (stream, index, uid, name, offset, length);
					ctx.Add (section, ic.CancellationToken);
				} else if (atom.Equals ("UID", StringComparison.OrdinalIgnoreCase)) {
					value = engine.ReadNonZeroNumber (atom, ic.CancellationToken);
					uid = new UniqueId (UidValidity, value);

					ctx.SetUniqueId (index, uid.Value, ic.CancellationToken);
				} else if (atom.Equals ("MODSEQ", StringComparison.OrdinalIgnoreCase)) {
					token = engine.ReadToken (ic.CancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					token = engine.ReadToken (ic.CancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					// Note: Some IMAP servers (such as Zoho Mail) will return a MODSEQ of -1 in some cases (not sure why).
					//
					// If we get an invalid value, just ignore it.
					//
					// See https://github.com/jstedfast/MailKit/issues/1686 for details.
					if (ImapEngine.TryParseNumber64 (token, out ulong n64)) {
						if (n64 > HighestModSeq)
							UpdateHighestModSeq (n64);

						modseq = n64;
					}

					token = engine.ReadToken (ic.CancellationToken);

					ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
				} else if (atom.Equals ("FLAGS", StringComparison.OrdinalIgnoreCase)) {
					// even though we didn't request this piece of information, the IMAP server
					// may send it if another client has recently modified the message flags.
					keywords = new HashSet<string> (StringComparer.Ordinal);
					flags = ImapUtils.ParseFlagsList (engine, atom, keywords, ic.CancellationToken);
				} else if (atom.Equals ("X-GM-LABELS", StringComparison.OrdinalIgnoreCase)) {
					// even though we didn't request this piece of information, the IMAP server
					// may send it if another client has recently modified the message labels.
					labels = ImapUtils.ParseLabelsList (engine, ic.CancellationToken);
				} else if (atom.Equals ("ANNOTATION", StringComparison.OrdinalIgnoreCase)) {
					// even though we didn't request this piece of information, the IMAP server
					// may send it if another client has recently modified the message annotations.
					annotations = ImapUtils.ParseAnnotations (engine, ic.CancellationToken);
				} else {
					// Unexpected or unknown token (such as XAOL.SPAM.REASON or XAOL-MSGID). Simply read 1 more token (the argument) and ignore.
					token = engine.ReadToken (ic.CancellationToken);

					if (token.Type == ImapTokenType.OpenParen)
						SkipParenthesizedList (engine, ic.CancellationToken);
				}
			} while (true);

			ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

			if (keywords != null)
				OnMessageFlagsChanged (new MessageFlagsChangedEventArgs (index, flags, keywords) { UniqueId = uid, ModSeq = modseq });

			if (labels != null)
				OnMessageLabelsChanged (new MessageLabelsChangedEventArgs (index, labels) { UniqueId = uid, ModSeq = modseq });

			if (annotations != null)
				OnAnnotationsChanged (new AnnotationsChangedEventArgs (index, annotations) { UniqueId = uid, ModSeq = modseq });

			if (modseq.HasValue)
				OnModSeqChanged (new ModSeqChangedEventArgs (index, modseq.Value) { UniqueId = uid });
		}

		async Task FetchStreamAsync (ImapEngine engine, ImapCommand ic, int index)
		{
			var token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);
			var ctx = (FetchStreamContextBase) ic.UserData!;
			var sectionBuilder = new StringBuilder ();
			IList<Annotation>? annotations = null;
			MessageFlags flags = MessageFlags.None;
			HashSet<string>? keywords = null;
			IList<string>? labels = null;
			long nread = 0, size = 0;
			UniqueId? uid = null;
			ulong? modseq = null;
			Stream stream;
			string name;
			byte[] buf;
			int n;

			ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

			do {
				token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

				if (token.Type == ImapTokenType.Eoln) {
					// Note: Most likely the message body was calculated to be 1 or 2 bytes too
					// short (e.g. did not include the trailing <CRLF>) and that is the EOLN we just
					// reached. Ignore it and continue as normal.
					//
					// See https://github.com/jstedfast/MailKit/issues/954 for details.
					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);
				}

				if (token.Type == ImapTokenType.CloseParen)
					break;

				ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

				var atom = (string) token.Value;
				long offset = 0, length;
				uint value;

				if (atom.Equals ("BODY", StringComparison.OrdinalIgnoreCase)) {
					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.OpenBracket, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					sectionBuilder.Clear ();

					do {
						token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

						if (token.Type == ImapTokenType.CloseBracket)
							break;

						if (token.Type == ImapTokenType.OpenParen) {
							sectionBuilder.Append (" (");

							do {
								token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

								if (token.Type == ImapTokenType.CloseParen)
									break;

								// the header field names will generally be atoms or qstrings but may also be literals
								engine.UngetToken (token);

								var field = await ImapUtils.ReadStringTokenAsync (engine, ImapEngine.FetchBodySyntaxErrorFormat, ic.CancellationToken).ConfigureAwait (false);

								sectionBuilder.Append (field);
								sectionBuilder.Append (' ');
							} while (true);

							if (sectionBuilder[sectionBuilder.Length - 1] == ' ')
								sectionBuilder.Length--;

							sectionBuilder.Append (')');
						} else {
							ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

							sectionBuilder.Append ((string) token.Value);
						}
					} while (true);

					ImapEngine.AssertToken (token, ImapTokenType.CloseBracket, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					if (token.Type == ImapTokenType.Atom) {
						// this might be a region ("<###>")
						var expr = (string) token.Value;

						if (expr.Length > 2 && expr[0] == '<' && expr[expr.Length - 1] == '>') {
							var region = expr.Substring (1, expr.Length - 2);

							long.TryParse (region, NumberStyles.None, CultureInfo.InvariantCulture, out offset);

							token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);
						}
					}

					name = sectionBuilder.ToString ();

					switch (token.Type) {
					case ImapTokenType.Literal:
						length = (long) token.Value;
						size += length;

						stream = CreateStream (uid, name, offset, length);

						buf = ArrayPool<byte>.Shared.Rent (BufferSize);

						try {
							do {
								n = await engine.Stream!.ReadAsync (buf, 0, BufferSize, ic.CancellationToken).ConfigureAwait (false);

								if (n > 0) {
									stream.Write (buf, 0, n);
									nread += n;

									ctx.Report (nread, size);
								} else {
									break;
								}
							} while (true);

							stream.Position = 0;
						} catch {
							stream?.Dispose ();
							throw;
						} finally {
							ArrayPool<byte>.Shared.Return (buf);
						}
						break;
					case ImapTokenType.QString:
					case ImapTokenType.Atom:
						buf = Encoding.UTF8.GetBytes ((string) token.Value);
						length = buf.Length;
						nread += length;
						size += length;

						stream = CreateStream (uid, name, offset, length);

						try {
							stream.Write (buf, 0, buf.Length);
							ctx.Report (nread, size);
							stream.Position = 0;
						} catch {
							stream?.Dispose ();
							throw;
						}
						break;
					case ImapTokenType.Nil:
						stream = CreateStream (uid, name, offset, 0);
						length = 0;
						break;
					case ImapTokenType.CloseParen:
						// Note: Yandex IMAP servers sometimes do not include the BODY[<section>] content value in the FETCH response.
						//
						// See https://github.com/jstedfast/MailKit/issues/1708 for details.
						//
						// Unget the ')' token and pretend we got a NIL token.
						engine.UngetToken (token);
						goto case ImapTokenType.Nil;
					default:
						throw ImapEngine.UnexpectedToken (ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
					}

					if (uid.HasValue)
						stream = CommitStream (stream, uid.Value, name, offset, length);

					// prevent leaks in the (invalid) case where a section may be returned twice
					if (ctx.Contains (index, name, out var section))
						section.Stream.Dispose ();

					section = new Section (stream, index, uid, name, offset, length);
					await ctx.AddAsync (section, ic.CancellationToken).ConfigureAwait (false);
				} else if (atom.Equals ("UID", StringComparison.OrdinalIgnoreCase)) {
					value = await engine.ReadNonZeroNumberAsync (atom, ic.CancellationToken).ConfigureAwait (false);
					uid = new UniqueId (UidValidity, value);

					await ctx.SetUniqueIdAsync (index, uid.Value, ic.CancellationToken).ConfigureAwait (false);
				} else if (atom.Equals ("MODSEQ", StringComparison.OrdinalIgnoreCase)) {
					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.OpenParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);

					// Note: Some IMAP servers (such as Zoho Mail) will return a MODSEQ of -1 in some cases (not sure why).
					//
					// If we get an invalid value, just ignore it.
					//
					// See https://github.com/jstedfast/MailKit/issues/1686 for details.
					if (ImapEngine.TryParseNumber64 (token, out ulong n64)) {
						if (n64 > HighestModSeq)
							UpdateHighestModSeq (n64);

						modseq = n64;
					}

					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericItemSyntaxErrorFormat, atom, token);
				} else if (atom.Equals ("FLAGS", StringComparison.OrdinalIgnoreCase)) {
					// even though we didn't request this piece of information, the IMAP server
					// may send it if another client has recently modified the message flags.
					keywords = new HashSet<string> (StringComparer.Ordinal);
					flags = await ImapUtils.ParseFlagsListAsync (engine, atom, keywords, ic.CancellationToken).ConfigureAwait (false);
				} else if (atom.Equals ("X-GM-LABELS", StringComparison.OrdinalIgnoreCase)) {
					// even though we didn't request this piece of information, the IMAP server
					// may send it if another client has recently modified the message labels.
					labels = await ImapUtils.ParseLabelsListAsync (engine, ic.CancellationToken).ConfigureAwait (false);
				} else if (atom.Equals ("ANNOTATION", StringComparison.OrdinalIgnoreCase)) {
					// even though we didn't request this piece of information, the IMAP server
					// may send it if another client has recently modified the message annotations.
					annotations = await ImapUtils.ParseAnnotationsAsync (engine, ic.CancellationToken).ConfigureAwait (false);
				} else {
					// Unexpected or unknown token (such as XAOL.SPAM.REASON or XAOL-MSGID). Simply read 1 more token (the argument) and ignore.
					token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

					if (token.Type == ImapTokenType.OpenParen)
						await SkipParenthesizedListAsync (engine, ic.CancellationToken).ConfigureAwait (false);
				}
			} while (true);

			ImapEngine.AssertToken (token, ImapTokenType.CloseParen, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "FETCH", token);

			if (keywords != null)
				OnMessageFlagsChanged (new MessageFlagsChangedEventArgs (index, flags, keywords) { UniqueId = uid, ModSeq = modseq });

			if (labels != null)
				OnMessageLabelsChanged (new MessageLabelsChangedEventArgs (index, labels) { UniqueId = uid, ModSeq = modseq });

			if (annotations != null)
				OnAnnotationsChanged (new AnnotationsChangedEventArgs (index, annotations) { UniqueId = uid, ModSeq = modseq });

			if (modseq.HasValue)
				OnModSeqChanged (new ModSeqChangedEventArgs (index, modseq.Value) { UniqueId = uid });
		}

		Task FetchStreamHandler (ImapEngine engine, ImapCommand ic, int index, bool doAsync)
		{
			if (doAsync)
				return FetchStreamAsync (engine, ic, index);

			FetchStream (engine, ic, index);

			return Task.CompletedTask;
		}

		static string GetBodyPartQuery (string partSpec, bool headersOnly, out string[] tags)
		{
			string query;

			if (headersOnly) {
				tags = new string[1];

				if (partSpec.Length > 0) {
					query = string.Format ("BODY.PEEK[{0}.MIME]", partSpec);
					tags[0] = partSpec + ".MIME";
				} else {
					query = "BODY.PEEK[HEADER]";
					tags[0] = "HEADER";
				}
			} else if (partSpec.Length > 0) {
				tags = new string[] {
					partSpec + ".MIME",
					partSpec
				};

				query = string.Format ("BODY.PEEK[{0}] BODY.PEEK[{1}]", tags[0], tags[1]);
			} else {
				tags = new string[] { string.Empty };
				query = "BODY.PEEK[]";
			}

			return query;
		}

		ImapCommand QueueGetHeadersCommand (UniqueId uid, CancellationToken cancellationToken, ITransferProgress? progress, out FetchStreamContext ctx)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			CheckState (true, false);

			var ic = new ImapCommand (Engine, cancellationToken, this, "UID FETCH %u (BODY.PEEK[HEADER])\r\n", uid.Id);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return ic;
		}

		Stream ProcessGetHeadersResponse (ImapCommand ic, FetchStreamContext ctx, UniqueId uid)
		{
			ProcessFetchResponse (ic);

			if (!ctx.TryGetSection (uid, "HEADER", out var section, true))
				throw new MessageNotFoundException ("The IMAP server did not return the requested message headers.");

			return section.Stream;
		}

		/// <summary>
		/// Get the specified message headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified message headers.
		/// </remarks>
		/// <returns>The message headers.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="uid"/> is invalid.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message headers.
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
		public override HeaderList GetHeaders (UniqueId uid, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetHeadersCommand (uid, cancellationToken, progress, out var ctx);

			try {
				Engine.Run (ic);

				var stream = ProcessGetHeadersResponse (ic, ctx, uid);

				return ParseHeaders (stream, cancellationToken);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously get the specified message headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified message headers.
		/// </remarks>
		/// <returns>The message headers.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="uid"/> is invalid.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message headers.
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
		public override async Task<HeaderList> GetHeadersAsync (UniqueId uid, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetHeadersCommand (uid, cancellationToken, progress, out var ctx);

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				var stream = ProcessGetHeadersResponse (ic, ctx, uid);

				return await ParseHeadersAsync (stream, cancellationToken).ConfigureAwait (false);
			} finally {
				ctx.Dispose ();
			}
		}

		ImapCommand QueueGetHeadersCommand (UniqueId uid, string partSpecifier, CancellationToken cancellationToken, ITransferProgress? progress, out FetchStreamContext ctx, out string[] tags)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			BodyPart.ValidatePartSpecifier (partSpecifier);

			CheckState (true, false);

			var command = string.Format ("UID FETCH {0} ({1})\r\n", uid, GetBodyPartQuery (partSpecifier, true, out tags));
			var ic = new ImapCommand (Engine, cancellationToken, this, command);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return ic;
		}

		Stream ProcessGetHeadersResponse (ImapCommand ic, FetchStreamContext ctx, UniqueId uid, string[] tags)
		{
			ProcessFetchResponse (ic);

			if (!ctx.TryGetSection (uid, tags[0], out var section, true))
				throw new MessageNotFoundException ("The IMAP server did not return the requested body part headers.");

			return section.Stream;
		}

		/// <summary>
		/// Get the specified body part headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part headers.
		/// </remarks>
		/// <returns>The body part headers.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="partSpecifier">The body part specifier.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="partSpecifier"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uid"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para><paramref name="partSpecifier"/> is invalid.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested body part headers.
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
		public virtual HeaderList GetHeaders (UniqueId uid, string partSpecifier, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetHeadersCommand (uid, partSpecifier, cancellationToken, progress, out var ctx, out var tags);

			try {
				Engine.Run (ic);

				var stream = ProcessGetHeadersResponse (ic, ctx, uid, tags);

				return ParseHeaders (stream, cancellationToken);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously get the specified body part headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part headers.
		/// </remarks>
		/// <returns>The body part headers.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="partSpecifier">The body part specifier.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="partSpecifier"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uid"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para><paramref name="partSpecifier"/> is invalid.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested body part headers.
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
		public virtual async Task<HeaderList> GetHeadersAsync (UniqueId uid, string partSpecifier, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetHeadersCommand (uid, partSpecifier, cancellationToken, progress, out var ctx, out var tags);

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				var stream = ProcessGetHeadersResponse (ic, ctx, uid, tags);

				return await ParseHeadersAsync (stream, cancellationToken).ConfigureAwait (false);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Get the specified body part headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part headers.
		/// </remarks>
		/// <returns>The body part headers.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="part">The body part.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="part"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="uid"/> is invalid.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested body part headers.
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
		public override HeaderList GetHeaders (UniqueId uid, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			if (part == null)
				throw new ArgumentNullException (nameof (part));

			return GetHeaders (uid, part.PartSpecifier, cancellationToken, progress);
		}

		/// <summary>
		/// Asynchronously get the specified body part headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part headers.
		/// </remarks>
		/// <returns>The body part headers.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="part">The body part.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="part"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="uid"/> is invalid.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested body part headers.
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
		public override Task<HeaderList> GetHeadersAsync (UniqueId uid, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			if (part == null)
				throw new ArgumentNullException (nameof (part));

			return GetHeadersAsync (uid, part.PartSpecifier, cancellationToken, progress);
		}

		ImapCommand QueueGetHeadersCommand (int index, CancellationToken cancellationToken, ITransferProgress? progress, out FetchStreamContext ctx)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			CheckState (true, false);

			var ic = new ImapCommand (Engine, cancellationToken, this, "FETCH %d (BODY.PEEK[HEADER])\r\n", index + 1);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return ic;
		}

		Stream ProcessGetHeadersResponse (ImapCommand ic, FetchStreamContext ctx, int index)
		{
			ProcessFetchResponse (ic);

			if (!ctx.TryGetSection (index, "HEADER", out var section, true))
				throw new MessageNotFoundException ("The IMAP server did not return the requested message headers.");

			return section.Stream;
		}

		/// <summary>
		/// Get the specified message headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified message headers.
		/// </remarks>
		/// <returns>The message headers.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message headers.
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
		public override HeaderList GetHeaders (int index, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetHeadersCommand (index, cancellationToken, progress, out var ctx);

			try {
				Engine.Run (ic);

				var stream = ProcessGetHeadersResponse (ic, ctx, index);

				return ParseHeaders (stream, cancellationToken);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously get the specified message headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified message headers.
		/// </remarks>
		/// <returns>The message headers.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message headers.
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
		public override async Task<HeaderList> GetHeadersAsync (int index, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetHeadersCommand (index, cancellationToken, progress, out var ctx);

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				var stream = ProcessGetHeadersResponse (ic, ctx, index);

				return await ParseHeadersAsync (stream, cancellationToken).ConfigureAwait (false);
			} finally {
				ctx.Dispose ();
			}
		}

		ImapCommand QueueGetHeadersCommand (int index, string partSpecifier, CancellationToken cancellationToken, ITransferProgress? progress, out FetchStreamContext ctx, out string[] tags)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			BodyPart.ValidatePartSpecifier (partSpecifier);

			CheckState (true, false);

			var command = string.Format ("FETCH {0} ({1})\r\n", index + 1, GetBodyPartQuery (partSpecifier, true, out tags));
			var ic = new ImapCommand (Engine, cancellationToken, this, command);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return ic;
		}

		Stream ProcessGetHeadersResponse (ImapCommand ic, FetchStreamContext ctx, int index, string[] tags)
		{
			ProcessFetchResponse (ic);

			if (!ctx.TryGetSection (index, tags[0], out var section, true))
				throw new MessageNotFoundException ("The IMAP server did not return the requested body part headers.");

			return section.Stream;
		}

		/// <summary>
		/// Get the specified body part headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part headers.
		/// </remarks>
		/// <returns>The body part headers.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="partSpecifier">The body part specifier.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="partSpecifier"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="partSpecifier"/> is invalid.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested body part headers.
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
		public virtual HeaderList GetHeaders (int index, string partSpecifier, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetHeadersCommand (index, partSpecifier, cancellationToken, progress, out var ctx, out var tags);

			try {
				Engine.Run (ic);

				var stream = ProcessGetHeadersResponse (ic, ctx, index, tags);

				return ParseHeaders (stream, cancellationToken);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously get the specified body part headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part headers.
		/// </remarks>
		/// <returns>The body part headers.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="partSpecifier">The body part specifier.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="partSpecifier"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="partSpecifier"/> is invalid.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested body part headers.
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
		public virtual async Task<HeaderList> GetHeadersAsync (int index, string partSpecifier, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetHeadersCommand (index, partSpecifier, cancellationToken, progress, out var ctx, out var tags);

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				var stream = ProcessGetHeadersResponse (ic, ctx, index, tags);

				return await ParseHeadersAsync (stream, cancellationToken).ConfigureAwait (false);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Get the specified body part headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part headers.
		/// </remarks>
		/// <returns>The body part headers.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="part">The body part.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="part"/> is <see langword="null" />.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested body part headers.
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
		public override HeaderList GetHeaders (int index, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			if (part == null)
				throw new ArgumentNullException (nameof (part));

			return GetHeaders (index, part.PartSpecifier, cancellationToken, progress);
		}

		/// <summary>
		/// Asynchronously get the specified body part headers.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part headers.
		/// </remarks>
		/// <returns>The body part headers.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="part">The body part.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="part"/> is <see langword="null" />.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested body part headers.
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
		public override Task<HeaderList> GetHeadersAsync (int index, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			if (part == null)
				throw new ArgumentNullException (nameof (part));

			return GetHeadersAsync (index, part.PartSpecifier, cancellationToken, progress);
		}

		ImapCommand QueueGetMessageCommand (UniqueId uid, CancellationToken cancellationToken, ITransferProgress? progress, out FetchStreamContext ctx)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			CheckState (true, false);

			var ic = new ImapCommand (Engine, cancellationToken, this, "UID FETCH %u (BODY.PEEK[])\r\n", uid.Id);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return ic;
		}

		Stream ProcessGetMessageResponse (ImapCommand ic, FetchStreamContext ctx, UniqueId uid)
		{
			ProcessFetchResponse (ic);

			if (!ctx.TryGetSection (uid, string.Empty, out var section, true))
				throw new MessageNotFoundException ("The IMAP server did not return the requested message.");

			return section.Stream;
		}

		/// <summary>
		/// Get the specified message.
		/// </summary>
		/// <remarks>
		/// Gets the specified message.
		/// </remarks>
		/// <returns>The message.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="uid"/> is invalid.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message.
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
		public override MimeMessage GetMessage (UniqueId uid, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetMessageCommand (uid, cancellationToken, progress, out var ctx);

			try {
				Engine.Run (ic);

				var stream = ProcessGetMessageResponse (ic, ctx, uid);

				return ParseMessage (stream, cancellationToken);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously get the specified message.
		/// </summary>
		/// <remarks>
		/// Gets the specified message.
		/// </remarks>
		/// <returns>The message.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="uid"/> is invalid.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message.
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
		public override async Task<MimeMessage> GetMessageAsync (UniqueId uid, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetMessageCommand (uid, cancellationToken, progress, out var ctx);

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				var stream = ProcessGetMessageResponse (ic, ctx, uid);

				return await ParseMessageAsync (stream, cancellationToken).ConfigureAwait (false);
			} finally {
				ctx.Dispose ();
			}
		}

		ImapCommand QueueGetMessageCommand (int index, CancellationToken cancellationToken, ITransferProgress? progress, out FetchStreamContext ctx)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			CheckState (true, false);

			var ic = new ImapCommand (Engine, cancellationToken, this, "FETCH %d (BODY.PEEK[])\r\n", index + 1);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return ic;
		}

		Stream ProcessGetMessageResponse (ImapCommand ic, FetchStreamContext ctx, int index)
		{
			ProcessFetchResponse (ic);

			if (!ctx.TryGetSection (index, string.Empty, out var section, true))
				throw new MessageNotFoundException ("The IMAP server did not return the requested message.");

			return section.Stream;
		}

		/// <summary>
		/// Get the specified message.
		/// </summary>
		/// <remarks>
		/// Gets the specified message.
		/// </remarks>
		/// <returns>The message.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message.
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
		public override MimeMessage GetMessage (int index, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetMessageCommand (index, cancellationToken, progress, out var ctx);

			try {
				Engine.Run (ic);

				var stream = ProcessGetMessageResponse (ic, ctx, index);

				return ParseMessage (stream, cancellationToken);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously get the specified message.
		/// </summary>
		/// <remarks>
		/// Gets the specified message.
		/// </remarks>
		/// <returns>The message.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message.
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
		public override async Task<MimeMessage> GetMessageAsync (int index, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetMessageCommand (index, cancellationToken, progress, out var ctx);

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				var stream = ProcessGetMessageResponse (ic, ctx, index);

				return await ParseMessageAsync (stream, cancellationToken).ConfigureAwait (false);
			} finally {
				ctx.Dispose ();
			}
		}

		ImapCommand QueueGetBodyPartCommand (UniqueId uid, string partSpecifier, CancellationToken cancellationToken, ITransferProgress? progress, out FetchStreamContext ctx, out string[] tags)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			BodyPart.ValidatePartSpecifier (partSpecifier);

			CheckState (true, false);

			var command = string.Format ("UID FETCH {0} ({1})\r\n", uid, GetBodyPartQuery (partSpecifier, false, out tags));
			var ic = new ImapCommand (Engine, cancellationToken, this, command);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return ic;
		}

		void ProcessGetBodyPartResponse (ImapCommand ic, FetchStreamContext ctx, UniqueId uid, string[] tags, out ChainedStream chained, out MimeContentStorage storage)
		{
			ProcessFetchResponse (ic);

			chained = new ChainedStream ();
			storage = MimeContentStorage.Source;

			try {
				foreach (var tag in tags) {
					if (!ctx.TryGetSection (uid, tag, out var section, true))
						throw new MessageNotFoundException ("The IMAP server did not return the requested body part.");

					if (GetContentStorage (section.Stream) == MimeContentStorage.Memory)
						storage = MimeContentStorage.Memory;

					chained.Add (section.Stream);
				}
			} catch {
				chained.Dispose ();
				throw;
			}
		}

		void RemoveMessageHeaders (MimeEntity entity)
		{
			for (int i = entity.Headers.Count; i > 0; i--) {
				var header = entity.Headers[i - 1];

				if (!header.Field.StartsWith ("Content-", StringComparison.OrdinalIgnoreCase))
					entity.Headers.RemoveAt (i - 1);
			}
		}

		/// <summary>
		/// Get the specified body part.
		/// </summary>
		/// <remarks>
		/// <para>Gets the specified body part.</para>
		/// <note type="note">For more information about how to construct the <paramref name="partSpecifier"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartsByUniqueIdAndSpecifier"/>
		/// </example>
		/// <returns>The body part.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="partSpecifier">The body part specifier.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="partSpecifier"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uid"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para><paramref name="partSpecifier"/> is invalid.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message body.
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
		public virtual MimeEntity GetBodyPart (UniqueId uid, string partSpecifier, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetBodyPartCommand (uid, partSpecifier, cancellationToken, progress, out var ctx, out var tags);
			ChainedStream chained;
			MimeContentStorage storage;

			try {
				Engine.Run (ic);

				ProcessGetBodyPartResponse (ic, ctx, uid, tags, out chained, out storage);
			} finally {
				ctx.Dispose ();
			}

			var entity = ParseEntity (chained, storage, cancellationToken);

			if (partSpecifier.Length == 0)
				RemoveMessageHeaders (entity);

			return entity;
		}

		/// <summary>
		/// Asynchronously get the specified body part.
		/// </summary>
		/// <remarks>
		/// <para>Gets the specified body part.</para>
		/// <note type="note">For more information about how to construct the <paramref name="partSpecifier"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartsByUniqueIdAndSpecifier"/>
		/// </example>
		/// <returns>The body part.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="partSpecifier">The body part specifier.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="partSpecifier"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uid"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para><paramref name="partSpecifier"/> is invalid.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message body.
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
		public virtual async Task<MimeEntity> GetBodyPartAsync (UniqueId uid, string partSpecifier, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetBodyPartCommand (uid, partSpecifier, cancellationToken, progress, out var ctx, out var tags);
			ChainedStream chained;
			MimeContentStorage storage;

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				ProcessGetBodyPartResponse (ic, ctx, uid, tags, out chained, out storage);
			} finally {
				ctx.Dispose ();
			}

			var entity = await ParseEntityAsync (chained, storage, cancellationToken).ConfigureAwait (false);

			if (partSpecifier.Length == 0)
				RemoveMessageHeaders (entity);

			return entity;
		}

		/// <summary>
		/// Get the specified body part.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part.
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartsByUniqueId"/>
		/// </example>
		/// <returns>The body part.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="part">The body part.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="part"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="uid"/> is invalid.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message body.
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
		public override MimeEntity GetBodyPart (UniqueId uid, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			if (part == null)
				throw new ArgumentNullException (nameof (part));

			return GetBodyPart (uid, part.PartSpecifier, cancellationToken, progress);
		}

		/// <summary>
		/// Asynchronously get the specified body part.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part.
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartsByUniqueId"/>
		/// </example>
		/// <returns>The body part.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="part">The body part.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="part"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="uid"/> is invalid.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message body.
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
		public override Task<MimeEntity> GetBodyPartAsync (UniqueId uid, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			if (part == null)
				throw new ArgumentNullException (nameof (part));

			return GetBodyPartAsync (uid, part.PartSpecifier, cancellationToken, progress);
		}

		ImapCommand QueueGetBodyPartCommand (int index, string partSpecifier, CancellationToken cancellationToken, ITransferProgress? progress, out FetchStreamContext ctx, out string[] tags)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			BodyPart.ValidatePartSpecifier (partSpecifier);

			CheckState (true, false);

			var seqid = (index + 1).ToString (CultureInfo.InvariantCulture);
			var command = string.Format ("FETCH {0} ({1})\r\n", seqid, GetBodyPartQuery (partSpecifier, false, out tags));
			var ic = new ImapCommand (Engine, cancellationToken, this, command);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return ic;
		}

		void ProcessGetBodyPartResponse (ImapCommand ic, FetchStreamContext ctx, int index, string[] tags, out ChainedStream chained, out MimeContentStorage storage)
		{
			ProcessFetchResponse (ic);

			chained = new ChainedStream ();
			storage = MimeContentStorage.Source;

			try {
				foreach (var tag in tags) {
					if (!ctx.TryGetSection (index, tag, out var section, true))
						throw new MessageNotFoundException ("The IMAP server did not return the requested body part.");

					if (GetContentStorage (section.Stream) == MimeContentStorage.Memory)
						storage = MimeContentStorage.Memory;

					chained.Add (section.Stream);
				}
			} catch {
				chained.Dispose ();
				throw;
			}
		}

		/// <summary>
		/// Get the specified body part.
		/// </summary>
		/// <remarks>
		/// <para>Gets the specified body part.</para>
		/// <note type="note">For more information about how to construct the <paramref name="partSpecifier"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <returns>The body part.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="partSpecifier">The body part specifier.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="partSpecifier"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="partSpecifier"/> is invalid.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message.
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
		public virtual MimeEntity GetBodyPart (int index, string partSpecifier, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetBodyPartCommand (index, partSpecifier, cancellationToken, progress, out var ctx, out var tags);
			ChainedStream chained;
			MimeContentStorage storage;

			try {
				Engine.Run (ic);

				ProcessGetBodyPartResponse (ic, ctx, index, tags, out chained, out storage);
			} finally {
				ctx.Dispose ();
			}

			var entity = ParseEntity (chained, storage, cancellationToken);

			if (partSpecifier.Length == 0)
				RemoveMessageHeaders (entity);

			return entity;
		}

		/// <summary>
		/// Asynchronously get the specified body part.
		/// </summary>
		/// <remarks>
		/// <para>Gets the specified body part.</para>
		/// <note type="note">For more information about how to construct the <paramref name="partSpecifier"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <returns>The body part.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="partSpecifier">The body part specifier.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="partSpecifier"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="partSpecifier"/> is invalid.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message.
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
		public virtual async Task<MimeEntity> GetBodyPartAsync (int index, string partSpecifier, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetBodyPartCommand (index, partSpecifier, cancellationToken, progress, out var ctx, out var tags);
			ChainedStream chained;
			MimeContentStorage storage;

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				ProcessGetBodyPartResponse (ic, ctx, index, tags, out chained, out storage);
			} finally {
				ctx.Dispose ();
			}

			var entity = await ParseEntityAsync (chained, storage, cancellationToken).ConfigureAwait (false);

			if (partSpecifier.Length == 0)
				RemoveMessageHeaders (entity);

			return entity;
		}

		/// <summary>
		/// Get the specified body part.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part.
		/// </remarks>
		/// <returns>The body part.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="part">The body part.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="part"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message.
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
		public override MimeEntity GetBodyPart (int index, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			if (part == null)
				throw new ArgumentNullException (nameof (part));

			return GetBodyPart (index, part.PartSpecifier, cancellationToken, progress);
		}

		/// <summary>
		/// Asynchronously get the specified body part.
		/// </summary>
		/// <remarks>
		/// Gets the specified body part.
		/// </remarks>
		/// <returns>The body part.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="part">The body part.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="part"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message.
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
		public override Task<MimeEntity> GetBodyPartAsync (int index, BodyPart part, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			if (part == null)
				throw new ArgumentNullException (nameof (part));

			return GetBodyPartAsync (index, part.PartSpecifier, cancellationToken, progress);
		}

		bool TryQueueGetStreamCommand (UniqueId uid, long offset, long count, CancellationToken cancellationToken, ITransferProgress? progress, [NotNullWhen (true)] out ImapCommand? ic, [NotNullWhen (true)] out FetchStreamContext? ctx)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			if (offset < 0)
				throw new ArgumentOutOfRangeException (nameof (offset));

			if (count < 0)
				throw new ArgumentOutOfRangeException (nameof (count));

			CheckState (true, false);

			if (count == 0) {
				ctx = null;
				ic = null;
				return false;
			}

			ic = new ImapCommand (Engine, cancellationToken, this, "UID FETCH %u (BODY.PEEK[]<%d.%d>)\r\n", uid.Id, offset, count);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return true;
		}

		Stream ProcessGetStreamResponse (ImapCommand ic, FetchStreamContext ctx, UniqueId uid)
		{
			ProcessFetchResponse (ic);

			if (!ctx.TryGetSection (uid, string.Empty, out var section, true))
				throw new MessageNotFoundException ("The IMAP server did not return the requested stream.");

			return section.Stream;
		}

		/// <summary>
		/// Get a substream of the specified message.
		/// </summary>
		/// <remarks>
		/// Fetches a substream of the message. If the starting offset is beyond
		/// the end of the message, an empty stream is returned. If the number of
		/// bytes desired extends beyond the end of the message, the stream will
		/// end where the message ends.
		/// </remarks>
		/// <returns>The stream.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="offset">The starting offset of the first desired byte.</param>
		/// <param name="count">The number of bytes desired.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="uid"/> is invalid.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="offset"/> is negative.</para>
		/// <para>-or-</para>
		/// <para><paramref name="count"/> is negative.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override Stream GetStream (UniqueId uid, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!TryQueueGetStreamCommand (uid, offset, count, cancellationToken, progress, out var ic, out var ctx))
				return new MemoryStream ();

			try {
				Engine.Run (ic);

				return ProcessGetStreamResponse (ic, ctx, uid);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously gets a substream of the specified message.
		/// </summary>
		/// <remarks>
		/// Fetches a substream of the message. If the starting offset is beyond
		/// the end of the message, an empty stream is returned. If the number of
		/// bytes desired extends beyond the end of the message,  the stream will
		/// end where the message ends.
		/// </remarks>
		/// <returns>The stream.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="offset">The starting offset of the first desired byte.</param>
		/// <param name="count">The number of bytes desired.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="uid"/> is invalid.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="offset"/> is negative.</para>
		/// <para>-or-</para>
		/// <para><paramref name="count"/> is negative.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override async Task<Stream> GetStreamAsync (UniqueId uid, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!TryQueueGetStreamCommand (uid, offset, count, cancellationToken, progress, out var ic, out var ctx))
				return new MemoryStream ();

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				return ProcessGetStreamResponse (ic, ctx, uid);
			} finally {
				ctx.Dispose ();
			}
		}

		bool TryQueueGetStreamCommand (int index, long offset, long count, CancellationToken cancellationToken, ITransferProgress? progress, [NotNullWhen (true)] out ImapCommand? ic, [NotNullWhen (true)] out FetchStreamContext? ctx)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			if (offset < 0)
				throw new ArgumentOutOfRangeException (nameof (offset));

			if (count < 0)
				throw new ArgumentOutOfRangeException (nameof (count));

			CheckState (true, false);

			if (count == 0) {
				ctx = null;
				ic = null;
				return false;
			}

			ic = new ImapCommand (Engine, cancellationToken, this, "FETCH %d (BODY.PEEK[]<%d.%d>)\r\n", index + 1, offset, count);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return true;
		}

		Stream ProcessGetStreamResponse (ImapCommand ic, FetchStreamContext ctx, int index)
		{
			ProcessFetchResponse (ic);

			if (!ctx.TryGetSection (index, string.Empty, out var section, true))
				throw new MessageNotFoundException ("The IMAP server did not return the requested stream.");

			return section.Stream;
		}

		/// <summary>
		/// Get a substream of the specified message.
		/// </summary>
		/// <remarks>
		/// Fetches a substream of the message. If the starting offset is beyond
		/// the end of the message, an empty stream is returned. If the number of
		/// bytes desired extends beyond the end of the message, a truncated stream
		/// will be returned.
		/// </remarks>
		/// <returns>The stream.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="offset">The starting offset of the first desired byte.</param>
		/// <param name="count">The number of bytes desired.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="index"/> is out of range.</para>
		/// <para>-or-</para>
		/// <para><paramref name="offset"/> is negative.</para>
		/// <para>-or-</para>
		/// <para><paramref name="count"/> is negative.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override Stream GetStream (int index, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!TryQueueGetStreamCommand (index, offset, count, cancellationToken, progress, out var ic, out var ctx))
				return new MemoryStream ();

			try {
				Engine.Run (ic);

				return ProcessGetStreamResponse (ic, ctx, index);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously gets a substream of the specified message.
		/// </summary>
		/// <remarks>
		/// Fetches a substream of the message. If the starting offset is beyond
		/// the end of the message, an empty stream is returned. If the number of
		/// bytes desired extends beyond the end of the message, a truncated stream
		/// will be returned.
		/// </remarks>
		/// <returns>The stream.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="offset">The starting offset of the first desired byte.</param>
		/// <param name="count">The number of bytes desired.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="index"/> is out of range.</para>
		/// <para>-or-</para>
		/// <para><paramref name="offset"/> is negative.</para>
		/// <para>-or-</para>
		/// <para><paramref name="count"/> is negative.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override async Task<Stream> GetStreamAsync (int index, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!TryQueueGetStreamCommand (index, offset, count, cancellationToken, progress, out var ic, out var ctx))
				return new MemoryStream ();

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				return ProcessGetStreamResponse (ic, ctx, index);
			} finally {
				ctx.Dispose ();
			}
		}

		static void ValidateSection (string section)
		{
			if (section == null)
				throw new ArgumentNullException (nameof (section));

			// Brackets in quoted HEADER.FIELDS names are data, not section delimiters.
			bool quoted = false, escaped = false;

			foreach (char c in section) {
				if (c < ' ' || c > '~' || (!quoted && (c == '[' || c == ']')))
					throw new ArgumentException ("Invalid character in section.", nameof (section));

				if (escaped)
					escaped = false;
				else if (c == '"')
					quoted = !quoted;
				else if (quoted && c == '\\')
					escaped = true;
			}

			if (quoted)
				throw new ArgumentException ("Unterminated quoted string in section.", nameof (section));
		}

		ImapCommand QueueGetStreamCommand (UniqueId uid, string section, CancellationToken cancellationToken, ITransferProgress? progress, out FetchStreamContext ctx)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			ValidateSection (section);
			CheckState (true, false);

			var ic = new ImapCommand (Engine, cancellationToken, this, "UID FETCH %u (BODY.PEEK[%s])\r\n", uid.Id, section);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return ic;
		}

		Stream ProcessGetStreamResponse (ImapCommand ic, FetchStreamContext ctx, UniqueId uid, string section)
		{
			ProcessFetchResponse (ic);

			if (!ctx.TryGetSection (uid, MimeUtils.Unquote (section), out var s, true))
				throw new MessageNotFoundException ("The IMAP server did not return the requested stream.");

			return s.Stream;
		}

		/// <summary>
		/// Get a substream of the specified body part.
		/// </summary>
		/// <remarks>
		/// <para>Gets a substream of the specified message.</para>
		/// <note type="note">For more information about how to construct the <paramref name="section"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartStreamsByUniqueIdAndSpecifier"/>
		/// </example>
		/// <returns>The stream.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="section">The desired section of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uid"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para><paramref name="section"/> is invalid.</para>
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="section"/> is <see langword="null" />.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override Stream GetStream (UniqueId uid, string section, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetStreamCommand (uid, section, cancellationToken, progress, out var ctx);

			try {
				Engine.Run (ic);

				return ProcessGetStreamResponse (ic, ctx, uid, section);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously gets a substream of the specified body part.
		/// </summary>
		/// <remarks>
		/// <para>Gets a substream of the specified message.</para>
		/// <note type="note">For more information about how to construct the <paramref name="section"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartStreamsByUniqueIdAndSpecifier"/>
		/// </example>
		/// <returns>The stream.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="section">The desired section of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uid"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para><paramref name="section"/> is invalid.</para>
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="section"/> is <see langword="null" />.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override async Task<Stream> GetStreamAsync (UniqueId uid, string section, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetStreamCommand (uid, section, cancellationToken, progress, out var ctx);

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				return ProcessGetStreamResponse (ic, ctx, uid, section);
			} finally {
				ctx.Dispose ();
			}
		}

		bool TryQueueGetStreamCommand (UniqueId uid, string section, long offset, long count, CancellationToken cancellationToken, ITransferProgress? progress, [NotNullWhen (true)] out ImapCommand? ic, [NotNullWhen (true)] out FetchStreamContext? ctx)
		{
			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			ValidateSection (section);

			if (offset < 0)
				throw new ArgumentOutOfRangeException (nameof (offset));

			if (count < 0)
				throw new ArgumentOutOfRangeException (nameof (count));

			CheckState (true, false);

			if (count == 0) {
				ctx = null;
				ic = null;
				return false;
			}

			ic = new ImapCommand (Engine, cancellationToken, this, "UID FETCH %u (BODY.PEEK[%s]<%d.%d>)\r\n", uid.Id, section, offset, count);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return true;
		}

		/// <summary>
		/// Get a substream of the specified message.
		/// </summary>
		/// <remarks>
		/// <para>Gets a substream of the specified message. If the starting offset is beyond
		/// the end of the specified section of the message, an empty stream is returned. If
		/// the number of bytes desired extends beyond the end of the section, a truncated
		/// stream will be returned.</para>
		/// <note type="note">For more information about how to construct the <paramref name="section"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <returns>The stream.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="section">The desired section of the message.</param>
		/// <param name="offset">The starting offset of the first desired byte.</param>
		/// <param name="count">The number of bytes desired.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uid"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para><paramref name="section"/> is invalid.</para>
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="section"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="offset"/> is negative.</para>
		/// <para>-or-</para>
		/// <para><paramref name="count"/> is negative.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override Stream GetStream (UniqueId uid, string section, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!TryQueueGetStreamCommand (uid, section, offset, count, cancellationToken, progress, out var ic, out var ctx))
				return new MemoryStream ();

			try {
				Engine.Run (ic);

				return ProcessGetStreamResponse (ic, ctx, uid, section);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously gets a substream of the specified message.
		/// </summary>
		/// <remarks>
		/// <para>Gets a substream of the specified message. If the starting offset is beyond
		/// the end of the specified section of the message, an empty stream is returned. If
		/// the number of bytes desired extends beyond the end of the section, a truncated
		/// stream will be returned.</para>
		/// <note type="note">For more information about how to construct the <paramref name="section"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <returns>The stream.</returns>
		/// <param name="uid">The UID of the message.</param>
		/// <param name="section">The desired section of the message.</param>
		/// <param name="offset">The starting offset of the first desired byte.</param>
		/// <param name="count">The number of bytes desired.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uid"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para><paramref name="section"/> is invalid.</para>
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="section"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="offset"/> is negative.</para>
		/// <para>-or-</para>
		/// <para><paramref name="count"/> is negative.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override async Task<Stream> GetStreamAsync (UniqueId uid, string section, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!TryQueueGetStreamCommand (uid, section, offset, count, cancellationToken, progress, out var ic, out var ctx))
				return new MemoryStream ();

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				return ProcessGetStreamResponse (ic, ctx, uid, section);
			} finally {
				ctx.Dispose ();
			}
		}

		ImapCommand QueueGetStreamCommand (int index, string section, CancellationToken cancellationToken, ITransferProgress? progress, out FetchStreamContext ctx)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			ValidateSection (section);
			CheckState (true, false);

			var ic = new ImapCommand (Engine, cancellationToken, this, "FETCH %d (BODY.PEEK[%s])\r\n", index + 1, section);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return ic;
		}

		Stream ProcessGetStreamResponse (ImapCommand ic, FetchStreamContext ctx, int index, string section)
		{
			ProcessFetchResponse (ic);

			if (!ctx.TryGetSection (index, MimeUtils.Unquote (section), out var sect, true))
				throw new MessageNotFoundException ("The IMAP server did not return the requested stream.");

			return sect.Stream;
		}

		/// <summary>
		/// Get a substream of the specified message.
		/// </summary>
		/// <remarks>
		/// <para>Gets a substream of the specified message.</para>
		/// <note type="note">For more information about how to construct the <paramref name="section"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <returns>The stream.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="section">The desired section of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="section"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="section"/> is invalid.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override Stream GetStream (int index, string section, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetStreamCommand (index, section, cancellationToken, progress, out var ctx);

			try {
				Engine.Run (ic);

				return ProcessGetStreamResponse (ic, ctx, index, section);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously gets a substream of the specified message.
		/// </summary>
		/// <remarks>
		/// <para>Gets a substream of the specified message.</para>
		/// <note type="note">For more information about how to construct the <paramref name="section"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <returns>The stream.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="section">The desired section of the message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="section"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="section"/> is invalid.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override async Task<Stream> GetStreamAsync (int index, string section, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			var ic = QueueGetStreamCommand (index, section, cancellationToken, progress, out var ctx);

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				return ProcessGetStreamResponse (ic, ctx, index, section);
			} finally {
				ctx.Dispose ();
			}
		}

		bool TryQueueGetStreamCommand (int index, string section, long offset, long count, CancellationToken cancellationToken, ITransferProgress? progress, [NotNullWhen (true)] out ImapCommand? ic, [NotNullWhen (true)] out FetchStreamContext? ctx)
		{
			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			ValidateSection (section);

			if (offset < 0)
				throw new ArgumentOutOfRangeException (nameof (offset));

			if (count < 0)
				throw new ArgumentOutOfRangeException (nameof (count));

			CheckState (true, false);

			if (count == 0) {
				ctx = null;
				ic = null;
				return false;
			}

			ic = new ImapCommand (Engine, cancellationToken, this, "FETCH %d (BODY.PEEK[%s]<%d.%d>)\r\n", index + 1, section, offset, count);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx = new FetchStreamContext (progress);

			Engine.QueueCommand (ic);

			return true;
		}

		/// <summary>
		/// Get a substream of the specified message.
		/// </summary>
		/// <remarks>
		/// <para>Gets a substream of the specified message. If the starting offset is beyond
		/// the end of the specified section of the message, an empty stream is returned. If
		/// the number of bytes desired extends beyond the end of the section, a truncated
		/// stream will be returned.</para>
		/// <note type="note">For more information about how to construct the <paramref name="section"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <returns>The stream.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="section">The desired section of the message.</param>
		/// <param name="offset">The starting offset of the first desired byte.</param>
		/// <param name="count">The number of bytes desired.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="section"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="section"/> is invalid.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="index"/> is out of range.</para>
		/// <para>-or-</para>
		/// <para><paramref name="offset"/> is negative.</para>
		/// <para>-or-</para>
		/// <para><paramref name="count"/> is negative.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override Stream GetStream (int index, string section, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!TryQueueGetStreamCommand (index, section, offset, count, cancellationToken, progress, out var ic, out var ctx))
				return new MemoryStream ();

			try {
				Engine.Run (ic);

				return ProcessGetStreamResponse (ic, ctx, index, section);
			} finally {
				ctx.Dispose ();
			}
		}

		/// <summary>
		/// Asynchronously gets a substream of the specified message.
		/// </summary>
		/// <remarks>
		/// <para>Gets a substream of the specified message. If the starting offset is beyond
		/// the end of the specified section of the message, an empty stream is returned. If
		/// the number of bytes desired extends beyond the end of the section, a truncated
		/// stream will be returned.</para>
		/// <note type="note">For more information about how to construct the <paramref name="section"/>,
		/// see <a href="https://www.rfc-editor.org/rfc/rfc3501.html#section-6.4.5">RFC3501, Section 6.4.5</a>.</note>
		/// </remarks>
		/// <returns>The stream.</returns>
		/// <param name="index">The index of the message.</param>
		/// <param name="section">The desired section of the message.</param>
		/// <param name="offset">The starting offset of the first desired byte.</param>
		/// <param name="count">The number of bytes desired.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="section"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="section"/> is invalid.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="index"/> is out of range.</para>
		/// <para>-or-</para>
		/// <para><paramref name="offset"/> is negative.</para>
		/// <para>-or-</para>
		/// <para><paramref name="count"/> is negative.</para>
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
		/// <exception cref="MessageNotFoundException">
		/// The IMAP server did not return the requested message stream.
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
		public override async Task<Stream> GetStreamAsync (int index, string section, long offset, long count, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			if (!TryQueueGetStreamCommand (index, section, offset, count, cancellationToken, progress, out var ic, out var ctx))
				return new MemoryStream ();

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				return ProcessGetStreamResponse (ic, ctx, index, section);
			} finally {
				ctx.Dispose ();
			}
		}

		class FetchStreamCallbackContext : FetchStreamContextBase
		{
			readonly ImapFolder folder;
			readonly object callback;

			public FetchStreamCallbackContext (ImapFolder folder, object callback, ITransferProgress? progress) : base (progress)
			{
				this.folder = folder;
				this.callback = callback;
			}

			void InvokeCallback (ImapFolder folder, int index, UniqueId uid, Stream stream, CancellationToken cancellationToken)
			{
				((ImapFetchStreamCallback) callback) (folder, index, uid, stream);
			}

			Task InvokeCallbackAsync (ImapFolder folder, int index, UniqueId uid, Stream stream, CancellationToken cancellationToken)
			{
				return ((ImapFetchStreamAsyncCallback) callback) (folder, index, uid, stream, cancellationToken);
			}

			public override void Add (Section section, CancellationToken cancellationToken)
			{
				if (section.UniqueId.HasValue) {
					InvokeCallback (folder, section.Index, section.UniqueId.Value, section.Stream, cancellationToken);
					section.Stream.Dispose ();
				} else {
					Sections.Add (section);
				}
			}

			public override async Task AddAsync (Section section, CancellationToken cancellationToken)
			{
				if (section.UniqueId.HasValue) {
					await InvokeCallbackAsync (folder, section.Index, section.UniqueId.Value, section.Stream, cancellationToken).ConfigureAwait (false);
					section.Stream.Dispose ();
				} else {
					Sections.Add (section);
				}
			}

			public override void SetUniqueId (int index, UniqueId uid, CancellationToken cancellationToken)
			{
				for (int i = 0; i < Sections.Count; i++) {
					if (Sections[i].Index == index) {
						InvokeCallback (folder, index, uid, Sections[i].Stream, cancellationToken);
						Sections[i].Stream.Dispose ();
						Sections.RemoveAt (i);
						break;
					}
				}
			}

			public override async Task SetUniqueIdAsync (int index, UniqueId uid, CancellationToken cancellationToken)
			{
				for (int i = 0; i < Sections.Count; i++) {
					if (Sections[i].Index == index) {
						await InvokeCallbackAsync (folder, index, uid, Sections[i].Stream, cancellationToken).ConfigureAwait (false);
						Sections[i].Stream.Dispose ();
						Sections.RemoveAt (i);
						break;
					}
				}
			}
		}

		void ValidateArguments (IList<UniqueId> uids, object callback)
		{
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			if (callback == null)
				throw new ArgumentNullException (nameof (callback));

			CheckState (true, false);
		}

		IEnumerable<ImapCommand> QueueGetStreamsCommands (FetchStreamCallbackContext ctx, IList<UniqueId> uids, object callback, CancellationToken cancellationToken)
		{
			foreach (var ic in Engine.CreateCommands (cancellationToken, this, "UID FETCH %s (BODY.PEEK[])\r\n", uids)) {
				ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
				ic.UserData = ctx;

				Engine.QueueCommand (ic);

				yield return ic;
			}
		}

		/// <summary>
		/// Get the streams for the specified messages.
		/// </summary>
		/// <remarks>
		/// <para>Gets the streams for the specified messages.</para>
		/// </remarks>
		/// <param name="uids">The uids of the messages.</param>
		/// <param name="callback">A callback method that gets called for each stream as it is received.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="callback"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// One or more of the <paramref name="uids"/> is invalid.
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
		public virtual void GetStreams (IList<UniqueId> uids, ImapFetchStreamCallback callback, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			ValidateArguments (uids, callback);

			if (uids.Count == 0)
				return;

			using (var ctx = new FetchStreamCallbackContext (this, callback, progress)) {
				foreach (var ic in QueueGetStreamsCommands (ctx, uids, callback, cancellationToken)) {
					Engine.Run (ic);

					ProcessFetchResponse (ic);
				}
			}
		}

		/// <summary>
		/// Asynchronously get the streams for the specified messages.
		/// </summary>
		/// <remarks>
		/// <para>Asynchronously gets the streams for the specified messages.</para>
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="uids">The uids of the messages.</param>
		/// <param name="callback">A callback method that gets called for each stream as it is received.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="callback"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// One or more of the <paramref name="uids"/> is invalid.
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
		public virtual async Task GetStreamsAsync (IList<UniqueId> uids, ImapFetchStreamAsyncCallback callback, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			ValidateArguments (uids, callback);

			if (uids.Count == 0)
				return;

			using (var ctx = new FetchStreamCallbackContext (this, callback, progress)) {
				foreach (var ic in QueueGetStreamsCommands (ctx, uids, callback, cancellationToken)) {
					await Engine.RunAsync (ic).ConfigureAwait (false);

					ProcessFetchResponse (ic);
				}
			}
		}

		void ValidateArguments (IList<int> indexes, object callback)
		{
			if (indexes == null)
				throw new ArgumentNullException (nameof (indexes));

			if (callback == null)
				throw new ArgumentNullException (nameof (callback));

			CheckState (true, false);
			CheckAllowIndexes ();
		}

		ImapCommand QueueGetStreamsCommand (FetchStreamCallbackContext ctx, IList<int> indexes, CancellationToken cancellationToken)
		{
			var command = new StringBuilder ("FETCH ");
			ImapUtils.FormatIndexSet (Engine, command, indexes);
			command.Append (" (UID BODY.PEEK[])\r\n");

			var ic = new ImapCommand (Engine, cancellationToken, this, command.ToString ());
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx;

			Engine.QueueCommand (ic);

			return ic;
		}

		/// <summary>
		/// Get the streams for the specified messages.
		/// </summary>
		/// <remarks>
		/// <para>Gets the streams for the specified messages.</para>
		/// </remarks>
		/// <param name="indexes">The indexes of the messages.</param>
		/// <param name="callback">A callback method that gets called for each stream as it is received.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="indexes"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="callback"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// One or more of the <paramref name="indexes"/> is invalid.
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
		public virtual void GetStreams (IList<int> indexes, ImapFetchStreamCallback callback, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			ValidateArguments (indexes, callback);

			if (indexes.Count == 0)
				return;

			using (var ctx = new FetchStreamCallbackContext (this, callback, progress)) {
				var ic = QueueGetStreamsCommand (ctx, indexes, cancellationToken);

				Engine.Run (ic);

				ProcessFetchResponse (ic);
			}
		}

		/// <summary>
		/// Asynchronously get the streams for the specified messages.
		/// </summary>
		/// <remarks>
		/// <para>Asynchronously gets the streams for the specified messages.</para>
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="indexes">The indexes of the messages.</param>
		/// <param name="callback">A callback method that gets called for each stream as it is received.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="indexes"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="callback"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// One or more of the <paramref name="indexes"/> is invalid.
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
		public virtual async Task GetStreamsAsync (IList<int> indexes, ImapFetchStreamAsyncCallback callback, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			ValidateArguments (indexes, callback);

			if (indexes.Count == 0)
				return;

			using (var ctx = new FetchStreamCallbackContext (this, callback, progress)) {
				var ic = QueueGetStreamsCommand (ctx, indexes, cancellationToken);

				await Engine.RunAsync (ic).ConfigureAwait (false);

				ProcessFetchResponse (ic);
			}
		}

		void ValidateArguments (int min, int max, object callback)
		{
			if (min < 0)
				throw new ArgumentOutOfRangeException (nameof (min));

			if (max != -1 && max < min)
				throw new ArgumentOutOfRangeException (nameof (max));

			if (callback == null)
				throw new ArgumentNullException (nameof (callback));

			CheckState (true, false);
			CheckAllowIndexes ();
		}

		ImapCommand QueueGetStreamsCommand (FetchStreamCallbackContext ctx, int min, int max, CancellationToken cancellationToken)
		{
			var command = string.Format ("FETCH {0} (UID BODY.PEEK[])\r\n", GetFetchRange (min, max));
			var ic = new ImapCommand (Engine, cancellationToken, this, command);
			ic.RegisterUntaggedHandler ("FETCH", FetchStreamHandler);
			ic.UserData = ctx;

			Engine.QueueCommand (ic);

			return ic;
		}

		/// <summary>
		/// Get the streams for the specified messages.
		/// </summary>
		/// <remarks>
		/// <para>Gets the streams for the specified messages.</para>
		/// </remarks>
		/// <param name="min">The minimum index.</param>
		/// <param name="max">The maximum index, or <c>-1</c> to specify no upper bound.</param>
		/// <param name="callback">A callback method that gets called for each stream as it is received.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="min"/> is out of range.</para>
		/// <para>-or-</para>
		/// <para><paramref name="max"/> is out of range.</para>
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="callback"/> is <see langword="null" />.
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
		public virtual void GetStreams (int min, int max, ImapFetchStreamCallback callback, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			ValidateArguments (min, max, callback);

			if (min == Count)
				return;

			using (var ctx = new FetchStreamCallbackContext (this, callback, progress)) {
				var ic = QueueGetStreamsCommand (ctx, min, max, cancellationToken);

				Engine.Run (ic);

				ProcessFetchResponse (ic);
			}
		}

		/// <summary>
		/// Asynchronously get the streams for the specified messages.
		/// </summary>
		/// <remarks>
		/// <para>Asynchronously gets the streams for the specified messages.</para>
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="min">The minimum index.</param>
		/// <param name="max">The maximum index, or <c>-1</c> to specify no upper bound.</param>
		/// <param name="callback">A callback method that gets called for each stream as it is received.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <param name="progress">The progress reporting mechanism.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="min"/> is out of range.</para>
		/// <para>-or-</para>
		/// <para><paramref name="max"/> is out of range.</para>
		/// </exception>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="callback"/> is <see langword="null" />.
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
		public virtual async Task GetStreamsAsync (int min, int max, ImapFetchStreamAsyncCallback callback, CancellationToken cancellationToken = default, ITransferProgress? progress = null)
		{
			ValidateArguments (min, max, callback);

			if (min == Count)
				return;

			using (var ctx = new FetchStreamCallbackContext (this, callback, progress)) {
				var ic = QueueGetStreamsCommand (ctx, min, max, cancellationToken);

				await Engine.RunAsync (ic).ConfigureAwait (false);

				ProcessFetchResponse (ic);
			}
		}
	}
}
