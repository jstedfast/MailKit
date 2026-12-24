//
// OfflineImapDatabase.Search.cs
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
using System.Text.Json;
using System.Threading;
using System.Globalization;
using System.Collections.Generic;

using Microsoft.Data.Sqlite;

using MailKit.Search;

namespace MailKit.Net.Imap.Offline {
	sealed partial class OfflineImapDatabase
	{
		static string? EnvelopeFilter (SearchQuery query, int depth = 0)
		{
			// Only a necessary condition can exclude a membership. A missing envelope must still be evaluated.
			if (depth >= 32)
				return null;

			if (query is BinarySearchQuery binary) {
				var left = EnvelopeFilter (binary.Left, depth + 1);
				var right = EnvelopeFilter (binary.Right, depth + 1);

				if (binary.Term == SearchTerm.And)
					return left == null || right == null ? left ?? right : $"({left} AND {right})";

				return left != null && right != null ? $"({left} OR {right})" : null;
			}

			if (query is not TextSearchQuery term || term.Text.Length < 3)
				return null;

			var column = term.Term switch {
				SearchTerm.SubjectContains => "subject",
				SearchTerm.FromContains => "author",
				SearchTerm.ToContains => "recipient",
				SearchTerm.CcContains => "cc",
				SearchTerm.BccContains => "bcc",
				_ => null
			};

			if (column == null || term.Text.Any (c => c == '\0' || c > 127))
				return null;

			return column + ":\"" + term.Text.ToUpperInvariant ().Replace ("\"", "\"\"") + "\"";
		}

		void CreateSearchIndex (SqliteCommand command)
		{
			// INSERT OR REPLACE does not necessarily fire a DELETE trigger for the old membership.
			command.CommandText = @"CREATE TABLE search_values (
					id INTEGER PRIMARY KEY, folder TEXT NOT NULL, uid INTEGER NOT NULL, key TEXT NOT NULL UNIQUE,
					flags INTEGER NOT NULL, known INTEGER NOT NULL, envelope INTEGER NOT NULL,
					subject TEXT, author TEXT, recipient TEXT, cc TEXT, bcc TEXT, sent TEXT,
					sender TEXT, reply_to TEXT, in_reply_to TEXT, message_id TEXT, filenames TEXT);
				CREATE TRIGGER search_insert AFTER INSERT ON entries WHEN new.kind=1 BEGIN
					DELETE FROM search_values WHERE key=new.key; END;
				CREATE TRIGGER search_update AFTER UPDATE ON entries WHEN old.kind=1 OR new.kind=1 BEGIN
					DELETE FROM search_values WHERE key=old.key OR key=new.key; END;
				CREATE TRIGGER search_delete AFTER DELETE ON entries WHEN old.kind=1 BEGIN
					DELETE FROM search_values WHERE key=old.key; END;";
			command.ExecuteNonQuery ();

			if (!hasSearchTrigrams)
				return;

			command.CommandText = @"CREATE VIRTUAL TABLE search_trigrams USING fts5(subject,author,recipient,cc,bcc,
					tokenize='trigram case_sensitive 1',content='',contentless_delete=1);
				CREATE TRIGGER trigram_insert AFTER INSERT ON search_values WHEN new.envelope=1 BEGIN
					INSERT INTO search_trigrams(rowid,subject,author,recipient,cc,bcc)
					VALUES(new.id,upper(new.subject),upper(new.author),upper(new.recipient),upper(new.cc),upper(new.bcc)); END;
				CREATE TRIGGER trigram_delete AFTER DELETE ON search_values WHEN old.envelope=1 BEGIN
					DELETE FROM search_trigrams WHERE rowid=old.id; END;";
			command.ExecuteNonQuery ();
		}

		static SqliteCommand SearchWriter (SqliteTransaction transaction, bool backfill = false)
		{
			var cmd = transaction.Connection!.CreateCommand ();

			cmd.Transaction = transaction;

			// Entry writes invalidate the projection first. A competing backfill may already have restored it.
			cmd.CommandText = @"INSERT INTO search_values (folder,uid,key,flags,known,envelope,subject,author,recipient,cc,bcc,sent,
					sender,reply_to,in_reply_to,message_id,filenames)
				SELECT $folder,$uid,$key,$flags,$known,$envelope,$subject,$author,$recipient,$cc,$bcc,$sent,
					$sender,$reply,$reference,$id,$filenames";

			if (backfill) {
				// The WAL snapshot may predate a refresh, move or expunge.
				cmd.CommandText += " WHERE EXISTS (SELECT 1 FROM entries WHERE kind=1 AND key=$key AND payload=$payload) ON CONFLICT(key) DO NOTHING";
				cmd.Parameters.Add ("$payload", SqliteType.Text);
			}

			foreach (var name in new[] { "$folder", "$key", "$subject", "$author", "$recipient", "$cc", "$bcc", "$sent",
				"$sender", "$reply", "$reference", "$id", "$filenames" })
				cmd.Parameters.Add (name, SqliteType.Text);

			foreach (var name in new[] { "$uid", "$flags", "$known", "$envelope" })
				cmd.Parameters.Add (name, SqliteType.Integer);

			return cmd;
		}

		static List<string>? AttachmentNames (string? structure)
		{
			if (structure == null || !BodyPart.TryParse (structure, out var body) || body == null)
				return null;

			var summary = new MessageSummary (0) { Body = body };
			return summary.Attachments.Select (part => part.FileName).OfType<string> ()
				.Where (name => name.Length != 0).Select (name => name.Normalize ()).ToList ();
		}

		static void WriteSearchValues (SqliteCommand command, SearchRow row)
		{
			var p = command.Parameters;
			var item = row.Item;
			var envelope = row.Decoded;
			var names = AttachmentNames (item.BodyStructure);

			p["$folder"].Value = item.FolderKey.ToString ("D");
			p["$uid"].Value = item.Uid == 0 ? 4294967296L : item.Uid;
			p["$key"].Value = item.Key.ToString ("N");
			p["$flags"].Value = (long) item.Flags;
			p["$known"].Value = (long) row.KnownFlags;
			p["$envelope"].Value = envelope != null;
			p["$subject"].Value = (object?) envelope?.Subject?.Normalize () ?? DBNull.Value;
			p["$author"].Value = (object?) envelope?.From.ToString ().Normalize () ?? DBNull.Value;
			p["$recipient"].Value = (object?) envelope?.To.ToString ().Normalize () ?? DBNull.Value;
			p["$cc"].Value = (object?) envelope?.Cc.ToString ().Normalize () ?? DBNull.Value;
			p["$bcc"].Value = (object?) envelope?.Bcc.ToString ().Normalize () ?? DBNull.Value;
			p["$sent"].Value = (object?) envelope?.Date?.ToString ("O", CultureInfo.InvariantCulture) ?? DBNull.Value;
			p["$sender"].Value = (object?) envelope?.Sender.ToString ().Normalize () ?? DBNull.Value;
			p["$reply"].Value = (object?) envelope?.ReplyTo.ToString ().Normalize () ?? DBNull.Value;
			p["$reference"].Value = (object?) envelope?.InReplyTo?.Normalize () ?? DBNull.Value;
			p["$id"].Value = (object?) envelope?.MessageId?.Normalize () ?? DBNull.Value;
			p["$filenames"].Value = names == null ? DBNull.Value : JsonSerializer.Serialize (names, OfflineImapJsonContext.Default.ListString);
			command.ExecuteNonQuery ();
		}

		static void BackfillSearchValues (SqliteConnection db, List<(string Payload, SearchRow Row)> batch, CancellationToken token)
		{
			using var transaction = db.BeginTransaction ();
			using var writer = SearchWriter (transaction, true);

			foreach (var (payload, row) in batch) {
				token.ThrowIfCancellationRequested ();
				writer.Parameters["$payload"].Value = payload;
				WriteSearchValues (writer, row);
			}

			token.ThrowIfCancellationRequested ();
			transaction.Commit ();
			batch.Clear ();
		}

		/// <summary>
		/// Supplies one membership's search evidence from either a message or its SQLite index row.
		/// </summary>
		/// <remarks>
		/// A projected row borrows the current reader position only until the next MoveNext.
		/// Materialized searches always request the original, detached message instead.
		/// </remarks>
		internal readonly struct SearchRow
		{
			readonly SqliteDataReader? reader;
			readonly OfflineImapMessage? item;
			internal readonly Envelope? Decoded;
			internal readonly Guid Key;
			internal readonly uint Uid;
			internal readonly MessageFlags Flags, KnownFlags;

			/// <summary>
			/// Gets whether the known envelope rules out this membership without evaluating its other fields.
			/// </summary>
			internal bool Excluded { get; }

			/// <summary>
			/// Counts a definite nonmatch in mailbox order without borrowing a payload or projected fields.
			/// </summary>
			internal SearchRow (Guid key)
			{
				Key = key;
				Excluded = true;
			}

			/// <summary>
			/// Decodes a detached message for immediate evaluation or durable indexing.
			/// </summary>
			internal SearchRow (OfflineImapMessage item)
			{
				this.item = item;
				Key = item.Key;
				Uid = item.Uid;
				Flags = item.Flags;
				KnownFlags = (item.Fields & MessageSummaryItems.Flags) != 0 ? ~MessageFlags.None : item.KnownFlags;

				if (item.Envelope != null)
					Envelope.TryParse (item.Envelope, out Decoded);
			}

			/// <summary>
			/// Borrows the current index row, mapping the sort sentinel back to an unassigned UID.
			/// </summary>
			internal SearchRow (SqliteDataReader reader, Guid key, long uid)
			{
				this.reader = reader;
				Key = key;
				Uid = uid > uint.MaxValue ? 0 : (uint) uid;
				Flags = (MessageFlags) reader.GetInt64 (3);
				KnownFlags = (MessageFlags) reader.GetInt64 (4);
			}

			/// <summary>
			/// Gets the original membership for queries requiring more than the decoded fields.
			/// </summary>
			/// <exception cref="InvalidOperationException">
			/// Only the index projection was requested.
			/// </exception>
			internal OfflineImapMessage Item {
				get { return item ?? throw new InvalidOperationException ("A projected search row has no message payload."); }
			}

			/// <summary>
			/// Gets the envelope date with its original offset for IMAP calendar-day comparisons.
			/// </summary>
			internal DateTimeOffset? Sent {
				get { return reader == null ? Decoded?.Date : reader.IsDBNull (11) ? null : reader.GetDateTimeOffset (11); }
			}

			/// <summary>
			/// Gets detached, normalized attachment filenames or null for an unknown body structure.
			/// </summary>
			internal IReadOnlyList<string>? FileNames {
				get {
					if (reader == null)
						return AttachmentNames (Item.BodyStructure);

					if (reader.IsDBNull (5))
						return null;

					var json = reader.GetString (5);

					if (json == "[]")
						return Array.Empty<string> ();

					return JsonSerializer.Deserialize (json, OfflineImapJsonContext.Default.ListString);
				}
			}

			/// <summary>
			/// Tests an NFC-normalized envelope term, returning null when the envelope is unknown.
			/// </summary>
			internal bool? Contains (TextSearchQuery query)
			{
				string? value;

				if (reader != null) {
					if (!reader.GetBoolean (5))
						return null;

					int column = query.Term switch {
						SearchTerm.SubjectContains => 6,
						SearchTerm.FromContains => 7,
						SearchTerm.ToContains => 8,
						SearchTerm.CcContains => 9,
						SearchTerm.BccContains => 10,
						_ => throw new ArgumentOutOfRangeException (nameof (query))
					};
					value = reader.IsDBNull (column) ? null : reader.GetString (column);
				} else {
					if (Decoded == null)
						return null;

					value = query.Term switch {
						SearchTerm.SubjectContains => Decoded.Subject,
						SearchTerm.FromContains => Decoded.From.ToString (),
						SearchTerm.ToContains => Decoded.To.ToString (),
						SearchTerm.CcContains => Decoded.Cc.ToString (),
						SearchTerm.BccContains => Decoded.Bcc.ToString (),
						_ => throw new ArgumentOutOfRangeException (nameof (query))
					};
					value = value?.Normalize ();
				}

				return value != null && value.IndexOf (query.Text, StringComparison.OrdinalIgnoreCase) >= 0;
			}
		}
	}
}
