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
using System.IO;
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
		/// <summary>
		/// Gets whether this cache can index the text of immutable MIME blobs.
		/// </summary>
		internal bool SupportsContentIndex => hasSearchTrigrams;

		/// <summary>
		/// Gets whether this account has ever reserved space for automatic downloads.
		/// </summary>
		internal bool HasPrefetchedContent { get; private set; }

		/// <summary>
		/// Gets the original MIME bytes charged to the account's automatic download budget.
		/// </summary>
		internal long PrefetchedBytes ()
		{
			if (!HasPrefetchedContent)
				return 0;

			using var command = connection.CreateCommand ();

			command.CommandText = "SELECT coalesce(sum(size),0) FROM prefetched";
			return (long) command.ExecuteScalar ()!;
		}

		/// <summary>
		/// Enumerates automatic downloads from the oldest IMAP internal date across all mailboxes.
		/// </summary>
		internal IEnumerable<(Guid Key, long Received, long Size)> OldestPrefetched ()
		{
			if (!HasPrefetchedContent)
				yield break;

			using var command = connection.CreateCommand ();

			command.CommandText = "SELECT key,received,size FROM prefetched ORDER BY received,key";
			using var reader = command.ExecuteReader ();

			while (reader.Read ())
				yield return (Guid.ParseExact (reader.GetString (0), "N"), reader.GetInt64 (1), reader.GetInt64 (2));
		}

		/// <summary>
		/// Charges the original before publishing its file so a restart cannot lose track of its size.
		/// </summary>
		internal void ReservePrefetch (Guid key, long received, long size)
		{
			using var command = connection.CreateCommand ();

			if (!HasPrefetchedContent) {
				command.CommandText = @"CREATE TABLE prefetched (key TEXT PRIMARY KEY, received INTEGER NOT NULL, size INTEGER NOT NULL) WITHOUT ROWID;
					CREATE INDEX prefetch_age ON prefetched(received,key);";
				command.ExecuteNonQuery ();
				HasPrefetchedContent = true;
			}

			command.CommandText = "INSERT OR REPLACE INTO prefetched VALUES ($key,$received,$size)";
			command.Parameters.AddWithValue ("$key", key.ToString ("N"));
			command.Parameters.AddWithValue ("$received", received);
			command.Parameters.AddWithValue ("$size", size);
			command.ExecuteNonQuery ();
		}

		/// <summary>
		/// Releases the automatic download budget after promotion or eviction.
		/// </summary>
		internal void ReleasePrefetch (Guid key)
		{
			using var command = connection.CreateCommand ();

			command.CommandText = "DELETE FROM prefetched WHERE key=$key";
			command.Parameters.AddWithValue ("$key", key.ToString ("N"));
			command.ExecuteNonQuery ();
		}

		static string? TrigramPhrase (string text)
		{
			if (text.Length < 3 || text.Any (c => c == '\0' || c > 127))
				return null;

			return "\"" + text.ToUpperInvariant ().Replace ("\"", "\"\"") + "\"";
		}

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

			if (query is not TextSearchQuery term)
				return null;

			var column = term.Term switch {
				SearchTerm.SubjectContains => "subject",
				SearchTerm.FromContains => "author",
				SearchTerm.ToContains => "recipient",
				SearchTerm.CcContains => "cc",
				SearchTerm.BccContains => "bcc",
				_ => null
			};

			return column != null && TrigramPhrase (term.Text) is string phrase ? column + ":" + phrase : null;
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
					DELETE FROM search_trigrams WHERE rowid=old.id; END;
				CREATE TABLE search_content (
					id INTEGER PRIMARY KEY, blob TEXT NOT NULL, section INTEGER NOT NULL, UNIQUE(blob,section));
				CREATE VIRTUAL TABLE content_trigrams USING fts5(headers,body,
					tokenize='trigram case_sensitive 1',content='',contentless_delete=1);
				CREATE TRIGGER content_delete AFTER DELETE ON search_content BEGIN
					DELETE FROM content_trigrams WHERE rowid=old.id; END;";
			command.ExecuteNonQuery ();
		}

		/// <summary>
		/// Opens a query-owned index for cached MIME content when SQLite supports trigram matching.
		/// </summary>
		/// <remarks>
		/// The connection is independent of the folder snapshot and opens only when a cached file is encountered.
		/// </remarks>
		internal ContentIndex? OpenContentIndex (CancellationToken cancellationToken)
		{
			return hasSearchTrigrams ? new ContentIndex (connection.ConnectionString, cancellationToken) : null;
		}

		/// <summary>
		/// Removes all interpretations of one evicted blob, including any shared text section.
		/// </summary>
		internal void RemoveIndexedContent (string name)
		{
			if (!hasSearchTrigrams)
				return;

			using var command = connection.CreateCommand ();

			command.CommandText = "DELETE FROM search_content WHERE blob=$blob";
			command.Parameters.AddWithValue ("$blob", name);
			command.ExecuteNonQuery ();
		}

		/// <summary>
		/// Filters immutable cached blobs and backfills decoded text in bounded transactions.
		/// </summary>
		/// <remarks>
		/// An original and a MIME section may have identical bytes but different search semantics.
		/// No membership, UID or preview is evidence that a particular blob is still available.
		/// </remarks>
		internal sealed class ContentIndex : IDisposable
		{
			readonly Dictionary<(string Path, bool Section), (string? Headers, string Body)> pending =
				new Dictionary<(string, bool), (string?, string)> ();
			readonly Dictionary<(string Text, bool BodyOnly), string?> expressions = new Dictionary<(string, bool), string?> ();
			readonly CancellationToken cancellationToken;
			readonly SqliteConnection db;
			readonly SqliteCommand lookup;
			long characters;

			/// <summary>
			/// Creates a lazy reader and batch writer for one search.
			/// </summary>
			internal ContentIndex (string connectionString, CancellationToken cancellationToken)
			{
				this.cancellationToken = cancellationToken;
				db = new SqliteConnection (connectionString);
				lookup = db.CreateCommand ();
				lookup.CommandText = @"SELECT EXISTS (SELECT 1 FROM content_trigrams
						WHERE rowid=c.id AND content_trigrams MATCH $match)
					FROM search_content c WHERE blob=$blob AND section=$section";
				lookup.Parameters.Add ("$match", SqliteType.Text);
				lookup.Parameters.Add ("$blob", SqliteType.Text);
				lookup.Parameters.Add ("$section", SqliteType.Integer);
			}

			/// <summary>
			/// Checks both this batch and previously committed interpretations of a cached blob.
			/// </summary>
			internal bool IsIndexed (string path, bool section)
			{
				if (pending.ContainsKey ((path, section)))
					return true;

				if (db.State != System.Data.ConnectionState.Open)
					db.Open ();

				using var command = db.CreateCommand ();

				command.CommandText = "SELECT 1 FROM search_content WHERE blob=$blob AND section=$section";
				command.Parameters.AddWithValue ("$blob", Path.GetFileName (path));
				command.Parameters.AddWithValue ("$section", section);

				return command.ExecuteScalar () != null;
			}

			/// <summary>
			/// Returns false only for an indexed miss, true for a candidate requiring verification,
			/// or null when the caller should index the content after decoding it.
			/// </summary>
			internal bool? MayMatch (string path, bool section, TextSearchQuery query)
			{
				bool bodyOnly = section || query.Term == SearchTerm.BodyContains;

				if (!expressions.TryGetValue ((query.Text, bodyOnly), out var expression)) {
					expression = TrigramPhrase (query.Text);

					if (bodyOnly && expression != null)
						expression = "body:" + expression;

					expressions.Add ((query.Text, bodyOnly), expression);
				}

				if (expression == null || pending.ContainsKey ((path, section)))
					return true;

				if (db.State != System.Data.ConnectionState.Open)
					db.Open ();

				lookup.Parameters["$match"].Value = expression;
				lookup.Parameters["$blob"].Value = Path.GetFileName (path);
				lookup.Parameters["$section"].Value = section;

				if (lookup.ExecuteScalar () is not long match)
					return null;

				// If the blob has disappeared, let the normal open path report missing evidence.
				return match != 0 || !File.Exists (path);
			}

			/// <summary>
			/// Queues the searchable text of a complete original or one decoded non-attachment text section.
			/// </summary>
			internal void Add (string path, string? headers, string body)
			{
				pending.Add ((path, headers == null), (headers, body));
				characters += (headers?.Length ?? 0) + (long) body.Length;

				if (pending.Count >= 64 || characters >= 1024 * 1024)
					Flush ();
			}

			/// <summary>
			/// Publishes the pending batch without keeping a write lock while MIME files are read.
			/// </summary>
			internal void Flush ()
			{
				if (pending.Count == 0)
					return;

				cancellationToken.ThrowIfCancellationRequested ();

				using var transaction = db.BeginTransaction ();
				using var write = db.CreateCommand ();

				write.Transaction = transaction;
				write.CommandText = @"INSERT INTO search_content(blob,section) VALUES($blob,$section) ON CONFLICT DO NOTHING;
					INSERT INTO content_trigrams(rowid,headers,body)
						SELECT last_insert_rowid(),upper($headers),upper($body) WHERE changes()=1;";
				write.Parameters.Add ("$blob", SqliteType.Text);
				write.Parameters.Add ("$section", SqliteType.Integer);
				write.Parameters.Add ("$headers", SqliteType.Text);
				write.Parameters.Add ("$body", SqliteType.Text);

				foreach (var pair in pending) {
					cancellationToken.ThrowIfCancellationRequested ();

					// Trim deletes the file before removing its index entry. Recheck under the writer lock.
					if (!File.Exists (pair.Key.Path))
						continue;

					write.Parameters["$blob"].Value = Path.GetFileName (pair.Key.Path);
					write.Parameters["$section"].Value = pair.Key.Section;
					write.Parameters["$headers"].Value = (object?) pair.Value.Headers ?? DBNull.Value;
					write.Parameters["$body"].Value = pair.Value.Body;
					write.ExecuteNonQuery ();
				}

				cancellationToken.ThrowIfCancellationRequested ();
				transaction.Commit ();
				pending.Clear ();
				characters = 0;
			}

			/// <summary>
			/// Releases the private connection and discards any uncommitted batch.
			/// </summary>
			public void Dispose ()
			{
				lookup.Dispose ();
				db.Dispose ();
			}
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
			internal SearchRow (Guid key, long uid)
			{
				Key = key;
				Uid = uid > uint.MaxValue ? 0 : (uint) uid;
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
