//
// OfflineImapDatabase.cs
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
using System.Text.Json.Serialization.Metadata;

using Microsoft.Data.Sqlite;

using MailKit.Search;

namespace MailKit.Net.Imap.Offline {
	sealed partial class OfflineImapDatabase : IOfflineImapMetadataStore
	{
		const string Members = " FROM page_members WHERE folder=$folder";
		const string FolderName = "hex(json_extract(payload,'$.FullName'))";
		const int SchemaVersion = 1;

		// These values are persisted in the entries.kind column.
		enum EntryKind
		{
			Folder = 0,
			Message = 1,
			Operation = 2
		}

		Dictionary<Guid, (string Key, OfflineImapOperation Value)>? journal;
		Dictionary<(EntryKind Kind, string Key), string>? rows;
		readonly SqliteConnection connection;
		readonly bool hasSearchTrigrams;

		public bool DeferMessageLoad { get; }

		public OfflineImapDatabase (string path, string identity, bool deferMessageLoad = false)
		{
			DeferMessageLoad = deferMessageLoad;

			bool existing = File.Exists (path);

			if (!existing && (File.Exists (path + "-wal") || File.Exists (path + "-journal") ||
				Directory.EnumerateFileSystemEntries (Path.Combine (Path.GetDirectoryName (path)!, "messages")).Any ()))
				throw new InvalidDataException ("Offline cache metadata is missing. Preserve this directory and restore a complete backup.");

			connection = new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = path, Pooling = false, Mode = existing ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate
			}.ToString ());

			try {
				connection.Open ();

				using var command = connection.CreateCommand ();

				if (existing) {
					// Never initialize over an unrecognized cache: it may hold unreplayed intent.
					command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='account'";

					if (command.ExecuteScalar () == null)
						throw new InvalidDataException ("Unrecognized offline cache. Preserve this directory for recovery.");

					command.CommandText = "SELECT identity,version FROM account WHERE id=1";

					using (var reader = command.ExecuteReader ()) {
						if (!reader.Read ())
							throw new InvalidDataException ("The offline cache account record is missing.");

						if (reader.GetString (0) != identity)
							throw new InvalidOperationException ("This cache belongs to another account.");

						var version = reader.GetInt64 (1);

						if (version != SchemaVersion)
							throw new NotSupportedException ($"Offline cache schema {version} is not supported (expected {SchemaVersion}). Preserve the cache and reopen it with a compatible version.");
					}

					command.CommandText = @"SELECT count(*) FROM sqlite_master WHERE
						(type='table' AND name IN ('entries','page_members','summary_keys','summary_counts','summary_policies','search_values')) OR
						(type='index' AND name='folder_names') OR
						(type='trigger' AND name IN ('page_insert','page_delete','page_update','summary_add','summary_remove',
							'summary_insert','summary_update','summary_delete','search_insert','search_update','search_delete'))";
					if ((long) command.ExecuteScalar ()! != 18)
						throw new InvalidDataException ("The offline cache schema is incomplete. Preserve this directory for recovery.");

					command.CommandText = @"SELECT count(*) FROM sqlite_master WHERE
						(type='table' AND name IN ('search_trigrams','search_content','content_trigrams')) OR
						(type='trigger' AND name IN ('trigram_insert','trigram_delete','content_delete'))";
					var artifacts = (long) command.ExecuteScalar ()!;

					if (artifacts != 0 && artifacts != 6)
						throw new InvalidDataException ("The offline trigram index is incomplete. Preserve this directory for recovery.");

					hasSearchTrigrams = artifacts == 6;
					command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='prefetched'";
					HasPrefetchedContent = command.ExecuteScalar () != null;
				} else {
					// .NET Framework uses the system SQLite, which may lack FTS5 or contentless-delete support.
					command.CommandText = "SELECT 1 FROM pragma_module_list WHERE name='fts5'";
					hasSearchTrigrams = SQLitePCL.raw.sqlite3_libversion_number () >= 3043000 && command.ExecuteScalar () != null;
				}

				command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;";
				command.ExecuteNonQuery ();

				if (existing)
					return;

				using var transaction = connection.BeginTransaction ();
				command.Transaction = transaction;

				command.CommandText = @"CREATE TABLE account (id INTEGER PRIMARY KEY CHECK(id=1), identity TEXT NOT NULL, version INTEGER NOT NULL);
						INSERT INTO account VALUES (1,$identity,$version);
						CREATE TABLE entries (kind INTEGER NOT NULL, key TEXT NOT NULL, payload TEXT NOT NULL, PRIMARY KEY(kind,key)) WITHOUT ROWID;";
				command.Parameters.AddWithValue ("$identity", identity);
				command.Parameters.AddWithValue ("$version", SchemaVersion);
				command.ExecuteNonQuery ();

				CreatePageIndex (command);
				CreateCoverageIndex (command);
				CreateArrivalIndex (command);
				CreateSearchIndex (command);

				command.CommandText = "CREATE TABLE summary_policies (folder TEXT PRIMARY KEY, items INTEGER NOT NULL, previews INTEGER NOT NULL, headers TEXT NOT NULL) WITHOUT ROWID";
				command.ExecuteNonQuery ();

				command.CommandText = "CREATE INDEX folder_names ON entries(" + FolderName + ") WHERE kind=0";
				command.ExecuteNonQuery ();

				transaction.Commit ();
			} catch {
				connection.Dispose ();
				throw;
			}
		}

		public void ReadSummaryPolicies (Dictionary<Guid, OfflineImapSummaryPolicy> policies)
		{
			using var command = connection.CreateCommand ();
			command.CommandText = "SELECT folder,items,previews,headers FROM summary_policies";

			using var reader = command.ExecuteReader ();

			while (reader.Read ()) {
				var headers = new HeaderSet (reader.GetString (3).Split (new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));

				policies.Add (Guid.ParseExact (reader.GetString (0), "N"), new OfflineImapSummaryPolicy ((MessageSummaryItems) reader.GetInt64 (1), reader.GetBoolean (2), headers));
			}
		}

		public void SaveSummaryPolicy (Guid key, OfflineImapSummaryPolicy? policy)
		{
			using var command = connection.CreateCommand ();

			command.Parameters.AddWithValue ("$folder", key.ToString ("N"));

			if (policy == null) {
				command.CommandText = "DELETE FROM summary_policies WHERE folder=$folder";
			} else {
				command.CommandText = "INSERT OR REPLACE INTO summary_policies VALUES ($folder,$items,$previews,$headers)";
				command.Parameters.AddWithValue ("$items", (long) policy.Items);
				command.Parameters.AddWithValue ("$previews", policy.Previews);
				command.Parameters.AddWithValue ("$headers", string.Join (" ", policy.Headers));
			}

			command.ExecuteNonQuery ();
		}

		static void CreatePageIndex (SqliteCommand command)
		{
			// Keep the narrow index in the same transaction as the payload, including writes by
			// older clients. REPLACE may not run DELETE triggers, so the key is unique as well.
			const string insert = @"INSERT OR REPLACE INTO page_members(folder,uid,key)
				SELECT json_extract(new.payload,'$.FolderKey'),coalesce(nullif(json_extract(new.payload,'$.Uid'),0),4294967296),new.key WHERE new.kind=1;";

			command.CommandText = @"CREATE TABLE page_members(folder TEXT NOT NULL,uid INTEGER NOT NULL,key TEXT NOT NULL UNIQUE,
					PRIMARY KEY(folder,uid,key)) WITHOUT ROWID;
				CREATE TRIGGER page_insert AFTER INSERT ON entries WHEN new.kind=1 BEGIN " + insert + @" END;
				CREATE TRIGGER page_delete AFTER DELETE ON entries WHEN old.kind=1 BEGIN DELETE FROM page_members WHERE key=old.key; END;
				CREATE TRIGGER page_update AFTER UPDATE ON entries WHEN old.kind=1 OR new.kind=1 BEGIN
					DELETE FROM page_members WHERE old.kind=1 AND key=old.key; " + insert + " END;";

			command.ExecuteNonQuery ();
		}

		static void CreateCoverageIndex (SqliteCommand command)
		{
			// Track qualified keys so INSERT OR REPLACE from older writers cannot double count.
			const string qualified = "kind=1 AND json_extract(payload,'$.Uid')>0 AND json_extract(payload,'$.Envelope') IS NOT NULL";
			const string reconcile = @"DELETE FROM summary_keys WHERE key=new.key AND NOT EXISTS
				(SELECT 1 FROM entries WHERE kind=new.kind AND key=new.key AND " + qualified + @" AND json_extract(payload,'$.FolderKey')=summary_keys.folder);
				INSERT OR IGNORE INTO summary_keys SELECT key,json_extract(payload,'$.FolderKey') FROM entries
				WHERE kind=new.kind AND key=new.key AND " + qualified + " AND NOT EXISTS (SELECT 1 FROM summary_keys WHERE key=new.key);";

			command.CommandText = @"CREATE TABLE summary_keys(key TEXT PRIMARY KEY,folder TEXT NOT NULL) WITHOUT ROWID;
				CREATE TABLE summary_counts(folder TEXT PRIMARY KEY,n INTEGER NOT NULL) WITHOUT ROWID;
				CREATE TRIGGER summary_add AFTER INSERT ON summary_keys BEGIN
					INSERT INTO summary_counts VALUES (new.folder,1) ON CONFLICT(folder) DO UPDATE SET n=n+1; END;
				CREATE TRIGGER summary_remove AFTER DELETE ON summary_keys BEGIN UPDATE summary_counts SET n=n-1 WHERE folder=old.folder; END;
				CREATE TRIGGER summary_insert AFTER INSERT ON entries WHEN new.kind=1 BEGIN " + reconcile + @" END;
				CREATE TRIGGER summary_update AFTER UPDATE ON entries WHEN new.kind=1 BEGIN " + reconcile + @" END;
				CREATE TRIGGER summary_delete AFTER DELETE ON entries WHEN old.kind=1 BEGIN DELETE FROM summary_keys WHERE key=old.key; END;";

			command.ExecuteNonQuery ();
		}

		internal int GetCachedEnvelopeCount (Guid folder)
		{
			using var cmd = connection.CreateCommand ();

			cmd.CommandText = "SELECT n FROM summary_counts WHERE folder=$folder";
			cmd.Parameters.AddWithValue ("$folder", folder.ToString ("D"));

			return Convert.ToInt32 (cmd.ExecuteScalar ());
		}

		// A legacy writer can replace an entry without firing a DELETE trigger. Compare
		// the old payload before replacement. Flag changes and additional fetched fields
		// do not invalidate a projection of previously fetched, immutable headers.
		static void CreateHeaderIndex (SqliteCommand cmd)
		{
			const string invalidate = @"DELETE FROM header_keys WHERE member=new.key AND EXISTS (
				SELECT 1 FROM entries e WHERE e.kind=1 AND e.key=new.key AND (
					json_extract(e.payload,'$.FolderKey') IS NOT json_extract(new.payload,'$.FolderKey') OR
					json_extract(e.payload,'$.Uid') IS NOT json_extract(new.payload,'$.Uid') OR
					(json_extract(e.payload,'$.HeaderValues') IS NOT json_extract(new.payload,'$.HeaderValues') AND EXISTS (
						SELECT key,value FROM json_each(e.payload,'$.HeaderValues') EXCEPT
						SELECT key,value FROM json_each(new.payload,'$.HeaderValues')))));";

			cmd.CommandText = @"CREATE TABLE IF NOT EXISTS header_indexes (
					id INTEGER PRIMARY KEY,folder TEXT NOT NULL,validity INTEGER NOT NULL,policy TEXT NOT NULL,
					token BLOB NOT NULL,n INTEGER NOT NULL,UNIQUE(folder,validity,policy));
				CREATE TABLE IF NOT EXISTS header_keys (
					idx INTEGER NOT NULL,uid INTEGER NOT NULL,member TEXT NOT NULL,value TEXT,
					PRIMARY KEY(idx,uid)) WITHOUT ROWID;
				CREATE INDEX IF NOT EXISTS header_members ON header_keys(member);
				CREATE INDEX IF NOT EXISTS header_matches ON header_keys(idx,value,uid) WHERE value IS NOT NULL;
				CREATE TRIGGER IF NOT EXISTS header_add AFTER INSERT ON header_keys BEGIN
					UPDATE header_indexes SET n=n+1 WHERE id=new.idx; END;
				CREATE TRIGGER IF NOT EXISTS header_remove AFTER DELETE ON header_keys BEGIN
					UPDATE header_indexes SET n=n-1,token=randomblob(16) WHERE id=old.idx; END;
				CREATE TRIGGER IF NOT EXISTS header_delete AFTER DELETE ON entries WHEN old.kind=1 BEGIN
					DELETE FROM header_keys WHERE member=old.key; END;
				CREATE TRIGGER IF NOT EXISTS header_insert BEFORE INSERT ON entries WHEN new.kind=1 BEGIN " + invalidate + @" END;
				CREATE TRIGGER IF NOT EXISTS header_update BEFORE UPDATE ON entries WHEN old.kind=1 BEGIN " + invalidate + " END;";
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Gets the persistent index identity, loss token and number of covered server UIDs.
		/// </summary>
		internal (long Id, Guid Token, int Count) GetHeaderIndex (Guid folder, uint validity, string policy)
		{
			using var cmd = connection.CreateCommand ();

			cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='header_indexes'";
			if (cmd.ExecuteScalar () == null) {
				using var transaction = connection.BeginTransaction ();

				cmd.Transaction = transaction;
				CreateHeaderIndex (cmd);
				transaction.Commit ();
				cmd.Transaction = null;
			}

			cmd.Parameters.AddWithValue ("$folder", folder.ToString ("D"));
			cmd.Parameters.AddWithValue ("$validity", (long) validity);
			cmd.Parameters.AddWithValue ("$policy", policy);
			const string query = "SELECT id,token,n FROM header_indexes WHERE folder=$folder AND validity=$validity AND policy=$policy";

			cmd.CommandText = query;
			using (var reader = cmd.ExecuteReader ()) {
				if (reader.Read ())
					return (reader.GetInt64 (0), new Guid ((byte[]) reader.GetValue (1)), reader.GetInt32 (2));
			}

			cmd.CommandText = @"INSERT OR IGNORE INTO header_indexes(folder,validity,policy,token,n)
				VALUES($folder,$validity,$policy,randomblob(16),0); " + query;
			using var created = cmd.ExecuteReader ();

			created.Read ();
			return (created.GetInt64 (0), new Guid ((byte[]) created.GetValue (1)), created.GetInt32 (2));
		}

		static MimeKit.HeaderList? ReadIndexHeaders (string json, HeaderSet fields)
		{
			using var document = JsonDocument.Parse (json);
			var headers = new MimeKit.HeaderList ();
			int found = 0;

			foreach (var field in document.RootElement.EnumerateObject ()) {
				if (!fields.Contains (field.Name))
					continue;

				found++;
				foreach (var value in field.Value.EnumerateArray ())
					headers.Add (field.Name, value.GetString ()!);
			}

			return found == fields.Count ? headers : null;
		}

		/// <summary>
		/// Projects only unindexed memberships and returns UIDs requiring a header fetch.
		/// </summary>
		internal IList<UniqueId> IndexHeaders (long index, Guid folder, UniqueId[] uids, HeaderSet fields,
			Func<MimeKit.HeaderList, string?> selector, CancellationToken cancellationToken)
		{
			using var transaction = connection.BeginTransaction ();
			using var cmd = connection.CreateCommand ();
			using var insert = connection.CreateCommand ();
			var missing = new List<UniqueId> ();

			cmd.Transaction = insert.Transaction = transaction;
			cmd.CommandText = @"SELECT j.key,p.key,json_extract(e.payload,'$.HeaderValues')
				FROM json_each($uids) j LEFT JOIN page_members p ON p.folder=$folder AND p.uid=j.value
				LEFT JOIN entries e ON e.kind=1 AND e.key=p.key
				WHERE NOT EXISTS (SELECT 1 FROM header_keys WHERE idx=$index AND uid=j.value)";
			cmd.Parameters.AddWithValue ("$uids", "[" + string.Join (",", uids.Select (uid => uid.Id.ToString (CultureInfo.InvariantCulture))) + "]");
			cmd.Parameters.AddWithValue ("$folder", folder.ToString ("D"));
			cmd.Parameters.AddWithValue ("$index", index);

			insert.CommandText = "INSERT INTO header_keys VALUES ($index,$uid,$member,$value)";
			insert.Parameters.AddWithValue ("$index", index);
			var uid = insert.Parameters.Add ("$uid", SqliteType.Integer);
			var member = insert.Parameters.Add ("$member", SqliteType.Text);
			var value = insert.Parameters.Add ("$value", SqliteType.Text);

			using (var rows = cmd.ExecuteReader ()) {
				while (rows.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					var id = uids[rows.GetInt32 (0)];
					if (rows.IsDBNull (2) || ReadIndexHeaders (rows.GetString (2), fields) is not { } headers) {
						missing.Add (id);
						continue;
					}

					uid.Value = (long) id.Id;
					member.Value = rows.GetString (1);
					value.Value = (object?) selector (headers) ?? DBNull.Value;
					insert.ExecuteNonQuery ();
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();
			transaction.Commit ();
			return missing;
		}

		/// <summary>
		/// Reads matching server UIDs without loading their summaries or applying optimistic flags.
		/// </summary>
		internal UniqueId[] FindHeaderKeys (long index, uint validity, string value, CancellationToken cancellationToken)
		{
			using var cmd = connection.CreateCommand ();
			var result = new List<UniqueId> ();

			cmd.CommandText = "SELECT uid FROM header_keys WHERE idx=$index AND value=$value ORDER BY uid";
			cmd.Parameters.AddWithValue ("$index", index);
			cmd.Parameters.AddWithValue ("$value", value);

			using var rows = cmd.ExecuteReader ();
			while (rows.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();
				result.Add (new UniqueId (validity, (uint) rows.GetInt64 (0)));
			}

			return result.ToArray ();
		}

		internal Guid GetEnvelopeCoverageToken (Guid folder)
		{
			using var transaction = connection.BeginTransaction ();
			using var cmd = connection.CreateCommand ();
			cmd.Transaction = transaction;

			// Invalidate in the writer's transaction, including writes by older library versions.
			// REPLACE on page_members can change the UID without a DELETE trigger firing.
			cmd.CommandText = @"CREATE TABLE IF NOT EXISTS envelope_epochs(folder TEXT PRIMARY KEY, token BLOB NOT NULL) WITHOUT ROWID;
				CREATE TRIGGER IF NOT EXISTS envelope_epoch_loss AFTER DELETE ON summary_keys BEGIN
					DELETE FROM envelope_epochs WHERE folder=old.folder; END;
				CREATE TRIGGER IF NOT EXISTS envelope_epoch_remove AFTER DELETE ON page_members BEGIN
					DELETE FROM envelope_epochs WHERE folder=old.folder; END;
				CREATE TRIGGER IF NOT EXISTS envelope_epoch_rebind BEFORE INSERT ON page_members BEGIN
					DELETE FROM envelope_epochs WHERE folder=(SELECT folder FROM page_members WHERE key=new.key
						AND (folder<>new.folder OR uid<>new.uid)); END;
				INSERT OR IGNORE INTO envelope_epochs VALUES ($folder,randomblob(16));";
			cmd.Parameters.AddWithValue ("$folder", folder.ToString ("D"));
			cmd.ExecuteNonQuery ();

			cmd.CommandText = "SELECT token FROM envelope_epochs WHERE folder=$folder";

			var token = new Guid ((byte[]) cmd.ExecuteScalar ()!);

			transaction.Commit ();

			return token;
		}

		void EnsureArrivalIndex (SqliteCommand command)
		{
			command.CommandText = @"SELECT count(*) FROM sqlite_master WHERE (type='table' AND name='arrival_members')
				OR (type='index' AND name='arrival_order') OR (type='trigger' AND name IN ('arrival_insert','arrival_update','arrival_delete'))";

			long artifacts = (long) command.ExecuteScalar ()!;

			if (artifacts == 5)
				return;

			if (artifacts != 0)
				throw new InvalidDataException ("The cached arrival index is incomplete. Preserve this directory for recovery.");

			WithMappedReads (command, cmd => {
				using var transaction = connection.BeginTransaction ();
				cmd.Transaction = transaction;
				CreateArrivalIndex (cmd);
				transaction.Commit ();
			});
		}

		static void WithMappedReads (SqliteCommand command, Action<SqliteCommand> build)
		{
			// A full payload scan otherwise issues a separate file read for every SQLite
			// page. Map the existing file during the one-time build, not for normal use.
			command.CommandText = "PRAGMA mmap_size";

			long previous = Convert.ToInt64 (command.ExecuteScalar ());

			try {
				if (Environment.Is64BitProcess) {
					command.CommandText = "PRAGMA mmap_size=4294967296";
					command.ExecuteNonQuery ();
				}

				build (command);
			} finally {
				command.Transaction = null;
				command.CommandText = "PRAGMA mmap_size=" + previous.ToString (CultureInfo.InvariantCulture);
				command.ExecuteNonQuery ();
			}
		}

		static void CreateArrivalIndex (SqliteCommand command)
		{
			// SQLite rounds fractional seconds. Normalize only the whole seconds to UTC,
			// then append the original ISO fraction so two adjacent ticks remain distinct.
			const string zone = "(CASE WHEN substr(d,-1)='Z' THEN 1 ELSE 6 END)";
			const string insert = @"INSERT OR REPLACE INTO arrival_members(folder,arrival,uid,key,not_deleted)
				SELECT folder,coalesce(datetime(substr(d,1,19)||substr(d,-" + zone + @")),'0001-01-01 00:00:00')
					||coalesce(rtrim(rtrim(substr(d,20,length(d)-19-" + zone + @"),'0'),'.'),''),
					uid,key,not_deleted FROM (SELECT key,json_extract(payload,'$.FolderKey') AS folder,
					json_extract(payload,'$.InternalDate') AS d,coalesce(json_extract(payload,'$.Uid'),0) AS uid,";
			string projection = insert + FormattableString.Invariant ($@"(coalesce(json_extract(payload,'$.Flags'),0) & {(int) MessageFlags.Deleted})=0 AND
					((coalesce(json_extract(payload,'$.Fields'),0) & {(int) MessageSummaryItems.Flags})!=0 OR
					 (coalesce(json_extract(payload,'$.KnownFlags'),0) & {(int) MessageFlags.Deleted})!=0) AS not_deleted
					FROM entries WHERE kind=1 AND json_extract(payload,'$.Envelope') IS NOT NULL");
			string put = projection + " AND key=new.key);";
			const string remove = "DELETE FROM arrival_members WHERE key=old.key;";

			// A separate narrow table avoids SQLite seeking into the large WITHOUT ROWID
			// payload table for every key (even when using an expression index).
			command.CommandText = @"CREATE TABLE arrival_members(folder TEXT NOT NULL,arrival TEXT NOT NULL,uid INTEGER NOT NULL,
					key TEXT PRIMARY KEY,not_deleted INTEGER NOT NULL) WITHOUT ROWID;
				CREATE TRIGGER arrival_insert AFTER INSERT ON entries WHEN new.kind=1 BEGIN
					DELETE FROM arrival_members WHERE key=new.key; " + put + @" END;
				CREATE TRIGGER arrival_delete AFTER DELETE ON entries WHEN old.kind=1 BEGIN " + remove + @" END;
				CREATE TRIGGER arrival_update AFTER UPDATE ON entries WHEN old.kind=1 OR new.kind=1 BEGIN " + remove + put + " END;" +
				projection + "); CREATE INDEX arrival_order ON arrival_members(folder,arrival,uid,key,not_deleted);";
			command.ExecuteNonQuery ();
		}

		internal Dictionary<uint, DateTimeOffset> ReadIndexedInternalDates (Guid folder, uint validity, CancellationToken cancellationToken)
		{
			using var command = connection.CreateCommand ();
			var dates = new Dictionary<uint, DateTimeOffset> ();

			// This is an optimization for a server query, not a reason to build a new index.
			command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='arrival_members'";
			if (command.ExecuteScalar () == null)
				return dates;

			command.CommandText = @"SELECT uid,arrival FROM arrival_members WHERE folder=$folder AND uid>0
				AND arrival>'0001-01-01 00:00:00' AND
				(SELECT json_extract(payload,'$.UidValidity') FROM entries WHERE kind=0 AND key=$key)=$validity";
			command.Parameters.AddWithValue ("$folder", folder.ToString ("D"));
			command.Parameters.AddWithValue ("$key", folder.ToString ("N"));
			command.Parameters.AddWithValue ("$validity", (long) validity);

			using var reader = command.ExecuteReader ();
			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();
				dates.Add ((uint) reader.GetInt64 (0), DateTimeOffset.Parse (reader.GetString (1), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal));
			}

			return dates;
		}

		internal Guid[] GetArrivalKeys (Guid folder, SortOrder order, bool excludeDeleted, Dictionary<Guid, OfflineImapMessage> edits, CancellationToken cancellationToken)
		{
			return ReadArrivalIndex (folder, order, excludeDeleted, edits, "", static (key, _, _) => key, cancellationToken);
		}

		/// <summary>
		/// Reads detached arrival metadata, applying uncommitted flag changes by membership key.
		/// </summary>
		internal (Guid Key, DateTimeOffset? InternalDate, bool? IsDeleted)[] GetArrivals (Guid folder, SortOrder order,
			Dictionary<Guid, OfflineImapMessage> edits, CancellationToken cancellationToken)
		{
			// Only ambiguous index values need a payload lookup: missing dates share the
			// minimum instant, and not_deleted=0 covers both deleted and unknown flags.
			string columns = FormattableString.Invariant ($@",CASE WHEN arrival='0001-01-01 00:00:00' THEN
				(SELECT json_extract(payload,'$.InternalDate') FROM entries WHERE kind=1 AND key=a.key) ELSE arrival END,
				CASE WHEN not_deleted=1 THEN 0 WHEN
				(SELECT json_extract(payload,'$.Flags') FROM entries WHERE kind=1 AND key=a.key) & {(int) MessageFlags.Deleted} THEN 1 END");

			return ReadArrivalIndex (folder, order, false, edits, columns, ReadArrival, cancellationToken);
		}

		static (Guid, DateTimeOffset?, bool?) ReadArrival (Guid key, SqliteDataReader reader, OfflineImapMessage? edit)
		{
			DateTimeOffset? date = reader.IsDBNull (2) ? null : DateTimeOffset.Parse (reader.GetString (2), CultureInfo.InvariantCulture,
				DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
			bool? deleted = edit != null ? edit.IsDeleted : reader.IsDBNull (3) ? null : reader.GetBoolean (3);

			return (key, date, deleted);
		}

		T[] ReadArrivalIndex<T> (Guid folder, SortOrder order, bool excludeDeleted, Dictionary<Guid, OfflineImapMessage> edits,
			string columns, Func<Guid, SqliteDataReader, OfflineImapMessage?, T> project, CancellationToken cancellationToken)
		{
			using var command = connection.CreateCommand ();
			var rows = new List<T> ();

			using var registration = cancellationToken.Register (() => SQLitePCL.raw.sqlite3_interrupt (connection.Handle));

			try {
				cancellationToken.ThrowIfCancellationRequested ();

				EnsureArrivalIndex (command);

				cancellationToken.ThrowIfCancellationRequested ();

				bool projectFlags = edits.Count != 0 && (excludeDeleted || columns.Length != 0);
				command.CommandText = "SELECT key,not_deleted" + columns + " FROM arrival_members a WHERE folder=$folder" + (excludeDeleted && !projectFlags ? " AND not_deleted=1" : "") +
					" ORDER BY arrival" + (order == SortOrder.Descending ? " DESC" : "") + ",uid,key";
				command.Parameters.AddWithValue ("$folder", folder.ToString ("D"));

				using var reader = command.ExecuteReader ();

				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();
					var key = Guid.ParseExact (reader.GetString (0), "N");
					OfflineImapMessage? edit = null;

					if (projectFlags)
						edits.TryGetValue (key, out edit);

					if (!excludeDeleted || !projectFlags || (edit != null ? KnownNotDeleted (edit) : reader.GetBoolean (1)))
						rows.Add (project (key, reader, edit));
				}
			} catch (SqliteException ex) when (ex.SqliteErrorCode == 9 && cancellationToken.IsCancellationRequested) {
				throw new OperationCanceledException ("The cached arrival query was canceled.", ex, cancellationToken);
			}

			return rows.ToArray ();
		}

		static T Read<T> (string json, JsonTypeInfo<T> type) where T : class
		{
			return JsonSerializer.Deserialize (json, type) ?? throw new InvalidDataException ("Invalid offline cache entry.");
		}

		public OfflineImapState Load ()
		{
			var loaded = new Dictionary<(EntryKind Kind, string Key), string> ();
			var state = new OfflineImapState ();

			using var command = connection.CreateCommand ();
			command.CommandText = "SELECT kind,key,payload FROM entries ORDER BY kind,key;";

			using var reader = command.ExecuteReader ();

			while (reader.Read ()) {
				var kind = (EntryKind) reader.GetInt32 (0);
				var key = reader.GetString (1);
				var json = reader.GetString (2);

				switch (kind) {
				case EntryKind.Folder: state.Folders.Add (Read (json, OfflineImapJsonContext.Default.OfflineImapFolder)); break;
				case EntryKind.Message: state.Messages.Add (Read (json, OfflineImapJsonContext.Default.OfflineImapMessage)); break;
				case EntryKind.Operation: state.Operations.Add (Read (json, OfflineImapJsonContext.Default.OfflineImapOperation)); break;
				default: throw new InvalidDataException ("Unknown offline cache entry.");
				}

				if (kind != EntryKind.Operation)
					loaded.Add ((kind, key), json);
			}

			rows = loaded;

			return state;
		}

		public List<OfflineImapOperation> ReadOperations ()
		{
			using var command = connection.CreateCommand ();
			var values = new List<OfflineImapOperation> ();

			journal = ReadJournal (command, values);

			return values;
		}

		static Dictionary<Guid, (string Key, OfflineImapOperation Value)> ReadJournal (SqliteCommand command, List<OfflineImapOperation>? values = null)
		{
			var result = new Dictionary<Guid, (string, OfflineImapOperation)> ();
			command.CommandText = "SELECT key,payload FROM entries WHERE kind=2 ORDER BY key";
			using var reader = command.ExecuteReader ();

			while (reader.Read ()) {
				var op = Read (reader.GetString (1), OfflineImapJsonContext.Default.OfflineImapOperation);

				result.Add (op.Key, (reader.GetString (0), op));
				values?.Add (op.Clone ());
			}

			return result;
		}

		T? FindEntry<T> (EntryKind kind, Guid key, JsonTypeInfo<T> type) where T : class
		{
			using var command = connection.CreateCommand ();
			command.CommandText = "SELECT payload FROM entries WHERE kind=$kind AND key=$key";
			command.Parameters.AddWithValue ("$kind", (int) kind);
			command.Parameters.AddWithValue ("$key", key.ToString ("N"));

			return command.ExecuteScalar () is string json ? Read (json, type) : null;
		}

		public OfflineImapMessage? FindMessage (Guid key)
		{
			return FindEntry (EntryKind.Message, key, OfflineImapJsonContext.Default.OfflineImapMessage);
		}

		public OfflineImapFolder? FindFolder (Guid key)
		{
			return FindEntry (EntryKind.Folder, key, OfflineImapJsonContext.Default.OfflineImapFolder);
		}

		public IList<OfflineImapFolder> GetFolders ()
		{
			using var command = connection.CreateCommand ();
			command.CommandText = "SELECT payload FROM entries WHERE kind=0 ORDER BY key";

			using var reader = command.ExecuteReader ();
			var folders = new List<OfflineImapFolder> ();

			while (reader.Read ())
				folders.Add (Read (reader.GetString (0), OfflineImapJsonContext.Default.OfflineImapFolder));

			return folders;
		}

		static string KeyList (IEnumerable<Guid> keys)
		{
			// Bind one list, independent of SQLite's host parameter limit.
			return "[" + string.Join (",", keys.Select (key => "\"" + key.ToString ("N") + "\"")) + "]";
		}

		void LoadEntries<T> (EntryKind kind, HashSet<Guid> keys, JsonTypeInfo<T> type, List<T> entries) where T : class
		{
			keys.Remove (Guid.Empty);

			if (keys.Count == 0)
				return;

			using var command = connection.CreateCommand ();
			command.CommandText = "SELECT payload FROM entries WHERE kind=$kind AND key IN (SELECT value FROM json_each($keys))";
			command.Parameters.AddWithValue ("$kind", (int) kind);
			command.Parameters.AddWithValue ("$keys", KeyList (keys));

			using var reader = command.ExecuteReader ();

			while (reader.Read ())
				entries.Add (Read (reader.GetString (0), type));
		}

		public OfflineImapState LoadJournalScope (IEnumerable<OfflineImapOperation> operations, IEnumerable<Guid> messageKeys, IEnumerable<Guid> folderKeys)
		{
			var state = new OfflineImapState ();
			var messages = new HashSet<Guid> (messageKeys);
			var folders = new HashSet<Guid> (folderKeys);

			foreach (var op in operations) {
				state.Operations.Add (op);
				messages.Add (op.MessageKey);
				folders.Add (op.FolderKey);
				folders.Add (op.DestinationKey);
			}

			LoadEntries (EntryKind.Message, messages, OfflineImapJsonContext.Default.OfflineImapMessage, state.Messages);

			foreach (var message in state.Messages)
				folders.Add (message.FolderKey);

			LoadEntries (EntryKind.Folder, folders, OfflineImapJsonContext.Default.OfflineImapFolder, state.Folders);

			using var command = connection.CreateCommand ();
			state.Folders.AddRange (FindFolderNeighbors (command, state));

			return state;
		}

		static void IncludeFolderNeighbors (SqliteCommand command, string path, char? separator, HashSet<(string Path, char? Separator)> queried,
			HashSet<Guid> loaded, List<OfflineImapFolder> neighbors, OfflineImapState view)
		{
			if (!queried.Add ((path, separator)))
				return;

			const string byName = "SELECT key,payload FROM entries INDEXED BY folder_names WHERE kind=0 AND ";
			command.CommandText = byName + FolderName + "=hex($name)";
			command.Parameters.AddWithValue ("$name", path);

			if (separator.HasValue) {
				// Hex has only 0..9,A..F digits. These bounds select the literal encoded
				// prefix, including the separator, without LIKE wildcards or case folding.
				command.CommandText += " UNION ALL " + byName +
					FolderName + ">=hex($prefix) AND " + FolderName + "<(hex($prefix)||'G')";
				command.Parameters.AddWithValue ("$prefix", path + separator.Value);
			}

			using (var reader = command.ExecuteReader ()) {
				while (reader.Read ()) {
					if (!loaded.Add (Guid.ParseExact (reader.GetString (0), "N")))
						continue;

					// Every earlier rename loaded its entire source. A previously unseen
					// row therefore still has its baseline name in the projected namespace.
					var folder = Read (reader.GetString (1), OfflineImapJsonContext.Default.OfflineImapFolder);

					neighbors.Add (folder);
					view.Folders.Add (folder.Clone ());
				}
			}

			command.Parameters.Clear ();
		}

		static List<OfflineImapFolder> FindFolderNeighbors (SqliteCommand command, OfflineImapState state)
		{
			int last = state.Operations.FindLastIndex (op => op.Kind is OfflineImapOperationKind.Create or OfflineImapOperationKind.Rename);
			var neighbors = new List<OfflineImapFolder> ();

			if (last == -1)
				return neighbors;

			var loaded = new HashSet<Guid> (state.Folders.Select (folder => folder.Key));
			var queried = new HashSet<(string Path, char? Separator)> ();
			var view = new OfflineImapState {
				Folders = state.Folders.Select (folder => folder.Clone ()).ToList (),
				Messages = state.Messages.Select (message => message.Clone ()).ToList ()
			};

			bool projecting = true;

			for (int i = 0; i <= last; i++) {
				var op = state.Operations[i];

				if (op.Kind is OfflineImapOperationKind.Create or OfflineImapOperationKind.Rename) {
					var folder = view.Folders.Find (f => f.Key == op.FolderKey);

					if (op.Kind == OfflineImapOperationKind.Create && (folder != null || op.FolderKey == Guid.Empty)) {
						var parent = folder?.FullName ?? "";

						IncludeFolderNeighbors (command, parent.Length == 0 ? op.Name : parent + op.Separator + op.Name, null, queried, loaded, neighbors, view);
					} else if (op.Kind == OfflineImapOperationKind.Rename && folder != null) {
						var name = folder.FullName;

						IncludeFolderNeighbors (command, name, op.Separator, queried, loaded, neighbors, view);
						IncludeFolderNeighbors (command, name.Substring (0, name.LastIndexOf (op.Separator) + 1) + op.Name, op.Separator, queried, loaded, neighbors, view);
					}
				}

				// Follow the real projection, including identity checks, encoded-name guards
				// and its first conflict. Enqueue still checks an incoming name at that point.
				if (projecting && i != last) {
					view.Operations.Clear ();
					view.Operations.Add (op);
					projecting = OfflineImapAccount.ApplyPending (view);
				}
			}

			return neighbors;
		}

		public IList<OfflineImapMessageSummary> GetPage (Guid folderKey, int offset, int count, SortOrder order, Guid? anchor,
			Dictionary<Guid, OfflineImapMessage> edits)
		{
			var folder = FindFolder (folderKey) ?? throw new KeyNotFoundException ("Unknown mailbox.");

			return GetPage (folderKey, offset, count, order, anchor, folder, edits, Array.Empty<Guid> (), Array.Empty<OfflineImapMessage> ());
		}

		static void AddPageItem (List<OfflineImapMessageSummary> page, OfflineImapMessage item, uint validity, bool reverse, ref long index)
		{
			page.Add (new OfflineImapMessageSummary (item, validity, checked ((int) index)));
			index += reverse ? -1 : 1;
		}

		static void AddPendingPageItem (List<OfflineImapMessageSummary> page, OfflineImapMessage item, IReadOnlyDictionary<Guid, OfflineImapMessage> edits,
			uint validity, bool reverse, ref long index)
		{
			AddPageItem (page, edits.TryGetValue (item.Key, out var updated) ? updated : item, validity, reverse, ref index);
		}

		public IList<OfflineImapMessageSummary> GetPage (Guid folderKey, int offset, int count, SortOrder order, Guid? anchor,
			OfflineImapFolder projectedFolder, IReadOnlyDictionary<Guid, OfflineImapMessage> edits, IEnumerable<Guid> hiddenKeys,
			IEnumerable<OfflineImapMessage> pendingRows)
		{
			using var command = connection.CreateCommand ();
			var hidden = new HashSet<Guid> (hiddenKeys);
			var pending = pendingRows.Where (offlineMessage => offlineMessage.FolderKey == folderKey && !hidden.Contains (offlineMessage.Key)).ToList ();
			var members = Members;

			command.Parameters.AddWithValue ("$folder", folderKey.ToString ("D"));

			if (hidden.Count != 0) {
				members += " AND key NOT IN (SELECT value FROM json_each($hidden))";
				command.Parameters.AddWithValue ("$hidden", KeyList (hidden));
			}

			bool reverse = order == SortOrder.Descending;
			long baseCount = 0, start = offset;

			// Ascending mailbox order is the visible SQLite rows in UID order, then
			// UID-less results in journal order. Anchors and offsets must use this
			// combined sequence, even when a page straddles the boundary.
			if (reverse || pending.Count != 0) {
				command.CommandText = "SELECT count(*)" + members;
				baseCount = (long) command.ExecuteScalar ()!;
			}

			if (anchor.HasValue) {
				int i = pending.FindIndex (m => m.Key == anchor.Value);

				if (i >= 0) {
					start += reverse ? pending.Count - 1 - i : baseCount + i;
				} else {
					command.Parameters.AddWithValue ("$key", anchor.Value.ToString ("N"));
					command.CommandText = "SELECT uid" + members + " AND key=$key";

					if (command.ExecuteScalar () is long uid) {
						command.Parameters.AddWithValue ("$uid", uid);
						command.CommandText = "SELECT count(*)" + members + " AND (uid,key)" + (reverse ? ">" : "<") + "($uid,$key)";
						start += (long) command.ExecuteScalar ()! + (reverse ? pending.Count : 0);
					} else {
						start = 0;
					}
				}
			}

			start = Math.Max (0, start);

			// Offset follows the requested direction; the summary's Index is always
			// its zero-based position in ascending mailbox order.
			long index = reverse ? baseCount + pending.Count - 1 - start : start;
			var page = new List<OfflineImapMessageSummary> ();

			if (reverse) {
				for (long i = pending.Count - 1 - start; i >= 0 && page.Count < count; i--)
					AddPendingPageItem (page, pending[(int) i], edits, projectedFolder.UidValidity, reverse, ref index);
			}

			if (page.Count < count && (reverse || pending.Count == 0 || start < baseCount)) {
				command.CommandText = "SELECT key,(SELECT payload FROM entries WHERE kind=1 AND entries.key=page_members.key)" +
					members + " ORDER BY uid" + (reverse ? " DESC,key DESC" : ",key") + " LIMIT $count OFFSET $start";
				command.Parameters.AddWithValue ("$count", count - page.Count);
				command.Parameters.AddWithValue ("$start", reverse ? Math.Max (0, start - pending.Count) : start);

				using var reader = command.ExecuteReader ();

				while (reader.Read ()) {
					if (!edits.TryGetValue (Guid.ParseExact (reader.GetString (0), "N"), out var item))
						item = Read (reader.GetString (1), OfflineImapJsonContext.Default.OfflineImapMessage);

					AddPageItem (page, item, projectedFolder.UidValidity, reverse, ref index);
				}
			}

			if (!reverse) {
				for (long i = Math.Max (0, start - baseCount); i < pending.Count && page.Count < count; i++)
					AddPendingPageItem (page, pending[(int) i], edits, projectedFolder.UidValidity, reverse, ref index);
			}

			return page;
		}

		public Guid? FindMembershipFolder (Guid key)
		{
			using var command = connection.CreateCommand ();
			command.CommandText = "SELECT folder FROM page_members WHERE key=$key";
			command.Parameters.AddWithValue ("$key", key.ToString ("N"));
			return command.ExecuteScalar () is string folder ? Guid.Parse (folder) : (Guid?) null;
		}

		/// <summary>
		/// Enumerates a consistent mailbox snapshot, applying journal edits before matching.
		/// </summary>
		/// <remarks>
		/// Projected rows are valid only until the enumerator advances. Missing projections
		/// are filled in independent transactions; cancellation retains committed batches.
		/// A known envelope can rule out a row, but the caller must still count it for progress.
		/// </remarks>
		internal IEnumerable<SearchRow> ReadSearchRows (Guid folderKey, Dictionary<Guid, OfflineImapMessage> edits,
			HashSet<Guid> hidden, bool projected, CancellationToken cancellationToken, bool filenames, SearchQuery? query)
		{
			// A separate WAL reader keeps one snapshot across batches without
			// monopolizing the account connection while searching MIME content.
			using var db = new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = connection.DataSource, Mode = SqliteOpenMode.ReadOnly, Pooling = false
			}.ToString ());

			db.Open ();

			using var transaction = db.BeginTransaction (deferred: true);
			using var command = db.CreateCommand ();

			var filter = hasSearchTrigrams && query != null ? EnvelopeFilter (query) : null;
			var fields = filenames ? "s.filenames" : "s.envelope,s.subject,s.author,s.recipient,s.cc,s.bcc,s.sent";
			const string join = " FROM page_members p LEFT JOIN search_values s ON s.key=p.key AND s.folder=p.folder AND s.uid=p.uid";
			const string payload = "(SELECT payload FROM entries WHERE kind=1 AND key=p.key)";
			const string excluded = "s.envelope IS 1 AND s.id NOT IN (SELECT rowid FROM search_trigrams WHERE search_trigrams MATCH $match)";

			command.Transaction = transaction;

			if (projected) {
				command.CommandText = "SELECT p.uid,p.key,CASE WHEN s.key IS NULL THEN " + payload + " END,s.flags,s.known," +
					fields + (filter == null ? string.Empty : "," + excluded) + join;
			} else if (filter != null) {
				command.CommandText = "SELECT p.uid,p.key,CASE WHEN " + excluded + " THEN NULL ELSE " + payload + " END,s.key" + join;
			} else {
				command.CommandText = "SELECT p.uid,p.key," + payload + " FROM page_members p";
			}

			command.CommandText += " WHERE p.folder=$folder ORDER BY p.uid,p.key";
			command.Parameters.AddWithValue ("$folder", folderKey.ToString ("D"));

			if (filter != null)
				command.Parameters.AddWithValue ("$match", filter);

			using var reader = command.ExecuteReader ();
			using var writer = new SqliteConnection (connection.ConnectionString);
			var missing = new List<(string, SearchRow)> ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var id = Guid.ParseExact (reader.GetString (1), "N");

				if (hidden.Contains (id))
					continue;

				if (edits.TryGetValue (id, out var edit)) {
					yield return new SearchRow (edit.Clone ());
				} else if (filter != null && (projected ? reader.GetBoolean (12) : reader.IsDBNull (2))) {
					yield return new SearchRow (id, reader.GetInt64 (0));
				} else if (projected && !reader.IsDBNull (3)) {
					yield return new SearchRow (reader, id, reader.GetInt64 (0));
				} else {
					var json = reader.GetString (2);
					var row = new SearchRow (Read (json, OfflineImapJsonContext.Default.OfflineImapMessage));

					yield return row;

					if (!projected && (filter == null || !reader.IsDBNull (3)))
						continue;

					if (writer.State != System.Data.ConnectionState.Open)
						writer.Open ();

					missing.Add ((json, row));

					if (missing.Count == 1024)
						BackfillSearchValues (writer, missing, cancellationToken);
				}
			}

			if (missing.Count != 0)
				BackfillSearchValues (writer, missing, cancellationToken);
		}

		public Dictionary<uint, OfflineImapMessage> GetPageMessages (Guid folderKey, IList<UniqueId> page)
		{
			using var command = connection.CreateCommand ();
			command.CommandText = "SELECT payload FROM entries WHERE kind=1 AND key IN (SELECT key" + Members + " AND uid=$uid)";
			command.Parameters.AddWithValue ("$folder", folderKey.ToString ("D"));

			var uid = command.Parameters.Add ("$uid", SqliteType.Integer);
			var messages = new Dictionary<uint, OfflineImapMessage> ();

			foreach (var id in page) {
				uid.Value = (long) id.Id;

				using var reader = command.ExecuteReader ();

				while (reader.Read ())
					messages.Add (id.Id, Read (reader.GetString (0), OfflineImapJsonContext.Default.OfflineImapMessage));
			}

			return messages;
		}

		/// <summary>
		/// Resolve a bounded UID batch against the membership index without deserializing message payloads.
		/// </summary>
		internal Dictionary<uint, Guid> GetMembershipKeys (Guid folderKey, UniqueId[] uids)
		{
			using var command = connection.CreateCommand ();
			var keys = new Dictionary<uint, Guid> ();

			command.CommandText = @"SELECT p.uid,p.key FROM json_each($uids) AS j CROSS JOIN page_members AS p
				WHERE p.folder=$folder AND p.uid=j.value";
			command.Parameters.AddWithValue ("$folder", folderKey.ToString ("D"));
			command.Parameters.AddWithValue ("$uids", "[" + string.Join (",", uids.Select (uid => uid.Id.ToString (CultureInfo.InvariantCulture))) + "]");

			using var reader = command.ExecuteReader ();

			while (reader.Read ())
				keys[(uint) reader.GetInt64 (0)] = Guid.Parse (reader.GetString (1));

			return keys;
		}

		internal List<UniqueId> GetMissingEnvelopeUids (Guid folderKey, UniqueId[] uids, CancellationToken cancellationToken)
		{
			using var command = connection.CreateCommand ();

			command.CommandText = @"SELECT j.key FROM json_each($uids) AS j WHERE NOT EXISTS
				(SELECT 1 FROM page_members AS p JOIN summary_keys AS s ON s.key=p.key
				 WHERE p.folder=$folder AND p.uid=j.value) ORDER BY j.key";
			command.Parameters.AddWithValue ("$folder", folderKey.ToString ("D"));

			var batch = command.Parameters.Add ("$uids", SqliteType.Text);
			var missing = new List<UniqueId> ();
			var json = new System.Text.StringBuilder ();

			for (int start = 0; start < uids.Length;) {
				cancellationToken.ThrowIfCancellationRequested ();

				int count = Math.Min (OfflineImapAccount.SummaryFetchBatchSize, uids.Length - start);

				json.Clear ().Append ('[');

				for (int i = 0; i < count; i++) {
					if (i > 0)
						json.Append (',');

					json.Append (uids[start + i].Id);
				}

				batch.Value = json.Append (']').ToString ();

				using var reader = command.ExecuteReader ();

				while (reader.Read ())
					missing.Add (uids[start + reader.GetInt32 (0)]);

				start += count;
			}

			return missing;
		}

		public bool CompareMembership (Guid folder, IList<UniqueId> live, UniqueIdSet arrivals, UniqueIdSet removed, CancellationToken cancellationToken)
		{
			using var command = connection.CreateCommand ();
			command.CommandText = "SELECT uid" + Members + " ORDER BY uid";
			command.Parameters.AddWithValue ("$folder", folder.ToString ("D"));

			using var reader = command.ExecuteReader ();
			using var server = live.GetEnumerator ();
			bool local = reader.Read (), remote = server.MoveNext ();

			while (local || remote) {
				cancellationToken.ThrowIfCancellationRequested ();

				long cached = local ? reader.GetInt64 (0) : long.MaxValue;
				long uid = remote ? server.Current.Id : long.MaxValue;

				if (cached > uint.MaxValue && local)
					return false;

				if (uid < cached)
					arrivals.Add (server.Current);

				if (cached < uid)
					removed.Add (new UniqueId ((uint) cached));

				if (cached <= uid)
					local = reader.Read ();

				if (uid <= cached)
					remote = server.MoveNext ();
			}

			return true;
		}

		public void BeginDelta ()
		{
			using var command = connection.CreateCommand ();
			command.CommandText = "CREATE TEMP TABLE delta(key TEXT PRIMARY KEY,payload TEXT NOT NULL,original TEXT) WITHOUT ROWID";
			command.ExecuteNonQuery ();
		}

		public void EndDelta ()
		{
			using var command = connection.CreateCommand ();
			command.CommandText = "DROP TABLE temp.delta";
			command.ExecuteNonQuery ();
		}

		public void SuspendDelta (Guid id)
		{
			using var command = connection.CreateCommand ();
			command.CommandText = $"ALTER TABLE temp.delta RENAME TO saved_{id:N}";
			command.ExecuteNonQuery ();
		}

		public void DropSuspendedDelta (Guid id)
		{
			using var command = connection.CreateCommand ();
			command.CommandText = $"DROP TABLE temp.saved_{id:N}";
			command.ExecuteNonQuery ();
		}

		public UniqueIdSet RestoreDelta (Guid id, IList<UniqueId> changed, UniqueIdSet arrivals, CancellationToken cancellationToken)
		{
			var reused = new UniqueIdSet (SortOrder.Ascending);
			using var command = connection.CreateCommand ();

			// A foreground page may already have updated the row. Never overwrite its new summary.
			command.CommandText = $"SELECT s.key,s.payload,json_extract(s.payload,'$.Uid'),s.original IS NULL FROM temp.saved_{id:N} s " +
				"LEFT JOIN entries e ON e.kind=1 AND e.key=s.key WHERE e.payload IS s.original";

			using var insert = connection.CreateCommand ();
			insert.CommandText = "INSERT INTO temp.delta VALUES ($key,$payload,(SELECT payload FROM entries WHERE kind=1 AND key=$key))";

			var key = insert.Parameters.Add ("$key", SqliteType.Text);
			var payload = insert.Parameters.Add ("$payload", SqliteType.Text);
			using var transaction = connection.BeginTransaction ();

			command.Transaction = insert.Transaction = transaction;

			using (var reader = command.ExecuteReader ()) {
				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();

					var uid = new UniqueId ((uint) reader.GetInt64 (2));
					bool isNew = reader.GetBoolean (3);

					if (isNew != arrivals.Contains (uid) || (!isNew && !changed.Contains (uid)))
						continue;

					key.Value = reader.GetString (0);
					payload.Value = reader.GetString (1);
					insert.ExecuteNonQuery ();
					reused.Add (uid);
				}
			}

			transaction.Commit ();

			return reused;
		}

		static void WriteMessages (SqliteCommand command, IEnumerable<OfflineImapMessage> messages, CancellationToken cancellationToken, bool staging = false)
		{
			using var index = staging ? null : SearchWriter (command.Transaction!);
			var key = command.Parameters.Add ("$key", SqliteType.Text);
			var payload = command.Parameters.Add ("$payload", SqliteType.Text);

			foreach (var message in messages) {
				cancellationToken.ThrowIfCancellationRequested ();

				key.Value = message.Key.ToString ("N");
				payload.Value = JsonSerializer.Serialize (message, OfflineImapJsonContext.Default.OfflineImapMessage);

				if (command.ExecuteNonQuery () != 0 && index != null)
					WriteSearchValues (index, new SearchRow (message));
			}
		}

		public void StageMessages (IEnumerable<OfflineImapMessage> messages, CancellationToken cancellationToken)
		{
			using var transaction = connection.BeginTransaction ();
			using var command = connection.CreateCommand ();

			command.Transaction = transaction;
			command.CommandText = "INSERT INTO temp.delta VALUES ($key,$payload,(SELECT payload FROM entries WHERE kind=1 AND key=$key))";

			WriteMessages (command, messages, cancellationToken, staging: true);
			transaction.Commit ();
		}

		static void WriteFolder (SqliteCommand command, OfflineImapFolder folder)
		{
			command.CommandText = "INSERT OR REPLACE INTO entries VALUES (0,$key,$payload)";
			command.Parameters.AddWithValue ("$key", folder.Key.ToString ("N"));
			command.Parameters.AddWithValue ("$payload", JsonSerializer.Serialize (folder, OfflineImapJsonContext.Default.OfflineImapFolder));
			command.ExecuteNonQuery ();
			command.Parameters.Clear ();
		}

		public void SaveFolders (List<OfflineImapFolder> folders, CancellationToken cancellationToken)
		{
			using var transaction = connection.BeginTransaction ();
			using var command = connection.CreateCommand ();

			command.Transaction = transaction;

			foreach (var folder in folders) {
				cancellationToken.ThrowIfCancellationRequested ();
				WriteFolder (command, folder);
			}

			transaction.Commit ();
		}

		public void SaveDiscoveredFolders (List<OfflineImapFolder> folders, Guid[] oldKeys, HashSet<Guid> present, HashSet<Guid> selectable, CancellationToken cancellationToken)
		{
			using var transaction = connection.BeginTransaction ();
			using var command = connection.CreateCommand ();

			command.Transaction = transaction;

			foreach (var key in oldKeys) {
				if (selectable.Contains (key))
					continue;

				command.CommandText = "DELETE FROM entries WHERE kind=1 AND key IN (SELECT key" + Members + " LIMIT 256)";
				command.Parameters.AddWithValue ("$folder", key.ToString ("D"));

				do {
					cancellationToken.ThrowIfCancellationRequested ();
				} while (command.ExecuteNonQuery () > 0);

				command.Parameters.Clear ();

				if (!present.Contains (key)) {
					command.CommandText = "DELETE FROM entries WHERE kind=0 AND key=$key";
					command.Parameters.AddWithValue ("$key", key.ToString ("N"));
					command.ExecuteNonQuery ();
					command.Parameters.Clear ();
				}
			}

			foreach (var folder in folders) {
				cancellationToken.ThrowIfCancellationRequested ();
				WriteFolder (command, folder);
			}

			cancellationToken.ThrowIfCancellationRequested ();
			transaction.Commit ();
			rows = null;
		}

		public void CommitDelta (OfflineImapFolder folder, UniqueIdSet removed, CancellationToken cancellationToken, bool applyStaged = true)
		{
			using var transaction = connection.BeginTransaction ();
			using var command = connection.CreateCommand ();

			command.Transaction = transaction;

			WriteFolder (command, folder);

			if (removed.Count > 0) {
				command.CommandText = "DELETE FROM entries WHERE kind=1 AND key IN (SELECT key" + Members + " AND uid=$uid)";
				command.Parameters.AddWithValue ("$folder", folder.Key.ToString ("D"));

				var uid = command.Parameters.Add ("$uid", SqliteType.Integer);

				foreach (var id in removed) {
					cancellationToken.ThrowIfCancellationRequested ();
					uid.Value = (long) id.Id;
					command.ExecuteNonQuery ();
				}

				command.Parameters.Clear ();
			}

			if (applyStaged) {
				command.CommandText = "INSERT OR REPLACE INTO entries SELECT 1,key,payload FROM temp.delta";
				command.ExecuteNonQuery ();

				using var index = SearchWriter (transaction);
				command.CommandText = "SELECT payload FROM temp.delta";
				using var reader = command.ExecuteReader ();

				while (reader.Read ()) {
					cancellationToken.ThrowIfCancellationRequested ();
					WriteSearchValues (index, new SearchRow (Read (reader.GetString (0), OfflineImapJsonContext.Default.OfflineImapMessage)));
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();

			transaction.Commit ();
			rows = null;
		}

		/// <summary>
		/// Append a bounded page of server UIDs from the membership index without reading message payloads.
		/// </summary>
		internal int ReadServerUids (Guid folder, uint validity, ref uint after, UniqueIdSet ids, int limit, CancellationToken cancellationToken)
		{
			using var command = connection.CreateCommand ();
			command.CommandText = "SELECT uid" + Members + " AND uid>$after AND uid<=4294967295 ORDER BY uid LIMIT $limit";
			command.Parameters.AddWithValue ("$folder", folder.ToString ("D"));
			command.Parameters.AddWithValue ("$after", (long) after);
			command.Parameters.AddWithValue ("$limit", limit);

			using var reader = command.ExecuteReader ();
			int count = 0;

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				after = (uint) reader.GetInt64 (0);
				ids.Add (new UniqueId (validity, after));
				count++;
			}

			return count;
		}

		/// <summary>
		/// Read the persisted server memberships of one folder, excluding local-only rows.
		/// </summary>
		internal List<OfflineImapMessage> ReadServerMessages (Guid folder, CancellationToken cancellationToken)
		{
			using var command = connection.CreateCommand ();
			var messages = new List<OfflineImapMessage> ();

			command.CommandText = "SELECT (SELECT payload FROM entries WHERE kind=1 AND entries.key=page_members.key)" + Members + " AND uid <= 4294967295 ORDER BY uid,key";
			command.Parameters.AddWithValue ("$folder", folder.ToString ("D"));

			using var reader = command.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();
				messages.Add (Read (reader.GetString (0), OfflineImapJsonContext.Default.OfflineImapMessage));
			}

			return messages;
		}

		/// <summary>
		/// Commit reconciled server memberships and their folder checkpoint in one transaction.
		/// </summary>
		internal void SaveFolderRefresh (OfflineImapFolder folder, List<OfflineImapMessage> previous, ICollection<OfflineImapMessage> messages, CancellationToken cancellationToken)
		{
			using var transaction = connection.BeginTransaction ();
			using var command = connection.CreateCommand ();
			var retained = new HashSet<Guid> ();

			command.Transaction = transaction;
			WriteFolder (command, folder);

			foreach (var message in messages) {
				cancellationToken.ThrowIfCancellationRequested ();
				retained.Add (message.Key);
			}

			command.CommandText = "DELETE FROM entries WHERE kind=1 AND key=$key";
			var key = command.Parameters.Add ("$key", SqliteType.Text);

			foreach (var message in previous) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!retained.Contains (message.Key)) {
					key.Value = message.Key.ToString ("N");
					command.ExecuteNonQuery ();
				}
			}

			command.Parameters.Clear ();
			command.CommandText = "INSERT INTO entries VALUES (1,$key,$payload) ON CONFLICT(kind,key) DO UPDATE SET payload=excluded.payload WHERE entries.payload<>excluded.payload";
			WriteMessages (command, messages, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			transaction.Commit ();
			rows = null;
		}

		public void SavePage (OfflineImapFolder folder, IEnumerable<OfflineImapMessage> messages, CancellationToken cancellationToken)
		{
			using var transaction = connection.BeginTransaction ();
			using var command = connection.CreateCommand ();

			command.Transaction = transaction;

			WriteFolder (command, folder);

			command.CommandText = "INSERT OR REPLACE INTO entries VALUES (1,$key,$payload)";
			WriteMessages (command, messages, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			transaction.Commit ();
			rows = null;
		}

		static Dictionary<(EntryKind Kind, string Key), string> BaselineRows (OfflineImapState state)
		{
			var values = new Dictionary<(EntryKind Kind, string Key), string> ();

			foreach (var folder in state.Folders)
				values.Add ((EntryKind.Folder, folder.Key.ToString ("N")), JsonSerializer.Serialize (folder, OfflineImapJsonContext.Default.OfflineImapFolder));

			foreach (var message in state.Messages)
				values.Add ((EntryKind.Message, message.Key.ToString ("N")), JsonSerializer.Serialize (message, OfflineImapJsonContext.Default.OfflineImapMessage));

			return values;
		}

		internal sealed class JournalChanges
		{
			public readonly List<OfflineImapMessage> Messages = new List<OfflineImapMessage> ();
			public readonly List<OfflineImapFolder> Folders = new List<OfflineImapFolder> ();
			public Guid RemovedFolder, RemovedMessage;

			public JournalChanges ()
			{
			}
		}

		static void WriteJournalChanges (SqliteCommand command, JournalChanges changes)
		{
			if (changes.RemovedFolder != Guid.Empty) {
				// Memberships outside the journal scope must also go with the folder.
				command.CommandText = "DELETE FROM entries WHERE kind=1 AND key IN (SELECT key" + Members + "); DELETE FROM entries WHERE kind=0 AND key=$key";
				command.Parameters.AddWithValue ("$folder", changes.RemovedFolder.ToString ("D"));
				command.Parameters.AddWithValue ("$key", changes.RemovedFolder.ToString ("N"));
				command.ExecuteNonQuery ();
				command.Parameters.Clear ();
			}

			if (changes.RemovedMessage != Guid.Empty) {
				command.CommandText = "DELETE FROM entries WHERE kind=1 AND key=$key";
				command.Parameters.AddWithValue ("$key", changes.RemovedMessage.ToString ("N"));
				command.ExecuteNonQuery ();
				command.Parameters.Clear ();
			}

			foreach (var folder in changes.Folders)
				WriteFolder (command, folder);

			if (changes.Messages.Count > 0) {
				command.CommandText = "INSERT OR REPLACE INTO entries VALUES (1,$key,$payload)";
				WriteMessages (command, changes.Messages, CancellationToken.None);
				command.Parameters.Clear ();
			}
		}

		public void SaveJournalScope (OfflineImapState after, JournalChanges? changes = null)
		{
			using var transaction = connection.BeginTransaction ();
			using var command = connection.CreateCommand ();

			command.Transaction = transaction;

			if (changes != null)
				WriteJournalChanges (command, changes);

			var saved = WriteJournal (command, after.Operations);

			// Dropping a blocked head can expose paths not reachable in the old projection.
			var neighbors = FindFolderNeighbors (command, after);

			transaction.Commit ();

			journal = saved;
			after.Folders.AddRange (neighbors);
			rows = null;
		}

		public void SaveOperations (int first, List<OfflineImapOperation> operations)
		{
			using var transaction = connection.BeginTransaction ();
			using var command = connection.CreateCommand ();

			command.Transaction = transaction;

			var saved = WriteJournal (command, operations, first);

			transaction.Commit ();
			journal = saved;
		}

		static bool SameOperation (OfflineImapOperation a, OfflineImapOperation b)
		{
			// WriteJournal has already matched the stable operation key. Compare the
			// persisted fields to avoid rewriting the unchanged suffix when the head drains.
			return a.Kind == b.Kind && a.Status == b.Status && a.Error == b.Error && a.FolderKey == b.FolderKey &&
				a.ExpectedValidity == b.ExpectedValidity && a.ExpectedFolderId == b.ExpectedFolderId && a.DestinationKey == b.DestinationKey &&
				a.DestinationValidity == b.DestinationValidity && a.DestinationId == b.DestinationId && a.MessageKey == b.MessageKey &&
				a.ExpectedUid == b.ExpectedUid && a.UnchangedSince == b.UnchangedSince && a.ResultKey == b.ResultKey &&
				a.CreatedEncodedName == b.CreatedEncodedName && a.CreatedUtf8MailboxNames == b.CreatedUtf8MailboxNames &&
				a.Flags == b.Flags && a.Name == b.Name && a.Separator == b.Separator && a.Keywords.SequenceEqual (b.Keywords);
		}

		Dictionary<Guid, (string Key, OfflineImapOperation Value)> WriteJournal (SqliteCommand command, IList<OfflineImapOperation> operations, int first = 0)
		{
			var next = new Dictionary<Guid, (string Key, OfflineImapOperation Value)> (operations.Count);
			var previous = journal ?? ReadJournal (command);
			long position = -1;

			for (int i = 0; i < operations.Count; i++) {
				var op = operations[i];
				bool exists = previous.TryGetValue (op.Key, out var old);

				// Preserve existing positions while leaving enough room for the rest of the
				// FIFO in the legacy ten-digit format. Missing rows may occupy gaps.
				if (exists && old.Key.Length == 10 && long.TryParse (old.Key, NumberStyles.None, CultureInfo.InvariantCulture, out long n) &&
					n > position && n <= 9999999999L - (operations.Count - 1 - i))
					position = n;
				else
					position++;

				var key = position.ToString ("D10", CultureInfo.InvariantCulture);

				if (exists && old.Key == key && (i < first || SameOperation (old.Value, op)))
					next.Add (op.Key, old);
				else
					next.Add (op.Key, (key, op.Clone ()));
			}

			command.CommandText = "DELETE FROM entries WHERE kind=2 AND key=$key";

			var dbKey = command.Parameters.Add ("$key", SqliteType.Text);

			foreach (var pair in previous) {
				if (!next.TryGetValue (pair.Key, out var row) || row.Key != pair.Value.Key) {
					dbKey.Value = pair.Value.Key;
					command.ExecuteNonQuery ();
				}
			}

			command.CommandText = "INSERT OR REPLACE INTO entries VALUES (2,$key,$payload)";

			var payload = command.Parameters.Add ("$payload", SqliteType.Text);

			foreach (var pair in next) {
				if (!previous.TryGetValue (pair.Key, out var old) || old.Value != pair.Value.Value) {
					dbKey.Value = pair.Value.Key;
					payload.Value = JsonSerializer.Serialize (pair.Value.Value, OfflineImapJsonContext.Default.OfflineImapOperation);
					command.ExecuteNonQuery ();
				}
			}

			command.Parameters.Clear ();
			return next;
		}

		static void WriteDiff (SqliteCommand command, Dictionary<(EntryKind Kind, string Key), string> previous,
			Dictionary<(EntryKind Kind, string Key), string> next)
		{
			using var index = SearchWriter (command.Transaction!);
			var kind = command.Parameters.Add ("$kind", SqliteType.Integer);
			var key = command.Parameters.Add ("$key", SqliteType.Text);

			command.CommandText = "DELETE FROM entries WHERE kind=$kind AND key=$key";

			foreach (var row in previous.Keys) {
				if (!next.ContainsKey (row)) {
					kind.Value = (int) row.Kind;
					key.Value = row.Key;
					command.ExecuteNonQuery ();
				}
			}

			command.CommandText = "INSERT OR REPLACE INTO entries(kind,key,payload) VALUES ($kind,$key,$payload)";

			var payload = command.Parameters.Add ("$payload", SqliteType.Text);

			foreach (var row in next) {
				if (!previous.TryGetValue (row.Key, out var value) || value != row.Value) {
					kind.Value = (int) row.Key.Kind;
					key.Value = row.Key.Key;
					payload.Value = row.Value;
					command.ExecuteNonQuery ();

					if (row.Key.Kind == EntryKind.Message)
						WriteSearchValues (index, new SearchRow (Read (row.Value, OfflineImapJsonContext.Default.OfflineImapMessage)));
				}
			}

			command.Parameters.Clear ();
		}

		public void Save (OfflineImapState state)
		{
			using var transaction = connection.BeginTransaction ();
			using var command = connection.CreateCommand ();

			command.Transaction = transaction;

			var next = BaselineRows (state);
			var previous = rows;

			if (previous == null) {
				previous = new Dictionary<(EntryKind Kind, string Key), string> ();
				command.CommandText = "SELECT kind,key,payload FROM entries WHERE kind IN (0,1)";

				using var reader = command.ExecuteReader ();

				while (reader.Read ())
					previous.Add (((EntryKind) reader.GetInt32 (0), reader.GetString (1)), reader.GetString (2));
			}

			WriteDiff (command, previous, next);

			var saved = WriteJournal (command, state.Operations);

			transaction.Commit ();

			journal = saved;
			rows = next;
		}

		public void Dispose ()
		{
			connection.Dispose ();
		}
	}
}
