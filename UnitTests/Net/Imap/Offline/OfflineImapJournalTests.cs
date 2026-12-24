//
// OfflineImapJournalTests.cs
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

using System.Text;

using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Security;

using Microsoft.Data.Sqlite;

namespace UnitTests.Net.Imap.Offline {
	[TestFixture]
	public class OfflineImapJournalTests
	{
		const string Message = "From: user@example.org\r\nTo: me@example.org\r\nDate: Fri, 1 Jan 2021 00:00:00 +0000\r\nMessage-Id: <test@example.org>\r\nSubject: offline\r\n\r\nbody\r\n";

		static ImapReplayCommand Reply (string command, string response)
		{
			return new ImapReplayCommand (command, Encoding.ASCII.GetBytes (response));
		}

		static List<ImapReplayCommand> Greeting ()
		{
			return new List<ImapReplayCommand> {
				Reply ("", "* PREAUTH [CAPABILITY IMAP4rev1 LITERAL+ UIDPLUS] ready\r\n"),
				new ImapReplayCommand ("A00000000 LIST \"\" \"\"\r\n", "common.list-namespace.txt"),
				new ImapReplayCommand ("A00000001 LIST \"\" \"INBOX\"\r\n", "common.list-inbox.txt")
			};
		}

		[TestCase ("UPDATE account SET version=2", "UPDATE account SET version=1", typeof (NotSupportedException))]
		[TestCase ("ALTER TABLE account RENAME TO saved", "ALTER TABLE saved RENAME TO account", typeof (InvalidDataException))]
		[TestCase ("ALTER TABLE entries RENAME TO saved", "ALTER TABLE saved RENAME TO entries", typeof (InvalidDataException))]
		[TestCase ("ALTER TABLE summary_policies RENAME TO saved", "ALTER TABLE saved RENAME TO summary_policies", typeof (InvalidDataException))]
		[TestCase ("ALTER TABLE search_content RENAME TO saved", "ALTER TABLE saved RENAME TO search_content", typeof (InvalidDataException))]
		public void TestRefuseIncompatibleCacheWithUnsentMessage (string change, string restore, Type error)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				Guid key;
				using (var account = new OfflineImapAccount (directory, "test")) {
					var folder = account.QueueCreateFolder (Guid.Empty, "Drafts").ResultKey;
					using var content = new MemoryStream (Encoding.ASCII.GetBytes (Message));
					key = account.QueueAppend (folder, content).ResultKey;
				}

				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				db.Open ();
				using var command = db.CreateCommand ();
				command.CommandText = change;
				command.ExecuteNonQuery ();
				db.Close ();
				Assert.Throws (error, () => { using var account = new OfflineImapAccount (directory, "test", true); });

				// Undo only the fixture's change, as if reopening with the compatible writer.
				db.Open ();
				command.CommandText = restore;
				command.ExecuteNonQuery ();
				db.Close ();
				using var recovered = new OfflineImapAccount (directory, "test");
				Assert.That (recovered.HasJournalEntries, Is.True);
				using var reader = new StreamReader (recovered.OpenContent (key));
				Assert.That (reader.ReadToEnd (), Is.EqualTo (Message));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestDoNotCreateDatabaseOverOrphanedMessage ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				var messages = Directory.CreateDirectory (Path.Combine (directory, "messages"));
				var path = Path.Combine (messages.FullName, Guid.NewGuid ().ToString ("N") + ".eml");
				File.WriteAllText (path, Message);
				Assert.Throws<InvalidDataException> (() => { using var account = new OfflineImapAccount (directory, "test"); });
				Assert.That (File.Exists (Path.Combine (directory, "account.db")), Is.False);
				Assert.That (File.ReadAllText (path), Is.EqualTo (Message));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestMarkReadDoesNotScaleWithArchiveSize ()
		{
			MeasureMarkRead (0); // Warm up the serializer and SQLite paths.

			var empty = MeasureMarkRead (0);
			var large = MeasureMarkRead (100000);

			// Allow small provider/serializer buffer allocations, not a scan of 100,000 rows.
			Assert.That (large, Is.LessThanOrEqualTo (empty + 32768));
		}

		static long MeasureMarkRead (int archiveSize)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var archive = Guid.NewGuid ();
			var key = Guid.NewGuid ();

			try {
				using (new OfflineImapAccount (directory, "test")) { }

				using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ())) {
					db.Open ();

					using var command = db.CreateCommand ();
					command.CommandText = @"INSERT INTO entries VALUES (0,replace($i,'-',''),json_object('Key',$i,'FullName','INBOX','UidValidity',1)),
						(0,replace($a,'-',''),json_object('Key',$a,'FullName','Archive','UidValidity',2)),
						(1,replace($k,'-',''),json_object('Key',$k,'FolderKey',$i,'Uid',1));
						WITH RECURSIVE n(i) AS (SELECT 1 WHERE $size>0 UNION ALL SELECT i+1 FROM n WHERE i<$size),
						m(k,i) AS (SELECT printf('00000000-0000-0000-0000-%012x',i),i FROM n)
						INSERT INTO entries SELECT 1,replace(k,'-',''),json_object('Key',k,'FolderKey',$a,'Uid',i) FROM m;";
					command.Parameters.AddWithValue ("$i", inbox.ToString ());
					command.Parameters.AddWithValue ("$a", archive.ToString ());
					command.Parameters.AddWithValue ("$k", key.ToString ());
					command.Parameters.AddWithValue ("$size", archiveSize);
					command.ExecuteNonQuery ();
				}

				using var account = new OfflineImapAccount (directory, "test");
				var timer = new System.Diagnostics.Stopwatch ();
				var before = GC.GetAllocatedBytesForCurrentThread ();

				timer.Start ();
				account.QueueAddFlags (key, MessageFlags.Seen);
				timer.Stop ();

				long allocated = GC.GetAllocatedBytesForCurrentThread () - before;

				TestContext.Out.WriteLine ($"Archive {archiveSize}: mark read allocated {allocated:N0} bytes in {timer.Elapsed.TotalMilliseconds:F2} ms.");

				Assert.That (account.GetSummaries (inbox).Single ().Flags, Is.EqualTo (MessageFlags.Seen));

				return allocated;
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestBulkFlagsSurviveReopen ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				Guid folder;

				using (var account = new OfflineImapAccount (directory, "test")) {
					folder = account.QueueCreateFolder (Guid.Empty, "Work").ResultKey;

					var keys = new List<Guid> ();

					for (int i = 0; i < 100; i++) {
						using var content = new MemoryStream (Encoding.ASCII.GetBytes (Message));
						keys.Add (account.QueueAppend (folder, content).ResultKey);
					}

					var tail = account.QueueAddFlags (keys[0], MessageFlags.Draft);
					long revision = account.Revision;

					Assert.Catch<InvalidOperationException> (() => account.QueueAddFlags (keys.Append (Guid.NewGuid ()), MessageFlags.Seen));
					Assert.That (account.QueueRemoveFlags (Array.Empty<Guid> (), MessageFlags.Seen), Is.Empty);
					Assert.That (account.Revision, Is.EqualTo (revision));
					Assert.That (account.GetSummaries (folder).Any (m => (m.Flags & MessageFlags.Seen) != 0), Is.False);

					var ops = account.QueueAddFlags (keys.Concat (keys), MessageFlags.Seen);

					Assert.That (ops.Select (op => op.MessageKey), Is.EqualTo (keys));
					Assert.That (ops[0].Key, Is.EqualTo (tail.Key));
					Assert.That (account.Revision, Is.EqualTo (revision + 1));
				}

				using (var account = new OfflineImapAccount (directory, "test")) {
					var messages = account.GetSummaries (folder);

					Assert.That (messages.Count (m => (m.Flags & MessageFlags.Seen) != 0), Is.EqualTo (100));

					account.QueueSetFlags (messages.Select (m => m.Key), MessageFlags.Flagged | MessageFlags.Seen, new[] { "later" });
					account.QueueRemoveFlags (messages.Select (m => m.Key), MessageFlags.Seen, new[] { "later" });

					Assert.That (account.GetSummaries (folder).All (m => m.Flags == MessageFlags.Flagged && m.Keywords.Count == 0), Is.True);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestBulkFlagsRollbackOnSaveFailure ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				Guid folder;

				using (var account = new OfflineImapAccount (directory, "test")) {
					folder = account.QueueCreateFolder (Guid.Empty, "Work").ResultKey;

					using var a = new MemoryStream (Encoding.ASCII.GetBytes (Message));
					using var b = new MemoryStream (Encoding.ASCII.GetBytes (Message));
					var keys = new[] { account.QueueAppend (folder, a).ResultKey, account.QueueAppend (folder, b).ResultKey };
					using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());

					db.Open ();

					using var command = db.CreateCommand ();
					command.CommandText = "CREATE TRIGGER reject_second BEFORE INSERT ON entries WHEN NEW.kind=2 AND NEW.key='0000000004' BEGIN SELECT RAISE(ABORT,'injected failure'); END";
					command.ExecuteNonQuery ();

					long revision = account.Revision;

					Assert.Throws<SqliteException> (() => account.QueueAddFlags (keys, MessageFlags.Seen));
					Assert.That (account.Revision, Is.EqualTo (revision));
					Assert.That (account.GetSummaries (folder).All (m => m.Flags == MessageFlags.None), Is.True);
				}

				using (var account = new OfflineImapAccount (directory, "test")) {
					Assert.That (account.GetSnapshot ().Operations, Has.Count.EqualTo (3));
					Assert.That (account.GetSummaries (folder).All (m => m.Flags == MessageFlags.None), Is.True);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestInterruptedOperationRequiresExplicitResolution ()
		{
			string directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, "journal-" + Guid.NewGuid ().ToString ("N"));

			try {
				Guid key;

				using (var account = new OfflineImapAccount (directory, "journal-test"))
					key = account.QueueCreateFolder (Guid.Empty, "Work").Key;

				// Reproduce the on-disk state left by a process that died after OnStarted.
				var connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false };

				using (var db = new SqliteConnection (connectionString.ToString ())) {
					db.Open ();

					using var command = db.CreateCommand ();
					command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.Status',$status) WHERE kind=2";
					command.Parameters.AddWithValue ("$status", (int) OfflineImapOperationStatus.InFlight);

					Assert.That (command.ExecuteNonQuery (), Is.EqualTo (1));
				}

				using (var account = new OfflineImapAccount (directory, "journal-test")) {
					Assert.That (account.GetSnapshot ().Operations.Single ().Status, Is.EqualTo (OfflineImapOperationStatus.Uncertain));
					account.ResolveOperation (key, OfflineImapResolution.ConfirmNotApplied);
				}

				using (var account = new OfflineImapAccount (directory, "journal-test"))
					Assert.That (account.GetSnapshot ().Operations.Single ().Status, Is.EqualTo (OfflineImapOperationStatus.Pending));
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestDependentAppendIsNotRepeatedAfterMissingUidAsync ()
		{
			string directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, "journal-" + Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "journal-test");
				var create = account.QueueCreateFolder (Guid.Empty, "Work");
				using var content = new MemoryStream (Encoding.ASCII.GetBytes (Message));
				var append = account.QueueAppend (create.ResultKey, content);
				var flags = account.QueueAddFlags (append.ResultKey, MessageFlags.Seen);

				var commands = Greeting ();
				commands.Add (Reply ("A00000002 CREATE Work\r\n", "A00000002 OK created\r\n"));
				commands.Add (Reply ("A00000003 LIST \"\" Work\r\n", "* LIST () \"/\" Work\r\nA00000003 OK listed\r\n"));
				commands.Add (Reply ("A00000004 STATUS Work (UIDVALIDITY)\r\n", "* STATUS Work (UIDVALIDITY 42)\r\nA00000004 OK status\r\n"));
				commands.Add (Reply ($"A00000005 APPEND Work {{{Message.Length}+}}\r\n{Message}\r\n", "A00000005 OK appended without mapping\r\n"));
				commands.Add (Reply ("A00000006 SELECT Work\r\n",
					"* 1 EXISTS\r\n* OK [UIDVALIDITY 43] reset\r\nA00000006 OK [READ-WRITE] selected\r\n"));

				using var client = new ImapClient { TagPrefix = 'A' };

				await client.ConnectAsync (new ImapReplayStream (commands, true), "localhost", 143, SecureSocketOptions.None);
				await account.ReplayAsync (client);

				account.ResolveOperation (create.Key, OfflineImapResolution.ConfirmApplied, createdValidity: 42);

				await account.ReplayAsync (client);

				Assert.That (account.GetSnapshot ().Operations[0].Error, Does.Contain ("result UID"));
				Assert.That (account.GetSnapshot ().Operations[0].Status, Is.EqualTo (OfflineImapOperationStatus.Uncertain));

				// No network traffic is permitted while the journal is uncertain.
				await account.ReplayAsync (client);

				Assert.That (() => account.ResolveOperation (append.Key, OfflineImapResolution.ConfirmApplied, new UniqueId (43, 7)), Throws.Exception);

				account.ResolveOperation (append.Key, OfflineImapResolution.ConfirmApplied, new UniqueId (42, 7));
				await account.ReplayAsync (client);

				var blocked = account.GetSnapshot ().Operations.Single ();

				Assert.That (blocked.Key, Is.EqualTo (flags.Key));
				Assert.That (blocked.Status, Is.EqualTo (OfflineImapOperationStatus.Conflict));
				Assert.That (blocked.Error, Does.Contain ("UIDVALIDITY"));
				Assert.That (blocked.ExpectedUid, Is.EqualTo (7));
				Assert.That (blocked.ExpectedValidity, Is.EqualTo (42));
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		[Test]
		[TestCase (true)]
		[TestCase (false)]
		public async Task TestOnlyUidExpungeIsAllowedAsync (bool uidPlus)
		{
			string directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, "journal-" + Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "journal-test");
				var create = account.QueueCreateFolder (Guid.Empty, "Work");
				using var content = new MemoryStream (Encoding.ASCII.GetBytes (Message));
				var append = account.QueueAppend (create.ResultKey, content, MessageFlags.Deleted);

				var commands = Greeting ();
				commands.Add (Reply ("A00000002 CREATE Work\r\n", "A00000002 OK created\r\n"));
				commands.Add (Reply ("A00000003 LIST \"\" Work\r\n", "* LIST () \"/\" Work\r\nA00000003 OK listed\r\n"));
				commands.Add (Reply ("A00000004 STATUS Work (UIDVALIDITY)\r\n", "* STATUS Work (UIDVALIDITY 42)\r\nA00000004 OK status\r\n"));
				commands.Add (Reply ($"A00000005 APPEND Work (\\Deleted) {{{Message.Length}+}}\r\n{Message}\r\n", "A00000005 OK [APPENDUID 42 17] appended\r\n"));
				commands.Add (Reply ("A00000006 SELECT Work\r\n",
					"* 2 EXISTS\r\n* OK [UIDVALIDITY 42] valid\r\nA00000006 OK [READ-WRITE] selected\r\n"));
				commands.Add (Reply ("A00000007 UID FETCH 17 (UID FLAGS)\r\n", "* 2 FETCH (UID 17 FLAGS (\\Deleted))\r\nA00000007 OK fetched\r\n"));

				if (uidPlus) {
					commands.Add (Reply ("A00000008 UID EXPUNGE 17\r\n", "* 2 EXPUNGE\r\nA00000008 OK expunged\r\n"));
					commands.Add (Reply ("A00000009 UID FETCH 17 (UID FLAGS)\r\n", "A00000009 OK no match\r\n"));
				}

				using var client = new ImapClient { TagPrefix = 'A' };

				await client.ConnectAsync (new ImapReplayStream (commands, true), "localhost", 143, SecureSocketOptions.None);
				await account.ReplayAsync (client);

				account.ResolveOperation (create.Key, OfflineImapResolution.ConfirmApplied, createdValidity: 42);

				await account.ReplayAsync (client);

				Assert.That (account.GetSnapshot ().Operations, Is.Empty);
				Assert.That (account.GetSnapshot ().Messages.Single ().Uid, Is.EqualTo (17));

				account.QueueExpunge (append.ResultKey);

				if (!uidPlus)
					client.Capabilities.Disable (ImapCapability.UidPlus);

				await account.ReplayAsync (client);

				var snapshot = account.GetSnapshot ();

				if (uidPlus) {
					Assert.That (snapshot.Operations, Is.Empty);
					Assert.That (snapshot.Messages, Is.Empty);
				} else {
					Assert.That (snapshot.Operations.Single ().Status, Is.EqualTo (OfflineImapOperationStatus.Conflict));
					Assert.That (snapshot.Operations.Single ().Error, Does.Contain ("UidPlus"));
					Assert.That (snapshot.Messages.Single ().Uid, Is.EqualTo (17));
				}
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestOptimisticEditsSurviveReopen ()
		{
			string directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, "journal-" + Guid.NewGuid ().ToString ("N"));

			try {
				Guid folderKey, movedKey;

				using (var account = new OfflineImapAccount (directory, "journal-test")) {
					var a = account.QueueCreateFolder (Guid.Empty, "A");
					var b = account.QueueCreateFolder (Guid.Empty, "B");

					folderKey = b.ResultKey;

					using var content = new MemoryStream (Encoding.ASCII.GetBytes (Message));
					var append = account.QueueAppend (a.ResultKey, content, MessageFlags.Seen);

					account.QueueAddFlags (append.ResultKey, MessageFlags.Draft, new[] { "local" });
					account.QueueRemoveFlags (append.ResultKey, MessageFlags.Seen, new[] { "LOCAL" });

					var move = account.QueueCopy (append.ResultKey, b.ResultKey, move: true);

					movedKey = move.ResultKey;
					account.QueueRenameFolder (b.ResultKey, "Saved");
					account.QueueSubscription (b.ResultKey, true);
					account.QueueDeleteFolder (a.ResultKey);
				}

				using (var account = new OfflineImapAccount (directory, "journal-test")) {
					var snapshot = account.GetSnapshot ();
					var folder = snapshot.Folders.Single ();

					Assert.That (folder.FullName, Is.EqualTo ("Saved"));
					Assert.That (folder.Attributes.HasFlag (FolderAttributes.Subscribed), Is.True);

					var message = snapshot.Messages.Single (m => m.FolderKey == folderKey);

					Assert.That (message.Key, Is.EqualTo (movedKey));
					Assert.That (message.Uid, Is.Zero);
					Assert.That (message.Flags, Is.EqualTo (MessageFlags.Draft));
					Assert.That (message.Keywords, Is.Empty);
				}
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}
	}
}
