//
// OfflineImapDatabase.SummaryOrder.cs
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
using System.Threading;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// Primary summary value used to order cached memberships.
	/// </summary>
	/// <remarks>
	/// The sort direction applies only to the selected value. From, To and Subject use an
	/// ordinal, case-insensitive comparison. Equal values are ordered by ascending mailbox
	/// UID, then by local membership key, even when the primary order is descending.
	/// </remarks>
	public enum OfflineImapSummaryOrder
	{
		/// <summary>
		/// The local part of the first From mailbox.
		/// </summary>
		From,

		/// <summary>
		/// The subject with reply and forward prefixes removed.
		/// </summary>
		Subject,

		/// <summary>
		/// The size in bytes, or zero when unknown.
		/// </summary>
		Size,

		/// <summary>
		/// The importance rank supplied by the application's header policy.
		/// </summary>
		Importance,

		/// <summary>
		/// The local part of the first To mailbox.
		/// </summary>
		To
	}

	sealed partial class OfflineImapDatabase
	{
		static bool KnownNotDeleted (OfflineImapMessage message)
		{
			return (message.Flags & MessageFlags.Deleted) == 0 &&
				((message.Fields & MessageSummaryItems.Flags) != 0 || (message.KnownFlags & MessageFlags.Deleted) != 0);
		}

		readonly struct SummaryOrderValues
		{
			internal readonly string From, Subject;
			internal readonly long Size;
			internal readonly int Importance;
			internal readonly bool NotDeleted;

			SummaryOrderValues (OfflineImapMessage message, Envelope envelope, Func<HeaderList?, int> rankImportance)
			{
				From = envelope.From.Mailboxes.FirstOrDefault ()?.LocalPart ?? "";
				Subject = envelope.Subject == null ? "" : MessageThreader.GetThreadableSubject (envelope.Subject, out _);
				Size = message.Size ?? 0;

				HeaderList? headers = null;

				if (message.HeaderValues != null) {
					headers = new HeaderList ();

					foreach (var pair in message.HeaderValues) {
						foreach (var value in pair.Value)
							headers.Add (pair.Key, value);
					}
				}

				Importance = rankImportance (headers);
				NotDeleted = KnownNotDeleted (message);
			}

			internal static SummaryOrderValues? FromMessage (OfflineImapMessage message, Func<HeaderList?, int> rankImportance)
			{
				return message.Envelope != null && Envelope.TryParse (message.Envelope, out var envelope) && envelope != null ?
					new SummaryOrderValues (message, envelope, rankImportance) : null;
			}
		}

		static string OrderColumn (OfflineImapSummaryOrder field)
		{
			return field switch {
				OfflineImapSummaryOrder.From => "sender",
				OfflineImapSummaryOrder.To => "recipient",
				OfflineImapSummaryOrder.Subject => "subject",
				OfflineImapSummaryOrder.Size => "size",
				OfflineImapSummaryOrder.Importance => "importance",
				_ => throw new ArgumentOutOfRangeException (nameof (field))
			};
		}

		void RefreshOrderValues (SqliteCommand command, bool first, Func<HeaderList?, int> rankImportance, CancellationToken cancellationToken)
		{
			// Old cache writers need neither this collation nor a MIME parser. Their
			// transactions only invalidate keys; the next sorted snapshot consumes them.
			if (first) {
				command.CommandText = @"CREATE TABLE order_dirty(key TEXT PRIMARY KEY) WITHOUT ROWID;
					CREATE TABLE order_values(key TEXT PRIMARY KEY,folder TEXT NOT NULL,uid INTEGER NOT NULL,
						not_deleted INTEGER NOT NULL,sender TEXT COLLATE IMAP_ORDINAL_IGNORE_CASE NOT NULL,
						subject TEXT COLLATE IMAP_ORDINAL_IGNORE_CASE NOT NULL,size INTEGER NOT NULL,importance INTEGER NOT NULL) WITHOUT ROWID;
					CREATE TRIGGER sort_insert AFTER INSERT ON entries WHEN new.kind=1 BEGIN
						INSERT INTO order_dirty VALUES(new.key) ON CONFLICT DO NOTHING; END;
					CREATE TRIGGER sort_delete AFTER DELETE ON entries WHEN old.kind=1 BEGIN
						INSERT INTO order_dirty VALUES(old.key) ON CONFLICT DO NOTHING; END;
					CREATE TRIGGER sort_update AFTER UPDATE ON entries WHEN old.kind=1 OR new.kind=1 BEGIN
						INSERT INTO order_dirty VALUES(old.key) ON CONFLICT DO NOTHING;
						INSERT INTO order_dirty VALUES(new.key) ON CONFLICT DO NOTHING; END;";
			} else {
				command.CommandText = "DELETE FROM order_values WHERE key IN (SELECT key FROM order_dirty)";
			}

			command.ExecuteNonQuery ();

			using var write = connection.CreateCommand ();

			write.Transaction = command.Transaction;
			write.CommandText = "INSERT INTO order_values VALUES ($key,$folder,$uid,$visible,$sender,$subject,$size,$importance)";

			foreach (var name in new[] { "$key", "$folder", "$sender", "$subject" })
				write.Parameters.Add (name, SqliteType.Text);

			foreach (var name in new[] { "$uid", "$visible", "$size", "$importance" })
				write.Parameters.Add (name, SqliteType.Integer);

			write.Prepare ();

			command.CommandText = first ? "SELECT payload FROM entries WHERE kind=1" :
				"SELECT e.payload FROM order_dirty d CROSS JOIN entries e WHERE e.kind=1 AND e.key=d.key";

			using (var rows = command.ExecuteReader ()) {
				while (rows.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					var message = Read (rows.GetString (0), OfflineImapJsonContext.Default.OfflineImapMessage);

					if (SummaryOrderValues.FromMessage (message, rankImportance) is not { } values)
						continue;

					write.Parameters["$key"].Value = message.Key.ToString ("N");
					write.Parameters["$folder"].Value = message.FolderKey.ToString ("D");
					write.Parameters["$uid"].Value = (long) message.Uid;
					write.Parameters["$visible"].Value = values.NotDeleted;
					write.Parameters["$sender"].Value = values.From;
					write.Parameters["$subject"].Value = values.Subject;
					write.Parameters["$size"].Value = values.Size;
					write.Parameters["$importance"].Value = values.Importance;
					write.ExecuteNonQuery ();
				}
			}

			if (first) {
				foreach (string column in new[] { "sender", "subject", "size", "importance" }) {
					cancellationToken.ThrowIfCancellationRequested ();
					command.CommandText = "CREATE INDEX order_" + column + " ON order_values(folder," + column + ",uid,key,not_deleted)";
					command.ExecuteNonQuery ();
				}
			} else {
				command.CommandText = "DELETE FROM order_dirty";
				command.ExecuteNonQuery ();
			}
		}

		void RefreshRecipientOrder (SqliteCommand command, CancellationToken cancellationToken)
		{
			// Older cache clients write order_values using positional INSERTs. Keep its schema
			// intact and track their replacements as well as ours in a companion index.
			command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='recipient_dirty'";
			bool first = command.ExecuteScalar () == null;

			if (!first) {
				command.CommandText = "SELECT 1 FROM recipient_dirty LIMIT 1";
				if (command.ExecuteScalar () == null)
					return;
			}

			connection.CreateFunction<string, string> ("imap_recipient", encoded =>
				Envelope.TryParse (encoded, out var envelope) ? envelope?.To.Mailboxes.FirstOrDefault ()?.LocalPart ?? "" : "");
			using var transaction = connection.BeginTransaction ();
			command.Transaction = transaction;

			if (first) {
				command.CommandText = @"CREATE TABLE recipient_dirty(key TEXT PRIMARY KEY) WITHOUT ROWID;
					CREATE TABLE recipient_values(key TEXT PRIMARY KEY,folder TEXT NOT NULL,uid INTEGER NOT NULL,
						not_deleted INTEGER NOT NULL,recipient TEXT COLLATE IMAP_ORDINAL_IGNORE_CASE NOT NULL) WITHOUT ROWID;
					CREATE TRIGGER recipient_insert AFTER INSERT ON order_values BEGIN
						INSERT OR IGNORE INTO recipient_dirty VALUES(new.key); END;
					CREATE TRIGGER recipient_delete AFTER DELETE ON order_values BEGIN
						INSERT OR IGNORE INTO recipient_dirty VALUES(old.key); END;";
				command.ExecuteNonQuery ();
			} else {
				command.CommandText = "DELETE FROM recipient_values WHERE key IN (SELECT key FROM recipient_dirty)";
				command.ExecuteNonQuery ();
			}

			command.CommandText = @"INSERT INTO recipient_values SELECT v.key,v.folder,v.uid,v.not_deleted,
				imap_recipient(json_extract(e.payload,'$.Envelope')) FROM " +
				(first ? "order_values v" : "recipient_dirty d CROSS JOIN order_values v ON v.key=d.key") +
				" CROSS JOIN entries e WHERE e.kind=1 AND e.key=v.key";
			command.ExecuteNonQuery ();
			command.CommandText = first ? "CREATE INDEX order_recipient ON recipient_values(folder,recipient,uid,key,not_deleted)" : "DELETE FROM recipient_dirty";
			command.ExecuteNonQuery ();
			cancellationToken.ThrowIfCancellationRequested ();
			transaction.Commit ();
			command.Transaction = null;
		}

		internal Guid[] GetSummaryOrderKeys (Guid folder, OfflineImapSummaryOrder field, bool descending, bool excludeDeleted,
			Dictionary<Guid, OfflineImapMessage> edits, string policyId, Func<HeaderList?, int> rankImportance, CancellationToken cancellationToken)
		{
			using var command = connection.CreateCommand ();
			using var registration = cancellationToken.Register (() => SQLitePCL.raw.sqlite3_interrupt (connection.Handle));

			connection.CreateCollation ("IMAP_ORDINAL_IGNORE_CASE", StringComparer.OrdinalIgnoreCase.Compare);

			try {
				cancellationToken.ThrowIfCancellationRequested ();

				command.CommandText = @"SELECT count(*) FROM sqlite_master WHERE
					(type='table' AND name IN ('order_dirty','order_values')) OR
					(type='index' AND name IN ('order_sender','order_subject','order_size','order_importance')) OR
					(type='trigger' AND name IN ('sort_insert','sort_update','sort_delete'))";

				long artifacts = (long) command.ExecuteScalar ()!;

				if (artifacts != 0 && artifacts != 9)
					throw new InvalidDataException ("The cached summary order index is incomplete. Preserve this directory for recovery.");

				command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='order_policy'";

				bool hasPolicy = command.ExecuteScalar () != null;

				command.CommandText = "SELECT policy FROM order_policy WHERE id=1";

				if (artifacts == 0 || !hasPolicy || !string.Equals (command.ExecuteScalar () as string, policyId, StringComparison.Ordinal)) {
					WithMappedReads (command, cmd => {
						using var transaction = connection.BeginTransaction ();

						cmd.Transaction = transaction;

						if (artifacts != 0) {
							cmd.CommandText = "INSERT OR IGNORE INTO order_dirty SELECT key FROM order_values";
							cmd.ExecuteNonQuery ();
						}

						RefreshOrderValues (cmd, artifacts == 0, rankImportance, cancellationToken);

						cmd.CommandText = @"CREATE TABLE IF NOT EXISTS order_policy(id INTEGER PRIMARY KEY CHECK(id=1),policy TEXT NOT NULL);
							INSERT OR REPLACE INTO order_policy VALUES(1,$policy)";
						cmd.Parameters.AddWithValue ("$policy", policyId);
						cmd.ExecuteNonQuery ();
						transaction.Commit ();
					});
				} else {
					command.CommandText = "SELECT 1 FROM order_dirty LIMIT 1";

					if (command.ExecuteScalar () != null) {
						using var transaction = connection.BeginTransaction ();

						command.Transaction = transaction;

						RefreshOrderValues (command, false, rankImportance, cancellationToken);
						transaction.Commit ();
						command.Transaction = null;
					}
				}

				bool projectFlags = excludeDeleted && edits.Count != 0;
				string table = "order_values";

				if (field == OfflineImapSummaryOrder.To) {
					RefreshRecipientOrder (command, cancellationToken);
					table = "recipient_values";
				}

				command.CommandText = "SELECT key,not_deleted FROM " + table + " WHERE folder=$folder" + (excludeDeleted && !projectFlags ? " AND not_deleted=1" : "") +
					" ORDER BY " + OrderColumn (field) + (descending ? " DESC" : "") + ",uid,key";
				command.Parameters.AddWithValue ("$folder", folder.ToString ("D"));

				var keys = new List<Guid> ();
				using var reader = command.ExecuteReader ();

				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					var key = Guid.ParseExact (reader.GetString (0), "N");

					if (!projectFlags || (edits.TryGetValue (key, out var item) ? KnownNotDeleted (item) : reader.GetBoolean (1)))
						keys.Add (key);
				}

				return keys.ToArray ();
			} catch (SqliteException ex) when (ex.SqliteErrorCode == 9 && cancellationToken.IsCancellationRequested) {
				throw new OperationCanceledException ("The cached summary sort was canceled.", ex, cancellationToken);
			}
		}
	}
}
