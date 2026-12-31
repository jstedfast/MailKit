//
// OfflineImapTests.cs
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
using System.IO.Compression;

using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;
using MailKit.Security;

using Microsoft.Data.Sqlite;

namespace UnitTests.Net.Imap.Offline {
	[TestFixture]
	public class OfflineImapTests
	{
		const string ListCommand = "LIST \"\" \"*\" RETURN (SUBSCRIBED CHILDREN)";
		const string Inbox = "* LIST (\\Subscribed \\HasNoChildren) \".\" INBOX\r\n";

		sealed class SummaryStore : IOfflineImapMetadataStore
		{
			readonly OfflineImapState state;

			public SummaryStore (OfflineImapState state)
			{
				this.state = state;
			}

			public OfflineImapState Load () => state;

			public void Save (OfflineImapState next)
			{
			}

			public void Dispose ()
			{
			}
		}

		[Test]
		public void TestBlockedFolderSelectionLeavesNotificationsAvailable ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, 1, null);

				using var account = new OfflineImapAccount (directory, "test", true);
				// Hold the same lock as the worker's SQLite delta, without relying on scan timing.
				var loadLock = typeof (OfflineImapAccount).GetField ("loadLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue (account);
				var select = new Thread (() => account.SetWatchedFolder (folder));
				var timeout = TimeSpan.FromSeconds (5);
				bool blocked, notified;

				lock (loadLock) {
					select.Start ();
					blocked = SpinWait.SpinUntil (() => (select.ThreadState & ThreadState.WaitSleepJoin) != 0, timeout);

					var notification = Task.Run (() => account.WaitForChangeAsync (-1));
					notified = notification.Wait (timeout);
				}

				Assert.That (select.Join (timeout), Is.True);
				Assert.That (blocked, Is.True);
				Assert.That (notified, Is.True, "Folder selection blocked the notification lock.");
			} finally {
				Directory.Delete (directory, true);
			}
		}

		static long MeasureInboxRead (int archiveSize)
		{
			var inbox = new OfflineImapFolder { Key = Guid.NewGuid (), FullName = "INBOX", UidValidity = 1 };
			var archive = new OfflineImapFolder { Key = Guid.NewGuid (), FullName = "Archive", UidValidity = 2 };
			var state = new OfflineImapState ();

			state.Folders.Add (inbox);
			state.Folders.Add (archive);
			state.Messages.Add (new OfflineImapMessage { Key = Guid.NewGuid (), FolderKey = inbox.Key, Uid = 1 });

			for (int i = 0; i < archiveSize; i++)
				state.Messages.Add (new OfflineImapMessage { Key = Guid.NewGuid (), FolderKey = archive.Key, Uid = (uint) i + 1 });

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test", (path, id) => new SummaryStore (state));

				account.GetSummaries (inbox.Key);

				long before = GC.GetAllocatedBytesForCurrentThread ();
				var summaries = account.GetSummaries (inbox.Key);
				long allocated = GC.GetAllocatedBytesForCurrentThread () - before;

				Assert.That (summaries.Single ().UniqueId, Is.EqualTo (new UniqueId (1, 1)));

				return allocated;
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestSummaryReadDoesNotAllocateForOtherFolders ()
		{
			long empty = MeasureInboxRead (0);
			long large = MeasureInboxRead (100000);

			Assert.That (large, Is.LessThanOrEqualTo (empty + 1024));
		}

		[Test]
		public void TestCachedSummaryPages ()
		{
			var state = new OfflineImapState ();
			var key = Guid.NewGuid ();

			state.Folders.Add (new OfflineImapFolder { Key = key, UidValidity = 1, FullName = "INBOX" });

			foreach (uint uid in new uint[] { 70, 0, 3, 0, uint.MaxValue, 18 })
				state.Messages.Add (new OfflineImapMessage { Key = Guid.NewGuid (), FolderKey = key, Uid = uid });

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test", (path, id) => new SummaryStore (state));
				var pending = account.GetSummaries (key, 0, 2, SortOrder.Descending);

				Assert.That (pending.Select (m => m.Key), Is.EqualTo (new[] { state.Messages[3].Key, state.Messages[1].Key }));

				var page = account.GetSummaries (key, 1, 3, SortOrder.Descending, pending[1].Key);

				Assert.That (page.Select (m => m.UniqueId.Id), Is.EqualTo (new uint[] { uint.MaxValue, 70, 18 }));
				Assert.That (page.Select (m => m.Index), Is.EqualTo (new[] { 3, 2, 1 }));

				var anchor = page[1].Key;

				Assert.That (account.GetSummaries (key, -1, 2, SortOrder.Ascending, anchor)[1].Key, Is.EqualTo (anchor));
				Assert.That (account.GetSummaries (key, int.MaxValue, 5, SortOrder.Ascending, anchor), Is.Empty);
				Assert.That (account.GetSummaries (key, 2, 1, SortOrder.Ascending, Guid.NewGuid ()).Single ().UniqueId.Id, Is.EqualTo (3));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestSummariesTrackJournalAcrossFolders ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");

				Assert.That (account.HasJournalEntries, Is.False);

				var source = account.QueueCreateFolder (Guid.Empty, "Source").ResultKey;
				var target = account.QueueCreateFolder (Guid.Empty, "Target").ResultKey;

				Assert.That (account.HasJournalEntries, Is.True);

				var folders = account.GetFolders ();
				folders.Single (f => f.Key == source).FullName = "Changed copy";

				Assert.That (account.GetFolders ().Single (f => f.Key == source).FullName, Is.EqualTo ("Source"));

				using var content = new MemoryStream (Encoding.ASCII.GetBytes ("Subject: test\r\n\r\nbody"));
				var original = account.QueueAppend (source, content).ResultKey;
				var before = account.GetSummaries (source).Single ();
				var copy = account.QueueCopy (original, target).ResultKey;
				var move = account.QueueCopy (original, target, true).ResultKey;

				account.QueueAddFlags (move, MessageFlags.Seen);

				Assert.That (account.GetSummaries (source), Is.Empty);

				var after = account.GetSummaries (target);

				Assert.That (after.Select (summary => summary.Key), Is.EqualTo (new[] { copy, move }));
				Assert.That (after[1].Flags, Is.EqualTo (MessageFlags.Seen));
				Assert.That (before.Key, Is.EqualTo (original));
				Assert.That (before.Flags, Is.EqualTo (MessageFlags.None));

				account.QueueDeleteFolder (target);

				Assert.That (account.GetFolders ().Select (f => f.Key), Is.EqualTo (new[] { source }));
				Assert.That (folders, Has.Count.EqualTo (2));
				Assert.Throws<KeyNotFoundException> (() => account.GetSummaries (target));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestBackfillCachedFolderDelimiterAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			const string folders = Inbox + "* LIST (\\Noselect) \"/\" \"[Gmail]\"\r\n* LIST () \"/\" \"[Gmail]/Drafts\"\r\n";
			var commands = CreateCommands ();
			Add (commands, ListCommand, folders);
			Add (commands, ListCommand, folders);
			try {
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, true, false);
				using (var account = new OfflineImapAccount (directory, "test", true))
					await account.DiscoverFoldersAsync (client);

				using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ())) {
					db.Open ();
					using var command = db.CreateCommand ();
					command.CommandText = "UPDATE entries SET payload=json_remove(payload,'$.DirectorySeparator') WHERE kind=0";
					command.ExecuteNonQuery ();
				}

				using (var account = new OfflineImapAccount (directory, "test", true))
					await account.DiscoverFoldersAsync (client);

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var cached = reopened.GetFolders ().ToDictionary (f => f.FullName);
				Assert.That (cached["[Gmail]"].DirectorySeparator, Is.EqualTo ('/'));
				Assert.That (cached["[Gmail]/Drafts"].DirectorySeparator, Is.EqualTo ('/'));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		static List<ImapReplayCommand> CreateCommands ()
		{
			return new List<ImapReplayCommand> {
				new ImapReplayCommand ("", "dovecot.greeting.txt"),
				new ImapReplayCommand ("A00000000 LOGIN username password\r\n", "dovecot.authenticate.txt"),
				new ImapReplayCommand ("A00000001 NAMESPACE\r\n", "dovecot.namespace.txt"),
				new ImapReplayCommand ("A00000002 LIST \"\" \"INBOX\" RETURN (SUBSCRIBED CHILDREN)\r\n", "dovecot.list-inbox.txt"),
				new ImapReplayCommand ("A00000003 LIST (SPECIAL-USE) \"\" \"*\" RETURN (SUBSCRIBED CHILDREN)\r\n", "dovecot.list-special-use.txt")
			};
		}

		static void Add (List<ImapReplayCommand> commands, string command, string untagged, string result = "OK completed")
		{
			var tag = $"A{commands.Count - 1:D8}";

			if (command.StartsWith ("EXAMINE ", StringComparison.Ordinal) && result == "OK completed")
				result = "OK [READ-ONLY] selected";

			commands.Add (new ImapReplayCommand ($"{tag} {command}\r\n", Encoding.ASCII.GetBytes ($"{untagged}{tag} {result}\r\n")));
		}

		static string SelectResponse (uint validity, int count, int modseq)
		{
			var response = $"* {count} EXISTS\r\n* OK [UIDVALIDITY {validity}] valid\r\n";

			return modseq > 0 ? response + $"* OK [HIGHESTMODSEQ {modseq}] highest\r\n" : response;
		}

		static string Summary (int index, int uid, int modseq)
		{
			var mod = modseq > 0 ? $" MODSEQ ({modseq})" : string.Empty;

			return $"* {index} FETCH (UID {uid} FLAGS () ENVELOPE (NIL \"message {uid}\" NIL NIL NIL NIL NIL NIL NIL \"<m{uid}@example.org>\"){mod})\r\n";
		}

		sealed class LatencyReplayStream : ImapReplayStream
		{
			readonly int milliseconds;
			public Action BeforeResponse { get; set; }

			public LatencyReplayStream (List<ImapReplayCommand> commands, int milliseconds) : base (commands, true)
			{
				this.milliseconds = milliseconds;
			}

			public override Task<int> ReadAsync (byte[] buffer, int offset, int count, CancellationToken token)
			{
				if (Position == 0) {
					BeforeResponse?.Invoke ();

					// Keep the scripted worker inline; delay once per response, not per read buffer.
					if (milliseconds > 0)
						Thread.Sleep (milliseconds);
				}

				return base.ReadAsync (buffer, offset, count, token);
			}
		}

		static async Task ConnectAsync (ImapClient client, List<ImapReplayCommand> commands, bool condstore, bool quick, bool esearch = false, ImapReplayStream stream = null)
		{
			await client.ConnectAsync (stream ?? new ImapReplayStream (commands, true), "localhost", 143, SecureSocketOptions.None);

			client.AuthenticationMechanisms.Clear ();

			await client.AuthenticateAsync ("username", "password");

			if (!esearch)
				client.Capabilities.Disable (ImapCapability.ESearch);

			if (!quick)
				client.Capabilities.Disable (ImapCapability.QuickResync);

			if (!condstore)
				client.Capabilities.Disable (ImapCapability.CondStore);
		}

		[TestCase (false, false)]
		[TestCase (true, false)]
		[TestCase (true, true)]
		public async Task TestIncrementalRefreshAsync (bool condstore, bool quick)
		{
			var commands = CreateCommands ();
			string mod = condstore ? " MODSEQ" : "";
			string examine = "EXAMINE INBOX" + (condstore ? " (CONDSTORE)" : "");
			string summary = $"(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE{mod} BODY.PEEK[HEADER.FIELDS (REFERENCES)])";

			Add (commands, ListCommand, Inbox);
			if (quick)
				Add (commands, "ENABLE QRESYNC CONDSTORE", "* ENABLED QRESYNC CONDSTORE\r\n");
			Add (commands, examine, SelectResponse (10, 2, condstore ? 3 : 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH 1 2\r\n");
			Add (commands, $"UID FETCH 1:2 {summary}", Summary (1, 1, condstore ? 3 : 0) +
				Summary (2, 2, condstore ? 3 : 0).Replace ("FLAGS ()", "FLAGS () PREVIEW \"cached preview\""));
			Add (commands, ListCommand, Inbox);

			var changed = $"* 1 FETCH (UID 2 FLAGS (\\Seen keep){(condstore ? " MODSEQ (4)" : "")})\r\n";

			if (quick) {
				Add (commands, "EXAMINE INBOX (QRESYNC (10 3))", SelectResponse (10, 2, 5) +
					"* VANISHED (EARLIER) 1\r\n" + changed + "* 2 FETCH (UID 3 FLAGS () MODSEQ (5))\r\n");
			} else {
				Add (commands, examine, SelectResponse (10, 2, condstore ? 5 : 0));
				Add (commands, "UID SEARCH ALL", "* SEARCH 2 3\r\n");
				Add (commands, $"UID FETCH 2 (UID FLAGS{mod})" + (condstore ? " (CHANGEDSINCE 3)" : ""), changed);
			}

			Add (commands, $"UID FETCH 3 {summary}", Summary (2, 3, condstore ? 5 : 0));

			// Failure after LIST must not publish the half-refreshed folder tree.
			Add (commands, ListCommand, Inbox + "* LIST (\\Noselect) \".\" NewParent\r\n");
			Add (commands, quick ? "EXAMINE INBOX (QRESYNC (10 5))" : examine, "", "NO unavailable");

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, condstore, quick);
				await account.RefreshAsync (client);

				var snapshot = account.GetSnapshot ();
				var folder = snapshot.Folders.Single ();
				var before = snapshot.Messages.Single (m => m.Uid == 2);

				await account.RefreshAsync (client);

				var after = account.GetSnapshot ().Messages;

				Assert.That (after.Select (m => m.Uid), Is.EquivalentTo (new uint[] { 2, 3 }));

				var changedMessage = after.Single (m => m.Uid == 2);

				Assert.That (changedMessage.Key, Is.EqualTo (before.Key));
				Assert.That (changedMessage.Envelope, Is.EqualTo (before.Envelope));
				Assert.That (changedMessage.Flags, Is.EqualTo (MessageFlags.Seen));
				Assert.That (changedMessage.Keywords, Does.Contain ("keep"));
				Assert.ThrowsAsync<ImapCommandException> (async () => await account.RefreshAsync (client));

				var retained = account.GetSnapshot ();

				Assert.That (retained.Folders.Single ().Key, Is.EqualTo (folder.Key));
				Assert.That (retained.Messages.Select (m => m.Uid), Is.EquivalentTo (new uint[] { 2, 3 }));

				account.Dispose ();

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var cached = reopened.GetSummaries (folder.Key).Single (m => m.UniqueId.Id == 2);

				Assert.That (cached.Fields.HasFlag (MessageSummaryItems.PreviewText), Is.True);
				Assert.That (cached.PreviewText, Is.EqualTo ("cached preview"));
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		[TestCase (false, false)]
		[TestCase (true, false)]
		[TestCase (true, true)]
		public async Task TestRefreshKnownFolderAsync (bool condstore, bool quick)
		{
			var commands = CreateCommands ();
			var options = condstore ? " (CONDSTORE)" : "";
			var fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE" +
				(condstore ? " MODSEQ" : "") + " BODY.PEEK[HEADER.FIELDS (REFERENCES)])";

			Add (commands, ListCommand, Inbox + "* LIST () \".\" Archive\r\n");
			if (quick)
				Add (commands, "ENABLE QRESYNC CONDSTORE", "* ENABLED QRESYNC CONDSTORE\r\n");
			Add (commands, "EXAMINE INBOX" + options, SelectResponse (10, 0, condstore ? 3 : 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH\r\n");
			Add (commands, "EXAMINE Archive" + options, SelectResponse (20, 1, condstore ? 7 : 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH 1\r\n");
			Add (commands, "UID FETCH 1 " + fields, Summary (1, 1, condstore ? 7 : 0));

			Add (commands, quick ? "EXAMINE INBOX (QRESYNC (10 3))" : "EXAMINE INBOX" + options,
				SelectResponse (10, 1, condstore ? 4 : 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH 2\r\n");
			Add (commands, "UID FETCH 2 " + fields, Summary (1, 2, condstore ? 4 : 0));
			Add (commands, quick ? "EXAMINE INBOX (QRESYNC (10 4))" : "EXAMINE INBOX" + options,
				SelectResponse (11, 0, condstore ? 1 : 0));

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, condstore, quick);
				await account.RefreshAsync (client);

				var before = account.GetSnapshot ();
				var inbox = before.Folders.Single (f => f.FullName == "INBOX");
				var archive = before.Folders.Single (f => f.FullName == "Archive");
				var archived = before.Messages.Single ();

				account.QueueAddFlags (archived.Key, MessageFlags.Seen);
				await account.RefreshFolderAsync (client, inbox.Key);

				var after = account.GetSnapshot ();

				Assert.That (after.Messages.Single (m => m.FolderKey == inbox.Key).Uid, Is.EqualTo (2));
				Assert.That (after.Folders.Single (f => f.Key == archive.Key).HighestModSeq, Is.EqualTo (archive.HighestModSeq));
				Assert.That (after.Messages.Single (m => m.Key == archived.Key).Flags, Is.EqualTo (MessageFlags.Seen));

				var revision = account.Revision;

				Assert.CatchAsync<InvalidOperationException> (async () => await account.RefreshFolderAsync (client, inbox.Key));
				Assert.That (account.Revision, Is.EqualTo (revision));
				Assert.That (account.GetSnapshot ().Folders.Single (f => f.Key == inbox.Key).UidValidity, Is.EqualTo (10));
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestWorkerSwitchesWatchedFolderAsync ()
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox + "* LIST () \".\" Archive\r\n");
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 0, 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH\r\n");
			Add (commands, "EXAMINE Archive", SelectResponse (20, 0, 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH\r\n");
			Add (commands, "EXAMINE Archive", SelectResponse (20, 0, 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH\r\n");
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 0, 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH\r\n");

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, false, false);

				var options = new OfflineImapSyncOptions (token => Task.FromResult (client)) { UseIdle = false };
				var worker = account.RunAsync (options, stop.Token);

				try {
					long revision = 0;

					while (revision < 3) // Discovery followed by the two folder refreshes.
						revision = await account.WaitForChangeAsync (revision, stop.Token);

					account.SetWatchedFolder (account.GetSnapshot ().Folders.Single (f => f.FullName == "Archive").Key);
					revision = await account.WaitForChangeAsync (revision, stop.Token);
					account.SetWatchedFolder (null);

					await account.WaitForChangeAsync (revision, stop.Token);
				} finally {
					stop.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task TestWorkerSwitchesBetweenSummaryBatchesAsync (bool reset)
		{
			const string fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
			const string sort = "UID SORT (ARRIVAL) US-ASCII ALL";
			var all = string.Join (" ", Enumerable.Range (1, 202));
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox + "* LIST () \".\" Sent\r\n* LIST () \".\" Archive\r\n");
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 202, 5));
			Add (commands, sort, "* SORT " + all + "\r\n");
			Add (commands, "UID FETCH 1 " + fields, Summary (1, 1, 5));
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 202, 5));
			Add (commands, "UID SEARCH ALL", "* SEARCH " + all + "\r\n");
			Add (commands, "UID FETCH 1 (UID FLAGS MODSEQ)", "");
			Add (commands, "UID FETCH 2:201 " + fields, string.Concat (Enumerable.Range (2, 200).Select (i => Summary (i, i, 5))));

			Add (commands, "EXAMINE Archive (CONDSTORE)", SelectResponse (20, 1, 7));
			Add (commands, sort, "* SORT 1\r\n");
			Add (commands, "UID FETCH 1 " + fields, Summary (1, 1, 7));
			Add (commands, "EXAMINE Archive (CONDSTORE)", SelectResponse (20, 1, 7));
			Add (commands, "UID SEARCH ALL", "* SEARCH 1\r\n");
			Add (commands, "UID FETCH 1 (UID FLAGS MODSEQ)", "");

			if (reset) {
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (11, 1, 1));
				Add (commands, "UID SEARCH ALL", "* SEARCH 2\r\n");
				Add (commands, "UID FETCH 2 " + fields, Summary (1, 2, 1));
			} else {
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 202, 6));
				Add (commands, "UID SEARCH ALL", "* SEARCH " + all + "\r\n");
				Add (commands, "UID FETCH 1:200 (UID FLAGS MODSEQ)", "* 2 FETCH (UID 2 FLAGS (\\Seen) MODSEQ (6))\r\n");
				Add (commands, "UID FETCH 201 (UID FLAGS MODSEQ)", "");
				Add (commands, "UID FETCH 202 " + fields, Summary (202, 202, 5));
			}
			Add (commands, "EXAMINE Sent (CONDSTORE)", SelectResponse (30, 0, 1));
			Add (commands, "UID SEARCH ALL", "* SEARCH\r\n");

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, true, false);

				client.Capabilities.Disable (ImapCapability.ESort);

				bool switched = false;
				client.Inbox.MessageSummaryFetched += (sender, args) => {
					if (switched || args.Message.UniqueId.Id != 2)
						return;

					switched = true;

					var folders = account.GetSnapshot ().Folders;

					Assert.That (folders.Single (f => f.FullName == "INBOX").HighestModSeq, Is.Zero);

					account.SetWatchedFolder (folders.Single (f => f.FullName == "Sent").Key);
					account.SetWatchedFolder (folders.Single (f => f.FullName == "Archive").Key);
				};
				var options = new OfflineImapSyncOptions (token => Task.FromResult (client)) {
					FirstPageOrder = new[] { OrderBy.Arrival }, FirstPageSize = 1, UseIdle = false
				};
				var worker = account.RunAsync (options, stop.Token);

				try {
					long revision = 0;

					while (revision < 6)
						revision = await account.WaitForChangeAsync (revision, stop.Token);

					var inbox = account.GetSnapshot ().Folders.Single (f => f.FullName == "INBOX");
					var summaries = account.GetSummaries (inbox.Key);

					Assert.That (switched, Is.True);
					Assert.That (inbox.HighestModSeq, Is.EqualTo (reset ? 1 : 6));
					Assert.That (summaries, Has.Count.EqualTo (reset ? 1 : 202));
					Assert.That (summaries.Single (s => s.UniqueId.Id == 2).Flags, Is.EqualTo (reset ? MessageFlags.None : MessageFlags.Seen));
				} finally {
					stop.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		[TestCase (true)]
		[TestCase (false)]
		public async Task TestFirstPageBeforeFolderRefreshAsync (bool sort)
		{
			const string fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox + "* LIST () \".\" Archive\r\n");
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 3, 5));
			if (sort) {
				Add (commands, "UID SORT (FROM REVERSE DATE) US-ASCII ALL", "* SORT 2 1 3\r\n");
			} else {
				Add (commands, "UID SEARCH ALL", "* SEARCH 1 2 3\r\n");
				Add (commands, "UID FETCH 1:3 (UID INTERNALDATE RFC822.SIZE ENVELOPE)",
					Summary (3, 3, 0).Replace ("ENVELOPE (NIL", "RFC822.SIZE 200 ENVELOPE (\"Thu, 3 Jan 2019 00:00:00 +0000\"") +
					Summary (2, 2, 0).Replace ("ENVELOPE (NIL", "RFC822.SIZE 200 ENVELOPE (\"Thu, 3 Jan 2019 00:00:00 +0000\"") +
					Summary (1, 1, 0).Replace ("ENVELOPE (NIL", "RFC822.SIZE 300 ENVELOPE (\"Thu, 3 Jan 2019 00:00:00 +0000\""));
			}
			Add (commands, "UID FETCH 2 " + fields, Summary (2, 2, 5));
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 3, 5));
			Add (commands, "UID SEARCH ALL", "* SEARCH 1 2 3\r\n");
			Add (commands, "UID FETCH 2 (UID FLAGS MODSEQ)", Summary (2, 2, 5));
			Add (commands, "UID FETCH 1,3 " + fields, Summary (1, 1, 5) + Summary (3, 3, 5));
			Add (commands, ListCommand, Inbox);

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, true, false);

				client.Capabilities.Disable (ImapCapability.ESort);

				if (!sort)
					client.Capabilities.Disable (ImapCapability.Sort);

				await account.DiscoverFoldersAsync (client);

				var discovered = account.GetSnapshot ();

				Assert.That (discovered.Folders, Has.Count.EqualTo (2));
				Assert.That (discovered.Folders.Single (folder => folder.FullName == "INBOX").DirectorySeparator, Is.EqualTo ('.'));
				Assert.That (discovered.Messages, Is.Empty);

				var inbox = discovered.Folders.Single (folder => folder.FullName == "INBOX");

				Assert.That (inbox.UidValidity, Is.Zero);

				var ordering = sort ? new[] { OrderBy.From, OrderBy.ReverseDate } : new[] { OrderBy.ReverseDate, OrderBy.Size };
				var page = await account.RefreshFirstPageAsync (client, inbox.Key, ordering, 1);

				Assert.That (page.Single ().UniqueId.Id, Is.EqualTo (2));
				Assert.That (account.GetSummaries (inbox.Key).Single ().Key, Is.EqualTo (page[0].Key));
				Assert.That (account.GetSnapshot ().Folders.Single (folder => folder.Key == inbox.Key).HighestModSeq, Is.Zero);

				await account.RefreshFolderAsync (client, inbox.Key);
				await account.DiscoverFoldersAsync (client);

				Assert.That (account.GetSummaries (inbox.Key), Has.Count.EqualTo (3));
				Assert.That (account.GetSnapshot ().Folders.Single ().HighestModSeq, Is.EqualTo (5));
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		[TestCase (0)]
		[TestCase (3)]
		public async Task TestReverseIndexFirstPageAsync (int count)
		{
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (10, count, 0));

			if (count > 0) {
				Add (commands, "FETCH 2:3 (UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE BODY.PEEK[HEADER.FIELDS (REFERENCES)])",
					Summary (3, 92, 0) + Summary (1, 3, 0) + Summary (2, 41, 0));
			}

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, false, false);

				client.Capabilities.Disable (ImapCapability.Sort);

				await account.DiscoverFoldersAsync (client);

				var key = account.GetSnapshot ().Folders.Single ().Key;
				var page = await account.RefreshFirstPageAsync (client, key, new[] { OrderBy.ReverseIndex }, 2);

				Assert.That (page.Select (s => s.UniqueId.Id), Is.EqualTo (count == 0 ? Array.Empty<uint> () : new uint[] { 92, 41 }));
				Assert.That (account.GetSummaries (key), Has.Count.EqualTo (page.Count));

				account.Dispose ();

				using var reader = new OfflineImapAccount (directory, "test", deferMessageLoad: true);

				Assert.That (reader.GetFolders ().Single ().Key, Is.EqualTo (key));

				using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ())) {
					db.Open ();
					using var command = db.CreateCommand ();
					command.CommandText = "SELECT count(*) FROM search_values WHERE subject='message ' || uid";
					Assert.That (command.ExecuteScalar (), Is.EqualTo (page.Count), "Refresh must index the decoded subjects before any search.");
				}

				var cached = reader.GetSummaries (key, 0, 2, SortOrder.Descending);

				Assert.That (cached.Select (m => m.Key), Is.EqualTo (page.Select (m => m.Key)));

				if (cached.Count > 0) {
					Assert.That (cached.Select (m => m.Index), Is.EqualTo (new[] { 1, 0 }));

					var anchored = reader.GetSummaries (key, -1, 1, SortOrder.Ascending, cached[0].Key);

					Assert.That (anchored.Single ().Key, Is.EqualTo (cached[1].Key));

					reader.QueueAddFlags (cached[0].Key, MessageFlags.Seen);

					Assert.That (reader.HasJournalEntries, Is.True);
					Assert.That (reader.GetSummaries (key, 0, 1, SortOrder.Descending).Single ().Flags, Is.EqualTo (MessageFlags.Seen));

					reader.Dispose ();

					using var reopened = new OfflineImapAccount (directory, "test", deferMessageLoad: true);

					Assert.That (reopened.HasJournalEntries, Is.True);
					Assert.That (reopened.GetSummaries (key, 0, 1, SortOrder.Descending).Single ().Flags, Is.EqualTo (MessageFlags.Seen));
				}
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		[Test]
		public Task TestAdjacentSummaryPageAsync ([Values] bool previous, [Values] bool descending, [Values] bool expunged)
		{
			return CheckAdjacentPageAsync (previous, descending, expunged, null);
		}

		[TestCase (false, false, 2)]
		[TestCase (true, false, 2)]
		[TestCase (true, false, 0)] // Stale end hint: there really are older messages.
		[TestCase (false, true, 2)]
		[TestCase (true, true, 5)] // The predicted index is no longer in the mailbox.
		public Task TestHintedSummaryPageAsync (bool descending, bool expunged, int hint)
		{
			return CheckAdjacentPageAsync (false, descending, expunged, hint);
		}

		static async Task CheckAdjacentPageAsync (bool previous, bool descending, bool expunged, int? hint)
		{
			bool older = descending != previous;
			var order = descending ? SortOrder.Descending : SortOrder.Ascending;
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (10, expunged ? 4 : 5, 0));
			const string fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
			bool verified = !expunged && hint == 2;
			if (hint == 0)
				Add (commands, $"FETCH 1 {fields}", Summary (1, 3, 0));
			else if (hint == 2 && expunged)
				Add (commands, $"FETCH 3:4 {fields}", Summary (3, 92, 0) + Summary (4, 100, 0));
			if (!verified)
				Add (commands, "UID FETCH 41 UID", expunged ? "" : "* 3 FETCH (UID 41)\r\n");
			if (expunged) {
				Add (commands, "FETCH 3 UID", "* 3 FETCH (UID 92)\r\n");
				Add (commands, "FETCH 2 UID", "* 2 FETCH (UID 20)\r\n");
			}
			string range = older ? (expunged ? "1:2" : "1:3") : (expunged ? "3:4" : "3:5");
			string boundary = expunged ? "" : Summary (3, 41, 0);
			string reply = older ? Summary (1, 3, 0) + Summary (2, 20, 0) + boundary :
				boundary + Summary (expunged ? 3 : 4, 92, 0) + Summary (expunged ? 4 : 5, 100, 0);
			Add (commands, $"FETCH {range} {fields}", reply);
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			try {
				using var account = new OfflineImapAccount (directory, "test", true);
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, false, false);
				await account.DiscoverFoldersAsync (client);
				var key = account.GetFolders ().Single ().Key;
				var uid = new UniqueId (10, 41);
				var page = hint.HasValue ? await account.RefreshNextPageAsync (client, key, uid, 2, order, hint.Value, CancellationToken.None) :
					previous ? await account.RefreshPreviousPageAsync (client, key, uid, 2, order) :
					await account.RefreshNextPageAsync (client, key, uid, 2, order);
				var expected = older ? new uint[] { 3, 20 } : new uint[] { 92, 100 };
				if (descending)
					Array.Reverse (expected);
				Assert.That (page.Select (s => s.UniqueId.Id), Is.EqualTo (expected));
				Assert.That (account.GetNextPage (key, page[0].Key, 1, order).Single ().Key, Is.EqualTo (page[1].Key));
				Assert.That (account.GetPreviousPage (key, page[1].Key, 1, order).Single ().Key, Is.EqualTo (page[0].Key));
				if (!expunged) {
					var anchor = account.GetSummaries (key).Single (s => s.UniqueId == uid);
					var cached = previous ? account.GetPreviousPage (key, anchor.Key, 2, order) : account.GetNextPage (key, anchor.Key, 2, order);
					Assert.That (cached.Select (s => s.UniqueId.Id), Is.EqualTo (expected));
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task TestQuerySnapshotSparsePageAfterReopenAsync (bool externalOrder)
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 4, 0));
			if (!externalOrder) {
				Add (commands, "UID SORT (SUBJECT) US-ASCII SEEN", "* SORT 7 92 41 3\r\n");
			}
			Add (commands, "UID FETCH 92,41,3 (UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE BODY.PEEK[HEADER.FIELDS (REFERENCES)])",
				"* 5 EXISTS\r\n" + Summary (1, 3, 0) + Summary (3, 92, 0) + Summary (5, 99, 0));
			Add (commands, "EXAMINE INBOX", SelectResponse (11, 5, 0));
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			try {
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, false, false);
				client.Capabilities.Disable (ImapCapability.ESort);
				OfflineImapQuerySnapshot snapshot;
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					await account.DiscoverFoldersAsync (client);
					var key = account.GetFolders ().Single ().Key;
					if (externalOrder) {
						var remote = await account.OpenReadOnlyFolderAsync (client, key);
						var order = new[] { new UniqueId (7), new UniqueId (10, 92), new UniqueId (41), new UniqueId (3) };
						snapshot = account.CreateQuerySnapshot (key, remote.UidValidity, order);
						Array.Reverse (order);
						Assert.Throws<ArgumentException> (() => account.CreateQuerySnapshot (key, 11, order));
						Assert.Throws<ArgumentException> (() => account.CreateQuerySnapshot (key, 10, new[] { order[0], order[0] }));
					} else {
						snapshot = await account.OpenQueryAsync (client, key, SearchQuery.Seen, new[] { OrderBy.Subject });
					}
					Assert.That (snapshot.FolderKey, Is.EqualTo (key));
					Assert.That (snapshot.UidValidity, Is.EqualTo (10));
				}

				using var unrelated = new OfflineImapAccount (Path.Combine (directory, "other"), "test", true);
				Assert.Throws<InvalidOperationException> (() => snapshot.GetMissingEnvelopeUids (unrelated));
				Assert.Throws<InvalidOperationException> (() => { _ = snapshot.GetPageAsync (unrelated, client, 0, 0); });
				using var reopened = new OfflineImapAccount (directory, "test", true);
				var page = await snapshot.GetPageAsync (reopened, client, 1, int.MaxValue);
				Assert.That (reopened.GetCachedEnvelopeCount (snapshot.FolderKey), Is.EqualTo (2));
				Assert.That (page.Rows.Select (r => r.ResultIndex), Is.EqualTo (new[] { 1, 3 }));
				Assert.That (page.Rows.Select (r => r.Summary.UniqueId.Id), Is.EqualTo (new uint[] { 92, 3 }));
				var cached = snapshot.GetCachedPage (reopened, 0, int.MaxValue);
				Assert.That (cached.Rows.Select (r => r.ResultIndex), Is.EqualTo (new[] { 1, 3 }));
				Assert.That (cached.Rows.Select (r => r.Summary.UniqueId.Id), Is.EqualTo (new uint[] { 92, 3 }));
				Assert.That (snapshot.GetMissingEnvelopeUids (reopened).Select (uid => uid.Id), Is.EqualTo (new uint[] { 7, 41 }));
				Assert.That (snapshot.Count, Is.EqualTo (4));
				Assert.That ((await snapshot.GetPageAsync (reopened, client, int.MaxValue, 1)).Rows, Is.Empty);
				await client.Inbox.OpenAsync (FolderAccess.ReadOnly);
				Assert.CatchAsync<InvalidOperationException> (async () => await snapshot.GetPageAsync (reopened, client, 0, 0));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task TestQuerySnapshotChecksGenerationBeforeFirstFetchAsync (bool empty)
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 1, 0));
			Add (commands, "UID SEARCH SEEN", empty ? "* SEARCH\r\n" : "* SEARCH 1\r\n");
			Add (commands, "EXAMINE INBOX", SelectResponse (11, 1, 0));
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			try {
				using var account = new OfflineImapAccount (directory, "test", true);
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, false, false);
				await account.DiscoverFoldersAsync (client);
				var folder = account.GetFolders ().Single ();
				Assert.That (folder.UidValidity, Is.Zero);
				var snapshot = await account.OpenQueryAsync (client, folder.Key, SearchQuery.Seen, new[] { OrderBy.Index });
				await client.Inbox.OpenAsync (FolderAccess.ReadOnly);
				Assert.CatchAsync<InvalidOperationException> (async () => await snapshot.GetPageAsync (client, 0, 1));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task TestQuerySnapshotWithoutSortAsync (bool indexOrder)
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			if (!indexOrder)
				Add (commands, "EXAMINE INBOX", SelectResponse (10, 4, 0));
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 4, 0));
			Add (commands, "UID SEARCH SEEN", "* SEARCH 2 3 4\r\n");
			if (!indexOrder)
				Add (commands, "UID FETCH 2:4 (UID RFC822.SIZE)",
					"* 4 FETCH (UID 4 RFC822.SIZE 200)\r\n* 3 FETCH (UID 3 RFC822.SIZE 100)\r\n* 2 FETCH (UID 2 RFC822.SIZE 200)\r\n");
			const int uid = 4;
			Add (commands, $"UID FETCH {uid} (UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE BODY.PEEK[HEADER.FIELDS (REFERENCES)])", Summary (uid, uid, 0));
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			try {
				using var client = new ImapClient { TagPrefix = 'A' };
				using var account = new OfflineImapAccount (directory, "test", true);
				await ConnectAsync (client, commands, false, false);
				client.Capabilities.Disable (ImapCapability.Sort);
				await account.DiscoverFoldersAsync (client);
				var key = account.GetFolders ().Single ().Key;
				var order = new[] { indexOrder ? OrderBy.ReverseIndex : OrderBy.ReverseSize };
				if (!indexOrder)
					Assert.ThrowsAsync<NotSupportedException> (async () => await account.OpenQueryAsync (client, key, SearchQuery.Seen, order));
				var snapshot = await account.OpenQueryAsync (client, key, SearchQuery.Seen, order,
					indexOrder ? OfflineImapSortFallback.None : OfflineImapSortFallback.FetchMetadata);
				var page = await snapshot.GetPageAsync (client, indexOrder ? 0 : 1, 1);
				Assert.That (snapshot.Count, Is.EqualTo (3));
				Assert.That (page.Rows.Single ().Summary.UniqueId.Id, Is.EqualTo (uid));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestSparseSearchHitPageAsync ()
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 5, 0));
			Add (commands, "UID FETCH 92,41,3 (UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE BODY.PEEK[HEADER.FIELDS (REFERENCES)])",
				Summary (1, 3, 0) + Summary (5, 92, 0));
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			try {
				using var account = new OfflineImapAccount (directory, "test", true);
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, false, false);
				await account.DiscoverFoldersAsync (client);
				var key = account.GetFolders ().Single ().Key;
				var page = await account.RefreshUidPageAsync (client, key, new[] { new UniqueId (10, 92), new UniqueId (10, 41), new UniqueId (10, 3) });
				Assert.That (page.Select (s => s.UniqueId.Id), Is.EqualTo (new uint[] { 92, 3 }));
				Assert.That (account.GetNextPage (key, page[0].Key, 50, SortOrder.Descending), Is.Empty);
				Assert.That (account.GetPreviousPage (key, page[1].Key, 50, SortOrder.Descending), Is.Empty);
				Assert.That (account.GetCachedMembership (page[1].Key).Uid, Is.EqualTo (3));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestSeedDiscoveredMessageUidsAsync ()
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 2, 0));

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var batch = new[] { new UniqueId (41), new UniqueId (10, 7), new UniqueId (41) };

			try {
				Guid folder;
				IList<Guid> keys;
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					using var client = new ImapClient { TagPrefix = 'A' };
					await ConnectAsync (client, commands, false, false);
					await account.DiscoverFoldersAsync (client);
					folder = account.GetFolders ().Single ().Key;

					Assert.Catch<InvalidOperationException> (() => account.SeedMessageUids (folder, 10, batch));
					var remote = await account.OpenReadOnlyFolderAsync (client, folder);
					Assert.Catch<InvalidOperationException> (() => account.SeedMessageUids (folder, 11, new[] { new UniqueId (7) }));
					Assert.Throws<OperationCanceledException> (() => account.SeedMessageUids (folder, 10, batch, new CancellationToken (true)));
					Assert.That (account.GetFolders ().Single ().UidValidity, Is.Zero);

					keys = account.SeedMessageUids (folder, remote.UidValidity, batch);
					Assert.That (keys[0], Is.EqualTo (keys[2]));
					Assert.That (keys[1], Is.Not.EqualTo (keys[0]));
					Assert.That (account.GetCachedMembership (keys[1]).Uid, Is.EqualTo (7));
					Assert.That (account.GetCachedMembership (keys[0]).Fields, Is.EqualTo (MessageSummaryItems.UniqueId));
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				Assert.That (reopened.SeedMessageUids (folder, 10, batch), Is.EqualTo (keys));
				Assert.That (reopened.GetCachedEnvelopeCount (folder), Is.Zero);
				var op = reopened.QueueAddFlags (keys[0], MessageFlags.Seen);
				Assert.That (op.ExpectedUid, Is.EqualTo (41));
				Assert.That (op.ExpectedValidity, Is.EqualTo (10));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestPersistentHeaderIndex ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var fields = new HeaderSet (new[] { "List-Id", "List-Unsubscribe" });
			var batch = Enumerable.Range (1, 512).Select (i => new UniqueId (10, (uint) i)).ToArray ();
			var tail = new[] { new UniqueId (10, 513), new UniqueId (10, 514) };
			const string policy = "lists.v1";
			Guid token;

			try {
				// An unreadable summary field must not prevent header-only indexing.
				SeedDeferredInbox (directory, folder, 514, 256);
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				db.Open ();
				using var command = db.CreateCommand ();
				command.CommandText = @"UPDATE entries SET payload=json_set(payload,'$.HeaderValues',
					json_object('LIST-ID',json_array(),'LIST-UNSUBSCRIBE',json_array())) WHERE kind=1;
					UPDATE entries SET payload=json_set(payload,'$.HeaderValues.LIST-ID',json_array('News'))
						WHERE kind=1 AND json_extract(payload,'$.Uid') IN (1,513);
					UPDATE entries SET payload=json_remove(payload,'$.HeaderValues.LIST-UNSUBSCRIBE')
						WHERE kind=1 AND json_extract(payload,'$.Uid')=514;";
				command.ExecuteNonQuery ();

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					token = account.GetHeaderIndexCoverage (folder, 10, policy).Token;
					Assert.That (account.IndexCachedHeaders (folder, batch, policy, fields, h => h["List-Id"]), Is.Empty);
					using var stop = new CancellationTokenSource ();
					Assert.Throws<OperationCanceledException> (() => account.IndexCachedHeaders (folder, tail, policy, fields, h => {
						stop.Cancel ();
						return h["List-Id"];
					}, stop.Token));
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				Assert.That (reopened.GetHeaderIndexCoverage (folder, 10, policy), Is.EqualTo ((token, 512)));
				Assert.That (reopened.IndexCachedHeaders (folder, batch, policy, fields, h => throw new AssertionException ("Reindexed a warm page.")), Is.Empty);
				Assert.That (reopened.IndexCachedHeaders (folder, tail, policy, fields, h => h["List-Id"]), Is.EqualTo (new[] { tail[1] }));
				Assert.That (reopened.FindIndexedHeaders (folder, 10, policy, "News"), Is.EqualTo (new[] { batch[0], tail[0] }));
				Assert.That (reopened.FindIndexedHeaders (folder, 10, policy, "news"), Is.Empty);
				Assert.That (reopened.GetHeaderIndexCoverage (folder, 10, "lists.v2").Count, Is.Zero);
				Assert.Catch<InvalidOperationException> (() => reopened.GetHeaderIndexCoverage (folder, 11, policy));

				command.CommandText = @"INSERT OR REPLACE INTO entries SELECT kind,key,json_set(payload,'$.Flags',1)
					FROM entries WHERE kind=1 AND json_extract(payload,'$.Uid')=1;";
				command.ExecuteNonQuery ();
				Assert.That (reopened.GetHeaderIndexCoverage (folder, 10, policy), Is.EqualTo ((token, 513)));
				command.CommandText = @"INSERT OR REPLACE INTO entries SELECT kind,key,json_set(payload,'$.HeaderValues.LIST-ID',json_array('Other'))
					FROM entries WHERE kind=1 AND json_extract(payload,'$.Uid')=1;
					UPDATE entries SET payload=json_remove(payload,'$.HeaderValues') WHERE kind=1 AND json_extract(payload,'$.Uid')=2;
					DELETE FROM entries WHERE kind=1 AND json_extract(payload,'$.Uid')=513;";
				command.ExecuteNonQuery ();
				var changed = reopened.GetHeaderIndexCoverage (folder, 10, policy);
				Assert.That (changed.Token, Is.Not.EqualTo (token));
				Assert.That (changed.Count, Is.EqualTo (510));
				Assert.That (reopened.FindIndexedHeaders (folder, 10, policy, "News"), Is.Empty);
				Assert.That (reopened.IndexCachedHeaders (folder, batch, policy, fields, h => h["List-Id"]), Is.EqualTo (new[] { batch[1] }));
				Assert.That (reopened.FindIndexedHeaders (folder, 10, policy, "Other"), Is.EqualTo (new[] { batch[0] }));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestCachedSummaryOrdersAfterLegacyWrites ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, 4, null);
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				db.Open ();
				using var command = db.CreateCommand ();
				command.CommandText = @"UPDATE entries SET payload=json_set(payload,'$.Envelope',$env,'$.Size',$size,
					'$.KnownFlags',$known,'$.HeaderValues',json_object('X-PRIORITY',json_array($priority)))
					WHERE kind=1 AND json_extract(payload,'$.Uid')=$uid";
				for (int uid = 1; uid <= 4; uid++) {
					string sender = uid == 1 ? "\u00e4" : uid == 2 ? "\u00c4" : "z";
					var envelope = new Envelope { Subject = uid == 1 ? "Re: \u00c4" : sender };
					envelope.From.Add (new MimeKit.MailboxAddress ("Name", sender + "@example.org"));
					envelope.To.Add (new MimeKit.MailboxAddress ("Recipient", (uid == 3 ? "z" : "a") + "@example.org"));
					command.Parameters.Clear ();
					command.Parameters.AddWithValue ("$env", uid == 4 ? "invalid" : envelope.ToString ());
					command.Parameters.AddWithValue ("$uid", uid);
					command.Parameters.AddWithValue ("$size", uid == 3 ? 0 : 100);
					command.Parameters.AddWithValue ("$known", uid == 2 ? 0 : (int) MessageFlags.Deleted);
					command.Parameters.AddWithValue ("$priority", uid == 3 ? "1 (high)" : "5");
					command.ExecuteNonQuery ();
				}

				Guid[] keys;
				Func<MimeKit.HeaderList, int> rank = headers => headers?["X-Priority"] == "1 (high)" ? 1 : 0;
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					keys = account.GetSummaries (folder, 0, 4, SortOrder.Ascending).Select (m => m.Key).ToArray ();
					foreach (OfflineImapSummaryOrder field in Enum.GetValues (typeof (OfflineImapSummaryOrder))) {
						bool thirdLast = field == OfflineImapSummaryOrder.Importance || field == OfflineImapSummaryOrder.To;
						Assert.That (account.TryGetCachedSummaryKeys (folder, field, SortOrder.Ascending, false, "test.v1", rank, out var asc), Is.True);
						Assert.That (asc, Is.EqualTo (thirdLast ? new[] { keys[0], keys[1], keys[2] } : new[] { keys[2], keys[0], keys[1] }), field.ToString ());
						Assert.That (account.TryGetCachedSummaryKeys (folder, field, SortOrder.Descending, false, "test.v1", rank, out var desc), Is.True);
						Assert.That (desc, Is.EqualTo (thirdLast ? new[] { keys[2], keys[0], keys[1] } : new[] { keys[0], keys[1], keys[2] }), field.ToString ());
					}
				}

				// A connection without the application collation can update or remove rows.
				command.CommandText = @"INSERT OR REPLACE INTO entries SELECT kind,key,json_set(payload,'$.Size',200)
					FROM entries WHERE kind=1 AND json_extract(payload,'$.Uid')=3;
					DELETE FROM entries WHERE kind=1 AND json_extract(payload,'$.Uid')=1;";
				command.ExecuteNonQuery ();
				using var reopened = new OfflineImapAccount (directory, "test", true);
				Assert.That (reopened.TryGetCachedSummaryKeys (folder, OfflineImapSummaryOrder.Size, SortOrder.Ascending, false, "test.v1", rank, out var changed), Is.True);
				Assert.That (changed, Is.EqualTo (new[] { keys[1], keys[2] }));
				Assert.That (reopened.TryGetCachedSummaryKeys (folder, OfflineImapSummaryOrder.To, SortOrder.Ascending, false, "test.v1", rank, out var recipients), Is.True);
				Assert.That (recipients, Is.EqualTo (new[] { keys[1], keys[2] }));
				Assert.That (reopened.TryGetCachedSummaryKeys (folder, OfflineImapSummaryOrder.Size, SortOrder.Ascending, true, "test.v1", rank, out var visible), Is.True);
				Assert.That (visible, Is.EqualTo (new[] { keys[2] }));
				reopened.QueueAddFlags (keys[2], MessageFlags.Deleted);
				Assert.That (reopened.TryGetCachedSummaryKeys (folder, OfflineImapSummaryOrder.Size, SortOrder.Ascending, true, "test.v1", rank, out var projected), Is.True);
				Assert.That (projected, Is.Empty);
				Assert.That (reopened.TryGetCachedSummaryKeys (folder, OfflineImapSummaryOrder.Importance, SortOrder.Ascending, false, "test.v2", h => -rank (h), out var ranked), Is.True);
				Assert.That (ranked, Is.EqualTo (new[] { keys[2], keys[1] }));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public void TestCachedArrivalOrder (bool legacy)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, 5, null);
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				db.Open ();
				using var command = db.CreateCommand ();
				if (legacy) {
					command.CommandText = "DROP TRIGGER arrival_insert; DROP TRIGGER arrival_update; DROP TRIGGER arrival_delete; DROP TABLE arrival_members";
					command.ExecuteNonQuery ();
				}
				command.CommandText = @"UPDATE entries SET payload=json_set(payload,'$.InternalDate',CASE json_extract(payload,'$.Uid')
					WHEN 1 THEN '2025-01-02T03:04:05.0000002+00:00'
					WHEN 2 THEN '2025-01-01T22:04:05.0000001-05:00'
					WHEN 3 THEN '2025-01-02T03:04:05.0000001Z' END,
					'$.KnownFlags',CASE WHEN json_extract(payload,'$.Uid')=4 THEN 0 ELSE $deleted END)
					WHERE kind=1;
					UPDATE entries SET payload=json_remove(payload,'$.Envelope') WHERE kind=1 AND json_extract(payload,'$.Uid')=5;";
				command.Parameters.AddWithValue ("$deleted", (int) MessageFlags.Deleted);
				command.ExecuteNonQuery ();

				(Guid Key, DateTimeOffset? InternalDate, bool? IsDeleted)[] projected;

				using (var loaded = new OfflineImapAccount (directory, "test")) {
					projected = loaded.GetCachedArrivals (folder, SortOrder.Descending);
					Assert.That (loaded.GetCachedArrivalKeys (folder, SortOrder.Descending, true), Is.EqualTo (projected.Take (3).Select (a => a.Key)));
				}

				using var account = new OfflineImapAccount (directory, "test", true);
				var keys = account.GetSummaries (folder, 0, 5, SortOrder.Ascending).Select (m => m.Key).ToArray ();
				Assert.That (account.GetIndexedInternalDates (folder, 10).Count, Is.EqualTo (legacy ? 0 : 3));
				Assert.That (account.GetCachedArrivalKeys (folder, SortOrder.Ascending, false), Is.EqualTo (new[] { keys[3], keys[1], keys[2], keys[0] }));
				var dates = account.GetIndexedInternalDates (folder, 10);
				Assert.That (dates.Keys, Is.EquivalentTo (new uint[] { 1, 2, 3 }));
				Assert.That (dates[2], Is.EqualTo (dates[3]));
				Assert.That (dates[1] - dates[2], Is.EqualTo (TimeSpan.FromTicks (1)));
				Assert.That (account.GetIndexedInternalDates (folder, 11), Is.Empty);
				Assert.That (account.GetCachedArrivalKeys (folder, SortOrder.Descending, true), Is.EqualTo (new[] { keys[0], keys[1], keys[2] }));
				var arrivals = account.GetCachedArrivals (folder, SortOrder.Descending);
				Assert.That (arrivals, Is.EqualTo (projected));
				Assert.That (arrivals.Select (a => a.Key), Is.EqualTo (new[] { keys[0], keys[1], keys[2], keys[3] }));
				Assert.That (arrivals.Select (a => a.InternalDate), Is.EqualTo (new DateTimeOffset?[] { dates[1], dates[2], dates[3], null }));
				Assert.That (arrivals.Select (a => a.IsDeleted), Is.EqualTo (new bool?[] { false, false, false, null }));
				Assert.Throws<OperationCanceledException> (() => account.GetCachedArrivals (folder, SortOrder.Ascending, new CancellationToken (true)));
				Assert.Throws<ArgumentOutOfRangeException> (() => account.GetCachedArrivals (folder, (SortOrder) 99));
				Assert.Throws<ArgumentException> (() => account.GetCachedArrivals (Guid.Empty, SortOrder.Ascending));
				Assert.Throws<KeyNotFoundException> (() => account.GetCachedArrivals (Guid.NewGuid (), SortOrder.Ascending));

				command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.Flags',$deleted,'$.KnownFlags',$deleted) WHERE kind=1 AND json_extract(payload,'$.Uid')=4";
				command.ExecuteNonQuery ();
				arrivals = account.GetCachedArrivals (folder, SortOrder.Descending);
				Assert.That (arrivals[3].IsDeleted, Is.True);

				command.CommandText = "UPDATE entries SET payload=json_remove(payload,'$.InternalDate') WHERE kind=1 AND json_extract(payload,'$.Uid')=1";
				command.ExecuteNonQuery ();
				Assert.That (account.GetCachedArrivalKeys (folder, SortOrder.Descending, true), Is.EqualTo (new[] { keys[1], keys[2], keys[0] }));
				account.QueueAddFlags (keys[1], MessageFlags.Deleted);
				// A pending flag edit must not deserialize unrelated message payloads to sort by date.
				command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.Size','unreadable') WHERE kind=1 AND json_extract(payload,'$.Uid')=3";
				command.ExecuteNonQuery ();
				Assert.That (account.GetCachedArrivalKeys (folder, SortOrder.Descending, true), Is.EqualTo (new[] { keys[2], keys[0] }));
				arrivals = account.GetCachedArrivals (folder, SortOrder.Ascending);
				Assert.That (arrivals.Select (a => a.Key), Is.EqualTo (new[] { keys[0], keys[3], keys[1], keys[2] }));
				Assert.That (arrivals.Select (a => a.IsDeleted), Is.EqualTo (new bool?[] { false, true, true, false }));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestCachedServerUidsPagePastUnreadableSummaries ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, 2050, 1);
				using var account = new OfflineImapAccount (directory, "test", true);
				var ids = account.GetCachedServerUids (folder, 10);

				Assert.That (ids.Select (uid => uid.Id), Is.EqualTo (Enumerable.Range (1, 2050).Select (i => (uint) i)));
				Assert.That (ids.Validity, Is.EqualTo (10));
				Assert.Catch<InvalidOperationException> (() => account.GetCachedServerUids (folder, 11));
				Assert.Throws<OperationCanceledException> (() => account.GetCachedServerUids (folder, 10, new CancellationToken (true)));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestSeedMessageUidsWithPendingEdit ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				// A scan of folder payloads would fail on UID 1.
				SeedDeferredInbox (directory, folder, 3, 1);
				var batch = new[] { new UniqueId (8), new UniqueId (10, 3) };
				using var account = new OfflineImapAccount (directory, "test", true);
				var existing = account.GetSummaries (folder, 0, 1, SortOrder.Descending).Single ();
				account.QueueAddFlags (existing.Key, MessageFlags.Flagged);

				Assert.Throws<ArgumentException> (() => account.SeedMessageUids (folder, 10, new[] { batch[0], new UniqueId (11, 3) }));
				Assert.Catch<InvalidOperationException> (() => account.SeedMessageUids (folder, 11, new[] { batch[0] }));
				Assert.That (account.GetSummaries (folder, 0, 1, SortOrder.Descending).Single ().Key, Is.EqualTo (existing.Key));

				var keys = account.SeedMessageUids (folder, 10, batch);
				Assert.That (keys[1], Is.EqualTo (existing.Key));
				Assert.That (account.GetCachedMembership (existing.Key).Flags, Is.EqualTo (MessageFlags.Flagged));
				Assert.That (account.GetCachedMembership (existing.Key).Envelope, Is.Not.Null);
				Assert.That (account.GetCachedEnvelopeCount (folder), Is.EqualTo (3));
				var snapshot = account.CreateQuerySnapshot (folder, 10, batch);
				Assert.That (snapshot.GetMissingEnvelopeUids (account).Select (uid => uid.Id), Is.EqualTo (new uint[] { 8 }));
				Assert.That (account.QueueAddFlags (keys[0], MessageFlags.Seen).ExpectedUid, Is.EqualTo (8));
				account.Dispose ();

				using var reopened = new OfflineImapAccount (directory, "test", true);
				Assert.That (reopened.SeedMessageUids (folder, 10, batch), Is.EqualTo (keys));
				Assert.That (reopened.GetCachedMembership (keys[0]).Flags, Is.EqualTo (MessageFlags.Seen));
				Assert.That (reopened.GetCachedMembership (keys[1]).Flags, Is.EqualTo (MessageFlags.Flagged));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestSeedMessageUidsSnapshotStore ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = new OfflineImapFolder { Key = Guid.NewGuid (), UidValidity = 4 };
			var original = new OfflineImapMessage {
				Key = Guid.NewGuid (), FolderKey = folder.Key, Uid = 9, Fields = MessageSummaryItems.Flags,
				Flags = MessageFlags.Answered, Keywords = new List<string> { "kept" }
			};
			var state = new OfflineImapState ();
			state.Folders.Add (folder);
			state.Messages.Add (original);

			try {
				using var account = new OfflineImapAccount (directory, "test", (path, id) => new SummaryStore (state));
				var batch = new[] { new UniqueId (1), new UniqueId (9) };

				Assert.Throws<ArgumentOutOfRangeException> (() => account.SeedMessageUids (folder.Key, 4, new UniqueId[OfflineImapAccount.MembershipSeedBatchSize + 1]));
				var keys = account.SeedMessageUids (folder.Key, 4, batch);
				var cached = account.GetCachedMembership (keys[1]);
				Assert.That (keys[1], Is.EqualTo (original.Key));
				Assert.That (cached.Flags, Is.EqualTo (MessageFlags.Answered));
				Assert.That (cached.Keywords, Is.EqualTo (original.Keywords));
				Assert.That (account.GetCachedMembership (keys[0]).Fields, Is.EqualTo (MessageSummaryItems.UniqueId));
				Assert.That (account.SeedMessageUids (folder.Key, 4, batch), Is.EqualTo (keys));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestDeferredFlagPages ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				// Loading the unrelated message would fail deserialization.
				SeedDeferredInbox (directory, folder, 3, 1);

				using var account = new OfflineImapAccount (directory, "test", true);
				var before = account.GetSummaries (folder, 0, 2, SortOrder.Descending);
				var key = before[0].Key;
				var first = account.QueueAddFlags (key, MessageFlags.Seen);
				var merged = account.QueueAddFlags (key, MessageFlags.Flagged, new[] { "local" });

				Assert.That (merged.Key, Is.EqualTo (first.Key));
				Assert.That (merged.ExpectedUid, Is.EqualTo (3));
				Assert.That (merged.ExpectedValidity, Is.EqualTo (10));
				Assert.That (before[0].Flags, Is.EqualTo (MessageFlags.None));
				Assert.That (account.HasJournalEntries, Is.True);

				var after = account.GetSummaries (folder, 0, 2, SortOrder.Descending);

				Assert.That (after[0].Flags, Is.EqualTo (MessageFlags.Seen | MessageFlags.Flagged));
				Assert.That (after[0].Keywords, Does.Contain ("local"));
				Assert.That (after[1].Flags, Is.EqualTo (MessageFlags.None));

				account.QueueRemoveFlags (key, MessageFlags.Seen);
				account.Dispose ();

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var restored = reopened.GetSummaries (folder, 0, 1, SortOrder.Descending).Single ();

				Assert.That (restored.Flags, Is.EqualTo (MessageFlags.Flagged));
				Assert.That (restored.Keywords, Does.Contain ("local"));
				Assert.That (reopened.HasJournalEntries, Is.True);

				reopened.QueueAddFlags (key, MessageFlags.Seen);
				reopened.Dispose ();

				using var again = new OfflineImapAccount (directory, "test", true);

				Assert.That (again.GetSummaries (folder, 0, 1, SortOrder.Descending).Single ().Flags, Is.EqualTo (MessageFlags.Flagged | MessageFlags.Seen));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test, Explicit]
		public void BenchmarkFirstOfflineFlagEdit ()
		{
			const int count = 500000;
			const double mib = 1024 * 1024;
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, count, null);

				using var account = new OfflineImapAccount (directory, "test", deferMessageLoad: true);
				var page = account.GetSummaries (folder, 0, 50, SortOrder.Descending);

				Assert.That (account.HasJournalEntries, Is.False);
				Assert.That (page[0].Flags, Is.EqualTo (MessageFlags.None));

				using var host = System.Diagnostics.Process.GetCurrentProcess ();
				long before = host.WorkingSet64;
				var timer = new System.Diagnostics.Stopwatch ();
				long allocated = GC.GetAllocatedBytesForCurrentThread ();

				timer.Start ();
				account.QueueAddFlags (page[0].Key, MessageFlags.Seen);
				timer.Stop ();

				allocated = GC.GetAllocatedBytesForCurrentThread () - allocated;
				host.Refresh ();

				TestContext.Out.WriteLine ($"First edit: {timer.Elapsed.TotalMilliseconds:F1} ms; {allocated / mib:F1} MiB allocated; working set {before / mib:F1} -> {host.WorkingSet64 / mib:F1} MiB; peak {host.PeakWorkingSet64 / mib:F1} MiB.");
				Assert.That (account.HasJournalEntries, Is.True);
				Assert.That (account.GetSummaries (folder, 0, 1, SortOrder.Descending).Single ().Flags, Is.EqualTo (MessageFlags.Seen));

				account.Dispose ();
				allocated = GC.GetAllocatedBytesForCurrentThread ();
				timer.Restart ();

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var restored = reopened.GetSummaries (folder, 0, 50, SortOrder.Descending);

				timer.Stop ();
				allocated = GC.GetAllocatedBytesForCurrentThread () - allocated;

				TestContext.Out.WriteLine ($"Reopen through first 50: {timer.Elapsed.TotalMilliseconds:F1} ms; {allocated / mib:F1} MiB allocated.");
				Assert.That (restored[0].Flags, Is.EqualTo (MessageFlags.Seen));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (400)]
		[TestCase (400, true)]
		[TestCase (400, false, true)]
		[TestCase (400, true, true)]
		[TestCase (500000, Explicit = true, TestName = "BenchmarkReconnectPendingFlag")]
		[TestCase (500000, false, true, Explicit = true, TestName = "BenchmarkReconnectPendingFlagPage")]
		public async Task TestReconnectPendingFlagAsync (int count, bool modified = false, bool firstPage = false)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox);
			if (firstPage) {
				const string fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, 5));
				Add (commands, $"FETCH {count - 49}:{count} {fields}", string.Concat (Enumerable.Range (count - 49, 50)
					.Select (id => Summary (id, id, 5).Replace ("FLAGS ()", "FLAGS (\\Flagged)"))));
			}
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, 5));
			Add (commands, "SELECT INBOX (CONDSTORE)", SelectResponse (10, count, modified ? 6 : 5) + "* OK [PERMANENTFLAGS (\\Seen)] flags\r\n* OK [ALERT] replay selected\r\n", "OK [READ-WRITE] selected");
			Add (commands, $"UID STORE {count} (UNCHANGEDSINCE 5) +FLAGS.SILENT (\\Seen)", "", modified ? $"OK [MODIFIED {count}] conflict" : "OK stored");

			try {
				SeedDeferredInbox (directory, folder, count, !modified && count == 400 ? 1 : null);

				using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ())) {
					db.Open ();

					using var command = db.CreateCommand ();
					command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.ModSeq',5) WHERE kind=1 AND key=printf('%032x',$uid)";
					command.Parameters.AddWithValue ("$uid", count);
					command.ExecuteNonQuery ();
				}

				using (var offline = new OfflineImapAccount (directory, "test", true)) {
					var message = offline.GetSummaries (folder, 0, 1, SortOrder.Descending).Single ();
					offline.QueueAddFlags (message.Key, MessageFlags.Seen);
				}

				using var account = new OfflineImapAccount (directory, "test", true);
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, true, false, true);
				using var stop = new CancellationTokenSource (TimeSpan.FromMinutes (5));
				var timer = new System.Diagnostics.Stopwatch ();
				TimeSpan selected = TimeSpan.Zero;

				client.Alert += (sender, args) => {
					selected = timer.Elapsed;

					if (firstPage) {
						var visible = account.GetSummaries (folder, 0, 1, SortOrder.Descending).Single ();

						Assert.That (visible.Flags, Is.EqualTo (MessageFlags.Flagged | MessageFlags.Seen));
						Assert.That (visible.Envelope.Subject, Is.EqualTo ($"message {count}"));
					}
				};
				var options = new OfflineImapSyncOptions (_ => Task.FromResult (client)) {
					UseIdle = false, FirstPageOrder = firstPage ? new[] { OrderBy.ReverseIndex } : null
				};

				timer.Start ();

				var worker = account.RunAsync (options, stop.Token);

				try {
					if (worker.IsCompleted)
						await worker;

					timer.Stop ();

					Assert.That (selected, Is.GreaterThan (TimeSpan.Zero));
					Assert.That (account.HasJournalEntries, Is.EqualTo (modified));

					using var host = System.Diagnostics.Process.GetCurrentProcess ();
					TestContext.Out.WriteLine ($"{count} cached messages: through writable SELECT {selected.TotalMilliseconds:F0} ms; selected through poll wait {(timer.Elapsed - selected).TotalMilliseconds:F0} ms; peak {host.PeakWorkingSet64 / 1048576.0:F1} MiB.");
				} finally {
					stop.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}

				account.Dispose ();

				using var saved = new OfflineImapAccount (directory, "test", true);

				Assert.That (saved.HasJournalEntries, Is.EqualTo (modified));

				if (modified)
					Assert.That (saved.GetSnapshot ().Operations.Single ().Status, Is.EqualTo (OfflineImapOperationStatus.Conflict));

				var expected = modified ? MessageFlags.None : MessageFlags.Seen;

				Assert.That (saved.GetSummaries (folder, 0, 1, SortOrder.Descending).Single ().Flags, Is.EqualTo (firstPage ? expected | MessageFlags.Flagged : expected));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public void TestQueueCopyWithoutLoadingUnrelatedRows (bool move)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var trash = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, inbox, 3, 1);
				SeedDeferredFolder (directory, trash, "Trash", FolderAttributes.Trash, 1, 3, null);
				using var account = new OfflineImapAccount (directory, "test", true);
				var source = account.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ();
				account.QueueAddFlags (source.Key, MessageFlags.Seen);
				var op = account.QueueCopy (source.Key, trash, move);
				Assert.That (op.ExpectedUid, Is.EqualTo (3));
				Assert.That (op.ExpectedValidity, Is.EqualTo (10));
				Assert.That (op.DestinationValidity, Is.EqualTo (10));
				Assert.That (account.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ().UniqueId.Id, Is.EqualTo (move ? 2 : 3));
				account.Dispose ();

				using var reopened = new OfflineImapAccount (directory, "test", true);
				Assert.That (reopened.HasJournalEntries, Is.True);
				Assert.That (reopened.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ().UniqueId.Id, Is.EqualTo (move ? 2 : 3));
				var pending = reopened.GetSummaries (trash, 0, 1, SortOrder.Ascending, op.ResultKey).Single ();
				Assert.That (pending.Key, Is.EqualTo (op.ResultKey));
				Assert.That (pending.Index, Is.EqualTo (1));
				Assert.That (pending.Flags, Is.EqualTo (MessageFlags.Seen));
				Assert.That (pending.UniqueId.IsValid, Is.False);
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (100)]
		[TestCase (100, false)]
		[TestCase (100, true, true)]
		[TestCase (500000, Explicit = true, TestName = "BenchmarkPendingFlagAndMove")]
		public async Task TestPendingFlagAndMoveAsync (int count, bool move = true, bool collision = false)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var trash = Guid.NewGuid ();
			var commands = CreateCommands ();
			var source = count - 1;
			Add (commands, "SELECT INBOX (CONDSTORE)", SelectResponse (10, count, 5) + "* OK [PERMANENTFLAGS (\\Seen)] flags\r\n", "OK [READ-WRITE] selected");
			Add (commands, $"UID STORE {count} +FLAGS.SILENT (\\Seen)", "");
			Add (commands, "STATUS Trash (UIDVALIDITY)", "* STATUS Trash (UIDVALIDITY 10)\r\n");
			if (move)
				Add (commands, "SELECT INBOX (CONDSTORE)", SelectResponse (10, count, 5), "OK [READ-WRITE] selected");
			else
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, 5));
			Add (commands, $"UID FETCH {source} (UID FLAGS MODSEQ)", $"* {source} FETCH (UID {source} FLAGS () MODSEQ (5))\r\n");
			Add (commands, $"UID {(move ? "MOVE" : "COPY")} {source} Trash", move ? $"* {source} EXPUNGE\r\n" : "", $"OK [COPYUID 10 {source} {(collision ? 1 : 2)}] completed");

			try {
				SeedDeferredInbox (directory, inbox, count, count == 100 && !collision ? 1 : null);
				SeedDeferredFolder (directory, trash, "Trash", FolderAttributes.Trash, 1, count, null);
				Guid result;
				using (var offline = new OfflineImapAccount (directory, "test", true)) {
					var rows = offline.GetSummaries (inbox, 0, 2, SortOrder.Descending);
					offline.QueueAddFlags (rows[0].Key, MessageFlags.Seen);
					var allocated = GC.GetTotalAllocatedBytes (true);
					var timer = System.Diagnostics.Stopwatch.StartNew ();
					result = offline.QueueCopy (rows[1].Key, trash, move).ResultKey;
					TestContext.Out.WriteLine ($"Queue move: {timer.ElapsedMilliseconds} ms, {(GC.GetTotalAllocatedBytes (true) - allocated) / 1048576.0:F1} MiB allocated.");
				}

				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, true, false);
				var before = GC.GetTotalAllocatedBytes (true);
				var watch = System.Diagnostics.Stopwatch.StartNew ();
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					var page = account.GetSummaries (inbox, 0, 50, SortOrder.Descending);
					TestContext.Out.WriteLine ($"Reopen through first 50: {watch.ElapsedMilliseconds} ms, {(GC.GetTotalAllocatedBytes (true) - before) / 1048576.0:F1} MiB allocated.");
					Assert.That (page.Count, Is.EqualTo (50));
					Assert.That (page[0].Flags, Is.EqualTo (MessageFlags.Seen));
					Assert.That (page[1].UniqueId.Id, Is.EqualTo (move ? count - 2 : source));
					before = GC.GetTotalAllocatedBytes (true);
					watch.Restart ();
					await account.ReplayAsync (client);
					TestContext.Out.WriteLine ($"Replay: {watch.ElapsedMilliseconds} ms, {(GC.GetTotalAllocatedBytes (true) - before) / 1048576.0:F1} MiB allocated.");
					Assert.That (account.HasJournalEntries, Is.EqualTo (collision));
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				if (collision) {
					Assert.That (reopened.GetSnapshot ().Operations.Single ().Status, Is.EqualTo (OfflineImapOperationStatus.Uncertain));
					return;
				}
				var saved = reopened.GetSummaries (inbox, 0, 2, SortOrder.Descending);
				Assert.That (saved[0].Flags, Is.EqualTo (MessageFlags.Seen));
				Assert.That (saved[1].UniqueId.Id, Is.EqualTo (move ? count - 2 : source));
				var moved = reopened.GetSummaries (trash, 0, 1, SortOrder.Descending).Single ();
				Assert.That (moved.Key, Is.EqualTo (result));
				Assert.That (moved.UniqueId, Is.EqualTo (new UniqueId (10, 2)));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestQueuedRenamePreservesDescendantCollisions ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var parent = Guid.NewGuid ();
			var child = Guid.NewGuid ();
			try {
				SeedDeferredInbox (directory, Guid.NewGuid (), 1, 1);
				SeedDeferredFolder (directory, parent, "Work", FolderAttributes.None, 1, 1, null);
				SeedDeferredFolder (directory, child, "Work.Old", FolderAttributes.None, 1, 2, null);

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					account.QueueRenameFolder (parent, "Filed", '.');
					Assert.Catch<InvalidOperationException> (() => account.QueueCreateFolder (parent, "Old", '.'));
					account.QueueRenameFolder (child, "New", '.');
					account.QueueCreateFolder (parent, "Old", '.');
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var folders = reopened.GetFolders ();
				Assert.That (folders.Single (f => f.Key == child).FullName, Is.EqualTo ("Filed.New"));
				Assert.That (folders.Count (f => f.FullName == "Filed.Old"), Is.EqualTo (1));
				Assert.Catch<InvalidOperationException> (() => reopened.QueueCreateFolder (parent, "New", '.'));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		static bool FlagFilingResult (int index, int transfers)
		{
			return index == 0 || (transfers != 3 && index % 2 == 0);
		}

		[Test]
		public void TestInterleavedCopyBranches ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var trash = Guid.NewGuid ();
			try {
				SeedDeferredInbox (directory, inbox, 3, 1);
				SeedDeferredFolder (directory, trash, "Trash", FolderAttributes.Trash, 1, 3, null);
				using var account = new OfflineImapAccount (directory, "test", true);
				var sources = account.GetSummaries (inbox, 0, 2, SortOrder.Descending);
				var first = account.QueueCopy (sources[0].Key, trash, false).ResultKey;
				var middle = account.QueueCopy (sources[1].Key, trash, true).ResultKey;
				account.QueueAddFlags (sources[0].Key, MessageFlags.Seen);
				var last = account.QueueCopy (sources[0].Key, trash, false).ResultKey;
				account.QueueAddFlags (new[] { first, middle }, MessageFlags.Flagged);

				for (int pass = 0; pass < 2; pass++) {
					using var reopened = pass == 1 ? new OfflineImapAccount (directory, "test", true) : null;
					var rows = (reopened ?? account).GetSummaries (trash, 1, 3, SortOrder.Ascending);
					Assert.That (rows.Select (row => row.Key), Is.EqualTo (new[] { first, middle, last }));
					Assert.That (rows.Select (row => row.Flags), Is.EqualTo (new[] { MessageFlags.Flagged, MessageFlags.Flagged, MessageFlags.Seen }));
					if (pass == 0)
						account.Dispose ();
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (500, 3, TestName = "BenchmarkInterleavedFilingSmall")]
		[TestCase (500000, 3, Explicit = true, TestName = "BenchmarkInterleavedFiling")]
		[TestCase (500, 50, TestName = "BenchmarkInterleavedFiling50Small")]
		[TestCase (500000, 50, Explicit = true, TestName = "BenchmarkInterleavedFiling50")]
		[TestCase (500000, 500, Explicit = true, TestName = "BenchmarkInterleavedFiling500")]
		[TestCase (500, 50, true, false, TestName = "ReconnectFiling50Small")]
		[TestCase (500, 50, true, true, TestName = "ReconnectFiling50ExpungeSmall")]
		[TestCase (500000, 50, true, false, Explicit = true, TestName = "ReconnectFiling50")]
		[TestCase (500000, 50, true, true, Explicit = true, TestName = "ReconnectFiling50Expunge")]
		[TestCase (500000, 50, true, false, 5, Explicit = true, TestName = "BenchmarkInteractiveReadDuringReplay")]
		[TestCase (100, 50, true, false, 1, TestName = "TestInteractiveReadDuringReplay")]
		public async Task TestInterleavedFilingAsync (int count, int transfers, bool reconnect = false, bool expunge = false, int latency = 0)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var trash = Guid.NewGuid ();
			var commands = CreateCommands ();

			var sourceUids = Enumerable.Range (0, transfers + 1).Where (i => i == transfers || i % 2 != 0).Select (i => count - i).ToArray ();
			int shift = expunge ? 1 : 0, exists = count - shift;

			if (reconnect) {
				const string fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
				Add (commands, ListCommand, Inbox + "* LIST (\\Trash) \".\" Trash\r\n");
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, exists, 5 + shift));
				Add (commands, $"FETCH {exists - 49}:{exists} {fields}", string.Concat (Enumerable.Range (count - 49, 50).Select (uid => Summary (uid - shift, uid, 5))));
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, exists, 5 + shift) + "* OK [ALERT] page ready\r\n");
				if (expunge) {
					Add (commands, "UID SEARCH RETURN (ALL) ALL", $"* ESEARCH UID ALL 2:{count}\r\n");
					Add (commands, "UID SEARCH RETURN (ALL) MODSEQ 6", "* ESEARCH UID\r\n");
				}
				Add (commands, "EXAMINE Trash (CONDSTORE)", SelectResponse (10, 1, 5));
			}

			for (int i = 0; i < transfers; i++) {
				bool move = i % 2 == 0;

				// Process highest UIDs first: earlier expunges are above this sequence number.
				int uid = count - i;

				if (i == 0 ? !reconnect : !FlagFilingResult (i - 1, transfers))
					Add (commands, "STATUS Trash (UIDVALIDITY)", "* STATUS Trash (UIDVALIDITY 10)\r\n");
				Add (commands, (move ? "SELECT" : "EXAMINE") + " INBOX (CONDSTORE)", SelectResponse (10, exists, 5 + count - exists),
					move ? "OK [READ-WRITE] selected" : "OK [READ-ONLY] selected");
				Add (commands, $"UID FETCH {uid} (UID FLAGS MODSEQ)", $"* {uid - shift} FETCH (UID {uid} FLAGS () MODSEQ (5))\r\n" +
					(latency != 0 && i == 0 ? "* OK [ALERT] request body\r\n" : ""));
				Add (commands, $"UID {(move ? "MOVE" : "COPY")} {uid} Trash", move ? $"* {uid - shift} EXPUNGE\r\n" : "", $"OK [COPYUID 10 {uid} {2 + i}] completed");

				if (move)
					exists--;

				if (latency != 0 && i == 0)
					AddReaderSection (commands, "1", "Content-Type: text/html\r\n\r\n", "interactive", exists, count - transfers);

				if (FlagFilingResult (i, transfers)) {
					Add (commands, "SELECT Trash (CONDSTORE)", SelectResponse (10, 2 + i, 6 + 2 * i) + "* OK [PERMANENTFLAGS (\\Flagged)] flags\r\n", "OK [READ-WRITE] selected");
					Add (commands, $"UID STORE {2 + i} +FLAGS.SILENT (\\Flagged)", "");
				}
			}

			try {
				// Only the selected rows and the one neighbor displayed after filing
				// can be deserialized. Timing alone cannot detect an unrelated read.
				SeedDeferredInbox (directory, inbox, count, null, count - transfers);
				SeedDeferredFolder (directory, trash, "Trash", FolderAttributes.Trash, 1, count, null);

				var keys = new Guid[transfers];
				var flags = Enumerable.Range (0, transfers).Select (i => FlagFilingResult (i, transfers) ? MessageFlags.Flagged : MessageFlags.None).ToArray ();
				var timer = System.Diagnostics.Stopwatch.StartNew ();
				long before = GC.GetTotalAllocatedBytes (true);

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					var rows = account.GetSummaries (inbox, 0, transfers, SortOrder.Descending);

					for (int i = 0; i < keys.Length; i++) {
						keys[i] = account.QueueCopy (rows[i].Key, trash, move: i % 2 == 0).ResultKey;

						if (FlagFilingResult (i, transfers))
							account.QueueAddFlags (keys[i], MessageFlags.Flagged);
					}
				}

				TestContext.Out.WriteLine ($"Enqueue: {timer.ElapsedMilliseconds} ms, {(GC.GetTotalAllocatedBytes (true) - before) / 1048576.0:F1} MiB allocated.");

				timer.Restart ();
				before = GC.GetTotalAllocatedBytes (true);

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					int pageSize = Math.Min (50, transfers);
					var pending = account.GetSummaries (trash, 1, pageSize, SortOrder.Ascending);

					TestContext.Out.WriteLine ($"Reopen and read: {timer.ElapsedMilliseconds} ms, {(GC.GetTotalAllocatedBytes (true) - before) / 1048576.0:F1} MiB allocated.");
					Assert.That (pending.Select (row => row.Key), Is.EqualTo (keys.Take (pageSize)));
					Assert.That (pending.Select (row => row.Flags), Is.EqualTo (flags.Take (pageSize)));
					Assert.That (pending.All (row => !row.UniqueId.IsValid), Is.True);
					Assert.That (account.GetSummaries (inbox, 0, sourceUids.Length, SortOrder.Descending).Select (row => row.UniqueId.Id), Is.EqualTo (sourceUids));

					using var client = new ImapClient { TagPrefix = 'A' };

					await ConnectAsync (client, commands, true, false, reconnect, new LatencyReplayStream (commands, latency));

					timer.Restart ();
					before = GC.GetTotalAllocatedBytes (true);

					if (reconnect) {
						account.SetWatchedFolder (inbox);

						long pageTime = -1;
						var readKey = account.GetSummaries (inbox, 0, sourceUids.Length, SortOrder.Descending).Last ().Key;
						Task<long> read = null;

						client.Alert += (sender, args) => {
							if (args.Message == "request body") {
								read = TimeBodyReadAsync (account, readKey);
								return;
							}

							var visible = account.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ();

							Assert.That (visible.Envelope.Subject, Is.EqualTo ($"message {count - 1}"));

							var moved = account.GetSummaries (trash, 1, 1, SortOrder.Ascending).Single ();

							Assert.That (moved.Key, Is.EqualTo (keys[0]));
							Assert.That (moved.Envelope.Subject, Is.EqualTo ($"message {count}"));
							Assert.That (moved.UniqueId.IsValid, Is.False);
							Assert.That (moved.Flags, Is.EqualTo (MessageFlags.Flagged));

							pageTime = timer.ElapsedMilliseconds;
						};

						var options = new OfflineImapSyncOptions (_ => Task.FromResult (client)) {
							FirstPageOrder = new[] { OrderBy.ReverseIndex }, UseIdle = false
						};
						using var stop = new CancellationTokenSource ();
						var worker = account.RunAsync (options, stop.Token);

						try {
							// The scripted transport completes inline until the worker reaches its poll wait.
							if (worker.IsCompleted)
								await worker;

							if (latency != 0) {
								Assert.That (read, Is.Not.Null);
								TestContext.Out.WriteLine ($"Interactive body read: {await read.WaitAsync (TimeSpan.FromSeconds (10))} ms ({latency} ms per response).");
							}

							Assert.That (pageTime, Is.GreaterThanOrEqualTo (0));
							TestContext.Out.WriteLine ($"Worker page: {pageTime} ms; through poll wait: {timer.ElapsedMilliseconds} ms.");
						} finally {
							stop.Cancel ();

							if (!worker.IsFaulted)
								Assert.CatchAsync<OperationCanceledException> (async () => await worker);
						}
					} else {
						await account.ReplayAsync (client);

						TestContext.Out.WriteLine ($"Replay: {timer.ElapsedMilliseconds} ms, {(GC.GetTotalAllocatedBytes (true) - before) / 1048576.0:F1} MiB allocated.");
					}

					Assert.That (account.HasJournalEntries, Is.False);
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var filed = reopened.GetSummaries (trash, 1, transfers + 1, SortOrder.Ascending);

				Assert.That (filed.Select (row => row.Key), Is.EqualTo (keys));
				Assert.That (filed.Select (row => row.UniqueId), Is.EqualTo (Enumerable.Range (2, transfers).Select (uid => new UniqueId (10, (uint) uid))));
				Assert.That (filed.Select (row => row.Flags), Is.EqualTo (flags));
				Assert.That (reopened.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ().Index, Is.EqualTo (exists - 1));
				Assert.That (reopened.GetSummaries (inbox, 0, sourceUids.Length, SortOrder.Descending).Select (row => row.UniqueId.Id), Is.EqualTo (sourceUids));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task TestUncertainMoveDoesNotReplayAfterReopenAsync (bool interrupted)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var trash = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, inbox, 20, 1);
				SeedDeferredFolder (directory, trash, "Trash", FolderAttributes.Trash, 1, 20, null);

				OfflineImapOperation move;

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					var source = account.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ();

					move = account.QueueCopy (source.Key, trash, move: true);
					account.QueueAddFlags (move.ResultKey, MessageFlags.Flagged);

					if (!interrupted) {
						var commands = CreateCommands ();
						Add (commands, "STATUS Trash (UIDVALIDITY)", "* STATUS Trash (UIDVALIDITY 10)\r\n");
						Add (commands, "SELECT INBOX (CONDSTORE)", SelectResponse (10, 20, 5), "OK [READ-WRITE] selected");
						Add (commands, "UID FETCH 20 (UID FLAGS MODSEQ)", "* 20 FETCH (UID 20 FLAGS () MODSEQ (5))\r\n");
						Add (commands, "UID MOVE 20 Trash", "* 20 EXPUNGE\r\n", "OK moved without COPYUID");

						using var client = new ImapClient { TagPrefix = 'A' };

						await ConnectAsync (client, commands, true, false);
						await account.ReplayAsync (client);
					}
				}

				if (interrupted) {
					// The server may have completed MOVE before the process died.
					using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
					db.Open ();

					using var command = db.CreateCommand ();
					command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.Status',$status) WHERE kind=2 AND json_extract(payload,'$.Key')=$key";
					command.Parameters.AddWithValue ("$key", move.Key.ToString ());
					command.Parameters.AddWithValue ("$status", (int) OfflineImapOperationStatus.InFlight);
					Assert.That (command.ExecuteNonQuery (), Is.EqualTo (1));
				}

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					using var client = new ImapClient { TagPrefix = 'A' };

					await ConnectAsync (client, CreateCommands (), true, false); // No replay command permitted.
					await account.ReplayAsync (client);

					using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
					db.Open ();

					using var command = db.CreateCommand ();
					command.CommandText = "SELECT json_extract(payload,'$.Status') FROM entries WHERE kind=2 AND json_extract(payload,'$.Key')=$key";
					command.Parameters.AddWithValue ("$key", move.Key.ToString ());

					Assert.That (command.ExecuteScalar (), Is.EqualTo ((int) OfflineImapOperationStatus.Uncertain));

					account.ResolveOperation (move.Key, OfflineImapResolution.ConfirmApplied, new UniqueId (10, 37));
				}

				// Resolution and binding must survive another restart. UID 37 is
				// message number 2 in Trash, not the original UID or sequence number.
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					var commands = CreateCommands ();
					Add (commands, "SELECT Trash (CONDSTORE)", SelectResponse (10, 2, 6) + "* OK [PERMANENTFLAGS (\\Flagged)] flags\r\n", "OK [READ-WRITE] selected");
					Add (commands, "UID STORE 37 +FLAGS.SILENT (\\Flagged)", "");

					using var client = new ImapClient { TagPrefix = 'A' };

					await ConnectAsync (client, commands, true, false);
					await account.ReplayAsync (client);

					Assert.That (account.HasJournalEntries, Is.False);
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);

				Assert.That (reopened.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ().UniqueId.Id, Is.EqualTo (19));

				var filed = reopened.GetSummaries (trash, 1, 2, SortOrder.Ascending).Single ();

				Assert.That (filed.Key, Is.EqualTo (move.ResultKey));
				Assert.That (filed.UniqueId, Is.EqualTo (new UniqueId (10, 37)));
				Assert.That (filed.Flags, Is.EqualTo (MessageFlags.Flagged));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestFolderRediscoveryDoesNotLoadUnrelatedMessagesAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var old = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, inbox, 20, 1);
				SeedDeferredFolder (directory, old, "Old", FolderAttributes.None, 300, 20, null);
				var commands = CreateCommands ();
				Add (commands, ListCommand, Inbox + "* LIST (\\HasChildren) \".\" Parent\r\n* LIST (\\HasNoChildren) \".\" Parent.Old\r\n");
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, false, false);

				using (var account = new OfflineImapAccount (directory, "test", true))
					await account.DiscoverFoldersAsync (client);

				using var reopened = new OfflineImapAccount (directory, "test", true);
				Assert.That (reopened.GetFolders ().Select (f => f.FullName), Is.EquivalentTo (new[] { "INBOX", "Parent", "Parent.Old" }));
				Assert.That (reopened.GetCachedMembership (Guid.Parse ("00000000-0000-0000-0000-000000000140")), Is.Null);
				Assert.That (reopened.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ().UniqueId.Id, Is.EqualTo (20));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestSubscriptionDoesNotLoadUnrelatedMessagesAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, inbox, 20, 1);

				using (var account = new OfflineImapAccount (directory, "test", true))
					account.QueueSubscription (inbox, false);

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					Assert.That (account.GetFolders ().Single ().Attributes.HasFlag (FolderAttributes.Subscribed), Is.False);

					var commands = CreateCommands ();
					Add (commands, "STATUS INBOX (UIDVALIDITY)", "* STATUS INBOX (UIDVALIDITY 10)\r\n");
					Add (commands, "UNSUBSCRIBE INBOX", "");

					using var client = new ImapClient { TagPrefix = 'A' };

					await ConnectAsync (client, commands, true, false);
					await account.ReplayAsync (client);

					Assert.That (account.HasJournalEntries, Is.False);
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);

				Assert.That (reopened.GetFolders ().Single ().Attributes.HasFlag (FolderAttributes.Subscribed), Is.False);
				Assert.That (reopened.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ().UniqueId.Id, Is.EqualTo (20));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestDeferredDraftReplacementAndExpungeAsync ()
		{
			const string original = "From: user@example.org\r\nTo: me@example.org\r\nDate: Fri, 1 Jan 2021 00:00:00 +0000\r\nMessage-Id: <test@example.org>\r\nSubject: offline\r\n\r\noriginal\r\n";
			var edited = original.Replace ("original", "edited");
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, inbox, 20, 1);
				Guid result;
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					using var first = new MemoryStream (Encoding.ASCII.GetBytes (original));
					using var second = new MemoryStream (Encoding.ASCII.GetBytes (edited));
					var draft = account.QueueAppend (inbox, first, MessageFlags.Draft);
					result = account.QueueReplaceDraft (draft.ResultKey, second).ResultKey;
					account.QueueAddFlags (result, MessageFlags.Deleted);
				}

				var commands = CreateCommands ();
				Add (commands, "STATUS INBOX (UIDVALIDITY)", "* STATUS INBOX (UIDVALIDITY 10)\r\n");
				Add (commands, $"APPEND INBOX (\\Draft) {{{original.Length}+}}\r\n{original}", "", "OK [APPENDUID 10 101] appended");
				void SelectInbox (int modseq) => Add (commands, "SELECT INBOX (CONDSTORE)", SelectResponse (10, 21, modseq) + "* OK [PERMANENTFLAGS (\\Draft \\Deleted)] flags\r\n", "OK [READ-WRITE] selected");
				SelectInbox (6);
				Add (commands, "UID FETCH 101 (UID FLAGS MODSEQ)", "* 21 FETCH (UID 101 FLAGS (\\Draft) MODSEQ (6))\r\n");
				Add (commands, $"UID REPLACE 101 INBOX (\\Draft) {{{edited.Length}+}}\r\n{edited}", "* 21 EXPUNGE\r\n* 21 EXISTS\r\n", "OK [APPENDUID 10 109] replaced");
				SelectInbox (7);
				Add (commands, "UID STORE 109 +FLAGS.SILENT (\\Deleted)", "");
				SelectInbox (8);
				Add (commands, "UID FETCH 109 (UID FLAGS MODSEQ)", "* 21 FETCH (UID 109 FLAGS (\\Draft \\Deleted) MODSEQ (8))\r\n");
				Add (commands, "UID EXPUNGE 109", "* 21 EXPUNGE\r\n");
				Add (commands, "UID FETCH 109 (UID FLAGS MODSEQ)", "");
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, true, false);
				client.Capabilities.Add (ImapCapability.Replace);
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					await account.ReplayAsync (client);
					Assert.That (account.HasJournalEntries, Is.False);
				}

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					var page = account.GetSummaries (inbox, 0, 2, SortOrder.Descending);
					Assert.That (page.Select (row => row.UniqueId.Id), Is.EqualTo (new[] { 109, 20 }));
					Assert.That (page[0].Key, Is.EqualTo (result));
					Assert.That (page[0].Flags, Is.EqualTo (MessageFlags.Draft | MessageFlags.Deleted));
					account.QueueExpunge (result);
					await account.ReplayAsync (client);
					Assert.That (account.HasJournalEntries, Is.False);
				}
				using var reopened = new OfflineImapAccount (directory, "test", true);
				Assert.That (reopened.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ().UniqueId.Id, Is.EqualTo (20));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestScrollEnrichesOnlyMissingSummariesAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var commands = CreateCommands ();
			var headers = new HeaderSet (new[] { "List-Id" });
			var policy = new OfflineImapSummaryPolicy (previews: true, headers: headers);
			var archive = Guid.NewGuid ();
			const string fields = "(UID PREVIEW BODY.PEEK[HEADER.FIELDS (LIST-ID)])";
			const string absent = "BODY[HEADER.FIELDS (LIST-ID)] {2}\r\n\r\n";

			const string folders = Inbox + "* LIST (\\HasNoChildren) \".\" Archive\r\n";
			Add (commands, ListCommand, folders);
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 200, 5));
			Add (commands, "EXAMINE Archive (CONDSTORE)", SelectResponse (10, 1, 5));
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 200, 5));
			Add (commands, "UID FETCH 40:41 " + fields, $"* 40 FETCH (UID 40 PREVIEW \"older\" {absent})\r\n* 41 FETCH (UID 41 PREVIEW NIL {absent})\r\n");
			Add (commands, "UID FETCH 42 " + fields, $"* 42 FETCH (UID 42 PREVIEW \"another\" {absent})\r\n");

			try {
				SeedDeferredInbox (directory, folder, 200, 1);
				SeedDeferredFolder (directory, archive, "Archive", FolderAttributes.HasNoChildren, 1, 200, null);
				using var account = new OfflineImapAccount (directory, "test", true, new OfflineImapSummaryPolicy (MessageSummaryItems.Size));
				account.SetSummaryPolicy (folder, policy);
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, true, false);
				client.Capabilities.Add (ImapCapability.Preview);
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				var options = new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false };
				account.RequestSummaryPage (folder, new[] { new UniqueId (9, 40) });
				var worker = account.RunAsync (options, stop.Token);

				try {
					for (uint start = 40; start <= 41; start++) {
						var revision = account.Revision;
						account.RequestSummaryPage (folder, new[] { new UniqueId (10, start), new UniqueId (10, start + 1) });
						var changed = account.WaitForChangeAsync (revision, stop.Token);
						await await Task.WhenAny (changed, worker);
					}

					var rows = account.GetSummaries (folder, 39, 3, SortOrder.Ascending);
					Assert.That (rows.Select (m => m.PreviewText), Is.EqualTo (new string[] { "older", null, "another" }));
					Assert.That (rows.All (m => m.FetchedHeaders.Contains ("List-Id")), Is.True);
				} finally {
					stop.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}

				account.Dispose ();
				using var reader = new OfflineImapAccount (directory, "test", true);
				var saved = reader.GetSummaryPolicy (folder);
				Assert.That (saved.Previews, Is.True);
				Assert.That (reader.GetSummaryPolicy (archive).Items, Is.EqualTo (MessageSummaryItems.Size));
				Assert.That (reader.GetSummaryPolicy (archive).Previews, Is.False);
				headers = saved.Headers;
				headers.Add ("List-Help");
				reader.SetSummaryPolicy (folder, new OfflineImapSummaryPolicy (saved.Items, saved.Previews, headers));

				commands = CreateCommands ();
				Add (commands, ListCommand, folders);
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 200, 5));
				Add (commands, "EXAMINE Archive (CONDSTORE)", SelectResponse (10, 1, 5));
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 200, 5));
				Add (commands, "UID FETCH 40:42 (UID BODY.PEEK[HEADER.FIELDS (LIST-HELP)])",
					string.Concat (Enumerable.Range (40, 3).Select (id => $"* {id} FETCH (UID {id} BODY[HEADER.FIELDS (LIST-HELP)] {{2}}\r\n\r\n)\r\n")));
				using var connection = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (connection, commands, true, false);
				using var cancel = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				worker = reader.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (connection)) { UseIdle = false }, cancel.Token);
				try {
					var revision = reader.Revision;
					reader.RequestSummaryPage (folder, Enumerable.Range (40, 3).Select (id => new UniqueId (10, (uint) id)).ToArray ());
					await await Task.WhenAny (reader.WaitForChangeAsync (revision, cancel.Token), worker);
					var rows = reader.GetSummaries (folder, 39, 3, SortOrder.Ascending);
					Assert.That (rows.Select (m => m.PreviewText), Is.EqualTo (new string[] { "older", null, "another" }));
					Assert.That (rows.All (m => m.FetchedHeaders.Contains ("List-Help")), Is.True);
				} finally {
					cancel.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}
				reader.SetSummaryPolicy (folder, null);
				reader.Dispose ();
				using var reset = new OfflineImapAccount (directory, "test", true);
				Assert.That (reset.GetSummaryPolicy (folder), Is.SameAs (reset.SummaryPolicy));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		static string FormatUidRange (int start, int end)
		{
			return start == end ? $"{start}" : $"{start}:{end}";
		}

		static UniqueId[] ScrollPage (int first)
		{
			return Enumerable.Range (first, 50).Select (id => new UniqueId (10, (uint) id)).ToArray ();
		}

		static string ScrollBody (int id, bool html)
		{
			return html ? $"<html><body>preview {id}</body></html>" : $"preview {id}";
		}

		static string ScrollBodyStructure (int id, bool alternative, bool htmlOnly)
		{
			var plain = $"(\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" {ScrollBody (id, false).Length} 1)";
			var html = $"(\"TEXT\" \"HTML\" NIL NIL NIL \"7BIT\" {ScrollBody (id, true).Length} 1)";
			return alternative ? $"({plain}{html} \"ALTERNATIVE\")" : htmlOnly ? html : plain;
		}

		static void AddScrollBodyPart (List<ImapReplayCommand> commands, int first, int count, string section, bool html)
		{
			var responses = new StringBuilder ();
			foreach (int id in Enumerable.Range (first, count)) {
				var text = ScrollBody (id, html);
				responses.Append ($"* {id} FETCH (UID {id} BODY[{section}]<0> {{{text.Length}}}\r\n{text})\r\n");
			}
			Add (commands, $"UID FETCH {first}:{first + count - 1} (BODY.PEEK[{section}]<0.{(html ? 16384 : 512)}>)", responses.ToString ());
		}

		static void AddScrollFetch (List<ImapReplayCommand> commands, int first, bool native, bool mixed, int bodyGroups = 3, int skip = 0)
		{
			var ids = Enumerable.Range (first + skip, 50 - skip);
			var fetch = $"UID FETCH {first + skip}:{first + 49}";

			if (native) {
				Add (commands, fetch + " (UID PREVIEW)", string.Concat (ids.Select (id => $"* {id} FETCH (UID {id} PREVIEW \"preview {id}\")\r\n")));
			} else {
				Add (commands, fetch + " (UID BODYSTRUCTURE)", string.Concat (ids.Select (id =>
					$"* {id} FETCH (UID {id} BODYSTRUCTURE {ScrollBodyStructure (id, mixed && id >= first + 17 && id < first + 34, mixed && id >= first + 34)})\r\n")));
				if (bodyGroups > 0 && skip == 0)
					AddScrollBodyPart (commands, first, mixed ? 17 : 50, "TEXT", false);
				if (mixed && bodyGroups > 1)
					AddScrollBodyPart (commands, first + 17, 17, "1", false);
				if (mixed && bodyGroups > 2)
					AddScrollBodyPart (commands, first + 34, 16, "TEXT", true);
			}
		}

		static async Task WaitForCachedPreviewAsync (OfflineImapAccount account, Guid folder, int offset, Task worker, CancellationToken token)
		{
			while (true) {
				var revision = account.Revision;
				if (account.GetSummaries (folder, offset, 1, SortOrder.Ascending).Single ().PreviewText != null)
					return;
				await await Task.WhenAny (account.WaitForChangeAsync (revision, token), worker);
			}
		}

		[TestCase (500, 0, true)]
		[TestCase (500, 0, false)]
		[TestCase (500, 0, false, true)]
		[TestCase (500, 0, false, true, true)]
		[TestCase (500000, 80, true, Explicit = true, TestName = "BenchmarkRapidScroll")]
		[TestCase (500000, 80, false, Explicit = true, TestName = "BenchmarkRapidScrollFallback")]
		[TestCase (500000, 80, false, true, Explicit = true, TestName = "BenchmarkRapidScrollMixedFallback")]
		[TestCase (500000, 80, false, true, true, Explicit = true, TestName = "BenchmarkReturnToPartialPreviewPage")]
		public async Task TestRapidScrollAsync (int count, int latency, bool native, bool mixed = false, bool duringBody = false)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var commands = CreateCommands ();
			int first = count - 99;
			int latest = first - 200;
			int oldPagePreviewCount = duringBody ? 17 : 0;

			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, 5));
			AddScrollFetch (commands, first, native, mixed, duringBody ? 1 : 0);
			AddScrollFetch (commands, latest, native, mixed);
			if (oldPagePreviewCount > 0)
				AddScrollFetch (commands, first, native, mixed, skip: oldPagePreviewCount);

			try {
				SeedDeferredInbox (directory, folder, count, 1);

				using var account = new OfflineImapAccount (directory, "test", true, new OfflineImapSummaryPolicy (previews: true));
				using var client = new ImapClient { TagPrefix = 'A' };
				using var stream = new LatencyReplayStream (commands, latency);

				await ConnectAsync (client, commands, true, false, stream: stream);

				if (native)
					client.Capabilities.Add (ImapCapability.Preview);
				else
					client.Capabilities.Disable (ImapCapability.Preview);

				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (30));
				var worker = account.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false }, stop.Token);
				var timer = new System.Diagnostics.Stopwatch ();

				try {
					// Queue four newer pages after the first FETCH was sent but before its response.
					stream.BeforeResponse = () => {
						if (duringBody) {
							duringBody = false;
							return;
						}
						stream.BeforeResponse = null;

						for (int start = first - 50; start >= latest; start -= 50)
							account.RequestSummaryPage (folder, ScrollPage (start));

						timer.Start ();
					};

					account.RequestSummaryPage (folder, ScrollPage (first));

					await WaitForCachedPreviewAsync (account, folder, latest - 1, worker, stop.Token);

					timer.Stop ();

					Assert.That (timer.ElapsedTicks, Is.Positive);

					var rows = account.GetSummaries (folder, latest - 1, 250, SortOrder.Ascending);

					var completed = ScrollPage (latest).Concat (ScrollPage (first).Take (native ? 50 : oldPagePreviewCount));
					Assert.That (rows.Where (m => m.Fields.HasFlag (MessageSummaryItems.PreviewText)).Select (m => m.UniqueId), Is.EqualTo (completed));
					foreach (var row in rows.Where (m => m.PreviewText != null))
						Assert.That (row.PreviewText, Is.EqualTo ($"preview {row.UniqueId.Id}"));
					TestContext.Out.WriteLine ($"{count} cached messages, {latency} ms RTT, native={native}, mixed={mixed}: latest hint to cached preview {timer.ElapsedMilliseconds} ms.");

					if (oldPagePreviewCount > 0) {
						timer.Restart ();
						account.RequestSummaryPage (folder, ScrollPage (first));
						await WaitForCachedPreviewAsync (account, folder, first + 48, worker, stop.Token);
						timer.Stop ();

						var returned = account.GetSummaries (folder, first - 1, 50, SortOrder.Ascending);
						Assert.That (returned.Select (m => m.PreviewText), Is.EqualTo (ScrollPage (first).Select (uid => $"preview {uid.Id}")));
						TestContext.Out.WriteLine ($"Return to partial page: {timer.ElapsedMilliseconds} ms.");
					}
				} finally {
					stop.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestFetchBasePageThenOnlyMissingExtrasAsync ()
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 1, 0));
			Add (commands, "FETCH 1 (UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE BODY.PEEK[HEADER.FIELDS (REFERENCES)])", Summary (1, 41, 0));
			Add (commands, "UID FETCH 41 (UID PREVIEW)", "* 1 FETCH (UID 41 PREVIEW \"later\")\r\n");
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			try {
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, false, false);
				client.Capabilities.Add (ImapCapability.Preview);
				Guid folder;
				OfflineImapMessageSummary row;
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					await account.DiscoverFoldersAsync (client);
					folder = account.GetFolders ().Single ().Key;
					row = (await account.RefreshFirstPageAsync (client, folder, new[] { OrderBy.Index }, 1)).Single ();
					Assert.That (row.Envelope.Subject, Is.EqualTo ("message 41"));
					Assert.That (row.PreviewText, Is.Null);
				}
				using var reader = new OfflineImapAccount (directory, "test", true, OfflineImapSummaryPolicy.Reader);
				var uids = new[] { row.UniqueId };
				await reader.RefreshCachedPageExtrasAsync (client, folder, uids);
				await reader.RefreshCachedPageExtrasAsync (client, folder, uids); // No second FETCH.
				var enriched = reader.GetSummaries (folder).Single ();
				Assert.That (enriched.Key, Is.EqualTo (row.Key));
				Assert.That (enriched.PreviewText, Is.EqualTo ("later"));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestMissingEnvelopesWithoutLoadingPayloads ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			try {
				SeedDeferredInbox (directory, folder, 201, 1);
				using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ())) {
					db.Open ();
					using var command = db.CreateCommand ();
					command.CommandText = "UPDATE entries SET payload=json_remove(payload,'$.Envelope') WHERE kind=1 AND key=printf('%032x',2)";
					Assert.That (command.ExecuteNonQuery (), Is.EqualTo (1));
				}
				using var account = new OfflineImapAccount (directory, "test", true);
				var ids = Enumerable.Range (1, 202).Reverse ().Select (i => new UniqueId (10, (uint) i)).ToArray ();
				var snapshot = account.CreateQuerySnapshot (folder, 10, ids);
				Assert.That (snapshot.GetMissingEnvelopeUids (account), Is.EqualTo (new[] { ids[0], ids[200] }));
				Assert.Throws<OperationCanceledException> (() => snapshot.GetMissingEnvelopeUids (account, new CancellationToken (true)));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test, Explicit ("Compare the previous and indexed backfill cache lookups.")]
		public void BenchmarkEnvelopeCoverageLookup ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			try {
				SeedDeferredInbox (directory, folder, 200, null);
				using var account = new OfflineImapAccount (directory, "test", true);
				foreach (var hits in new[] { 0, 100, 200 }) {
					var ids = Enumerable.Range (201 - hits, 200).Select (i => new UniqueId (10, (uint) i)).ToArray ();
					foreach (bool indexed in new[] { false, true }) {
						const int repetitions = 100;
						var timer = new System.Diagnostics.Stopwatch ();
						long bytes = 0;
						for (int i = -1; i < repetitions; i++) {
							if (i == 0) {
								bytes = GC.GetAllocatedBytesForCurrentThread ();
								timer.Start ();
							}
							var snapshot = account.CreateQuerySnapshot (folder, 10, ids);
							IList<UniqueId> missing = indexed ? snapshot.GetMissingEnvelopeUids (account) :
								ids.Except (snapshot.GetCachedPage (account, 0, ids.Length).Rows.Where (r => r.Summary.Envelope != null).Select (r => r.Summary.UniqueId)).ToArray ();
							if (missing.Count != 200 - hits)
								Assert.Fail ("Unexpected coverage");
						}
						timer.Stop ();
						bytes = GC.GetAllocatedBytesForCurrentThread () - bytes;
						TestContext.Out.WriteLine ($"hits={hits} indexed={indexed} ms/page={timer.Elapsed.TotalMilliseconds / repetitions:F3} bytes/page={bytes / repetitions}");
					}
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test, Explicit ("Compare cold-cache UID batches with a fixed simulated command latency.")]
		public async Task BenchmarkSummaryBackfillBatchSizes ()
		{
			const int total = 3200, latency = 40;
			const string fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
			var policy = new OfflineImapSummaryPolicy (MessageSummaryItems.InternalDate | MessageSummaryItems.Size | MessageSummaryItems.References, true,
				new HeaderSet (new[] { "Importance" }));
			foreach (int size in new[] { 128, 400, 64, 200, 200, 64, 400, 128 }) {
				var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
				try {
					var commands = CreateCommands ();
					Add (commands, ListCommand, Inbox);
					for (int start = 1; start <= total; start += size) {
						var ids = Enumerable.Range (start, size);
						string range = $"{start}:{start + size - 1}";
						Add (commands, "EXAMINE INBOX", SelectResponse (10, total, 0));
						Add (commands, $"UID FETCH {range} {fields}", string.Concat (ids.Select (id => Summary (id, id, 0))));
						Add (commands, $"UID FETCH {range} (UID PREVIEW BODY.PEEK[HEADER.FIELDS (IMPORTANCE)])", string.Concat (ids.Select (id =>
							$"* {id} FETCH (UID {id} PREVIEW \"A synthetic message preview\" BODY[HEADER.FIELDS (IMPORTANCE)] {{2}}\r\n\r\n)\r\n")));
					}
					using var client = new ImapClient { TagPrefix = 'A' };
					await ConnectAsync (client, commands, false, false, stream: new LatencyReplayStream (commands, latency));
					client.Capabilities.Add (ImapCapability.Preview);
					Guid key;
					using (var account = new OfflineImapAccount (directory, "test", true, policy)) {
						await account.DiscoverFoldersAsync (client);
						key = account.GetFolders ().Single ().Key;
					}
					var times = new List<double> ();
					long allocated = GC.GetTotalAllocatedBytes (true);
					var run = System.Diagnostics.Stopwatch.StartNew ();
					for (int start = 1; start <= total; start += size) {
						var timer = System.Diagnostics.Stopwatch.StartNew ();
						using (var account = new OfflineImapAccount (directory, "test", true, policy)) {
							var uids = Enumerable.Range (start, size).Select (i => new UniqueId (10, (uint) i)).ToArray ();
							Assert.That ((await account.RefreshUidPageAsync (client, key, uids)).Count, Is.EqualTo (size));
						}
						times.Add (timer.Elapsed.TotalMilliseconds);
					}
					run.Stop ();
					times.Sort ();
					TestContext.Out.WriteLine ($"size={size} rows/s={total / run.Elapsed.TotalSeconds:F0} p95ms={times[(int) Math.Ceiling (times.Count * .95) - 1]:F0} allocatedMB={(GC.GetTotalAllocatedBytes (true) - allocated) / 1e6:F0}");
				} finally {
					Directory.Delete (directory, true);
				}
			}
		}

		static void AddPreviewPage (List<ImapReplayCommand> commands, int count, bool native, bool cached)
		{
			var start = count - 49;
			var ids = Enumerable.Range (start, 50);
			const string headers = "LIST-ID LIST-UNSUBSCRIBE LIST-UNSUBSCRIBE-POST";
			const string literal = "List-Id: list.example\r\n\r\n";

			Add (commands, "EXAMINE INBOX", SelectResponse (10, count, 0));
			Add (commands, $"FETCH {start}:{count} (UID FLAGS ENVELOPE)", string.Concat (ids.Select (id => Summary (id, id, 0))));

			if (cached)
				return;

			var preview = native ? "PREVIEW" : "BODYSTRUCTURE";
			var body = "BODYSTRUCTURE (\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 5 1)";

			Add (commands, $"UID FETCH {start}:{count} (UID {preview} BODY.PEEK[HEADER.FIELDS ({headers})])", string.Concat (ids.Select (id =>
				$"* {id} FETCH (UID {id} {(native ? id == start ? "PREVIEW NIL" : "PREVIEW \"hello\"" : body)} BODY[HEADER.FIELDS ({headers})] {{{literal.Length}}}\r\n{literal})\r\n")));

			if (!native)
				Add (commands, $"UID FETCH {start}:{count} (BODY.PEEK[TEXT]<0.512>)", string.Concat (ids.Select (id =>
					$"* {id} FETCH (UID {id} BODY[TEXT]<0> {{5}}\r\nhello)\r\n")));
		}

		[TestCase (100, true, 0)]
		[TestCase (100, false, 0)]
		[TestCase (500000, true, 80, Explicit = true, TestName = "BenchmarkNativePreviewPage")]
		[TestCase (500000, false, 80, Explicit = true, TestName = "BenchmarkFallbackPreviewPage")]
		public async Task TestPreviewPageAsync (int count, bool native, int latency)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var policy = new OfflineImapSummaryPolicy (MessageSummaryItems.None, true,
				new HeaderSet (new[] { "List-Id", "List-Unsubscribe", "List-Unsubscribe-Post" }));

			try {
				SeedDeferredInbox (directory, folder, count, 1);

				int passes = latency == 0 ? 3 : 2;

				for (int pass = 0; pass < passes; pass++) {
					if (pass == 2) {
						var expanded = policy.Headers;

						expanded.Add ("List-Help");
						policy = new OfflineImapSummaryPolicy (policy.Items, policy.Previews, expanded);
					}

					using var account = new OfflineImapAccount (directory, "test", true, policy);
					using var client = new ImapClient { TagPrefix = 'A' };
					var commands = CreateCommands ();

					AddPreviewPage (commands, count, native, pass != 0);

					if (pass == 2) {
						var start = count - 49;

						Add (commands, $"UID FETCH {start}:{count} (UID BODY.PEEK[HEADER.FIELDS (LIST-HELP)])",
							string.Concat (Enumerable.Range (start, 50).Select (id => $"* {id} FETCH (UID {id} BODY[HEADER.FIELDS (LIST-HELP)] {{2}}\r\n\r\n)\r\n")));
					}

					await ConnectAsync (client, commands, false, false, stream: new LatencyReplayStream (commands, latency));

					if (native)
						client.Capabilities.Add (ImapCapability.Preview);

					using var indexer = new OfflineImapAccount.ContentIndexer ();

					indexer.Attach (account);
					var timer = System.Diagnostics.Stopwatch.StartNew ();
					var page = await account.RefreshFirstPageAsync (client, folder, new[] { OrderBy.ReverseIndex }, 50);

					timer.Stop ();

					TestContext.Out.WriteLine ($"Native={native}; pass={pass}; page {timer.ElapsedMilliseconds} ms.");
					Assert.That (page.Count, Is.EqualTo (50));
					Assert.That (((MessageSummary) page.Last ()).Fields.HasFlag (MessageSummaryItems.PreviewText), Is.True);
					Assert.That (page.Last ().PreviewText, Is.EqualTo (native ? null : "hello"));
					Assert.That (page[0].PreviewText, Is.EqualTo ("hello"));
					Assert.That (page[0].Headers["List-Id"], Is.EqualTo ("list.example"));
					Assert.That (page[0].FetchedHeaders.Contains ("List-Unsubscribe"), Is.True);
					Assert.That (page[0].Headers.Contains ("List-Unsubscribe"), Is.False);
					Assert.That (page[0].FetchedHeaders.Contains ("List-Help"), Is.EqualTo (pass == 2));
					if (pass == 0 && latency == 0) {
						while (indexer.HasPendingWork)
							indexer.ProcessBatch (account);

						Assert.That (Directory.GetFiles (Path.Combine (directory, "messages"), "*.part"), Has.Length.EqualTo (native ? 0 : 50));
					}
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (300)]
		[TestCase (500000, Explicit = true, TestName = "SearchArchiveBesideLargeInbox")]
		public async Task TestScopedSearchAfterRestartAsync (int count)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var archive = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, inbox, count, 1, count);
				SeedDeferredFolder (directory, archive, "Archive", FolderAttributes.Archive, 259, count, null);
				Guid copy, edited;

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					var source = account.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ();
					var rows = account.GetSummaries (archive, 0, 2, SortOrder.Ascending);
					edited = rows[1].Key;
					account.QueueAddFlags (rows[0].Key, MessageFlags.Flagged);
					account.QueueAddFlags (edited, MessageFlags.Seen);
					copy = account.QueueCopy (source.Key, archive).ResultKey;
					account.QueueCopy (account.GetSummaries (archive, 258, 1, SortOrder.Ascending).Single ().Key, inbox, move: true);
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var query = SearchQuery.Flagged.Or (SearchQuery.GMailRawSearch ("has:attachment"));
				var local = reopened.Search (archive, query);
				Assert.That (local.Matches.Select (m => m.Uid), Is.EqualTo (new uint[] { 1 }));
				Assert.That (local.Unknown.Select (m => m.Uid), Is.EqualTo (Enumerable.Range (2, 257).Append (0)));

				var commands = CreateCommands ();
				commands.RemoveAt (commands.Count - 1);
				Add (commands, "LIST (SPECIAL-USE) \"\" \"*\" RETURN (SUBSCRIBED CHILDREN)", "* LIST (\\Archive) \".\" Archive\r\n");
				Add (commands, "EXAMINE Archive (CONDSTORE)", SelectResponse (10, 259, 5));
				Add (commands, "UID SEARCH UID 3:202 OR FLAGGED X-GM-RAW has:attachment", "* SEARCH 3\r\n");
				Add (commands, "UID SEARCH UID 203:258 OR FLAGGED X-GM-RAW has:attachment", "* SEARCH 258\r\n");
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, true, false);
				client.Capabilities.Add (ImapCapability.GMailExt1);
				var online = await reopened.SearchAsync (client, archive, query);
				Assert.That (online.Matches.Select (m => m.Uid), Is.EquivalentTo (new uint[] { 1, 3, 258 }));
				Assert.That (online.Unknown.Select (m => m.Key), Is.EquivalentTo (new[] { copy, edited }));

				Add (commands, "EXAMINE Archive (CONDSTORE)", SelectResponse (11, 259, 5));
				Assert.ThrowsAsync<InvalidOperationException> (async () => await reopened.SearchAsync (client, archive, query));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestSearchSummaryIdentifiersAfterRestartAsync ()
		{
			const string references = "References: <ancestor@example.org>\r\n\r\n";
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var commands = CreateCommands ();
			Guid folder;

			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 2, 0));
			Add (commands, "FETCH 1:2 (UID FLAGS ENVELOPE BODY.PEEK[HEADER.FIELDS (REFERENCES)])",
				"* 1 FETCH (UID 1 FLAGS () ENVELOPE (NIL NIL NIL NIL NIL NIL NIL NIL \"<one@example.org> <two@example.org>\" \"<child@example.org>\") " +
				$"BODY[HEADER.FIELDS (REFERENCES)] {{{references.Length}}}\r\n{references})\r\n" + Summary (2, 2, 0));

			try {
				using var client = new ImapClient { TagPrefix = 'A' };
				var policy = new OfflineImapSummaryPolicy (MessageSummaryItems.References);

				await ConnectAsync (client, commands, false, false);
				using (var account = new OfflineImapAccount (directory, "test", true, policy)) {
					await account.DiscoverFoldersAsync (client);
					folder = account.GetFolders ().Single ().Key;
					await account.RefreshFirstPageAsync (client, folder, new[] { OrderBy.Index }, 2);
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var child = SearchQuery.HeaderContains ("Message-ID", "<child@example.org>");
				var parent = SearchQuery.HeaderContains ("in-reply-to", "<TWO@example.org>");
				var ancestor = SearchQuery.HeaderContains ("References", "<ancestor@example.org>");
				var result = reopened.Search (folder, child.And (parent).And (ancestor));

				Assert.That (result.Matches.Single ().Uid, Is.EqualTo (1));
				Assert.That (reopened.Search (folder, SearchQuery.Not (parent)).Matches.Single ().Uid, Is.EqualTo (2));
				Assert.That (reopened.SearchIndex (folder, SearchQuery.Not (ancestor)).UnknownCount, Is.EqualTo (1));
				Assert.That (reopened.SearchIndex (folder, SearchQuery.HeaderContains ("Message-ID", "comment")).UnknownCount, Is.EqualTo (2));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestDecodedSearchValuesAfterLegacyWrites ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var envelope = new Envelope {
				Date = new DateTimeOffset (2025, 4, 2, 0, 30, 0, TimeSpan.FromHours (10)),
				Subject = "Re: Gcc A\u0308", InReplyTo = "parent@example.org", MessageId = "child@example.org"
			};
			envelope.From.Add (new MimeKit.MailboxAddress ("Andr\u00e9", "from@example.org"));
			envelope.Sender.Add (new MimeKit.MailboxAddress ("Sender", "sender@example.org"));
			envelope.ReplyTo.Add (new MimeKit.MailboxAddress ("Reply", "reply@example.org"));
			envelope.To.Add (new MimeKit.MailboxAddress ("To", "to@example.org"));
			envelope.Cc.Add (new MimeKit.MailboxAddress ("Cc", "copy@example.org"));
			envelope.Bcc.Add (new MimeKit.MailboxAddress ("Bcc", "blind@example.org"));

			try {
				SeedDeferredInbox (directory, folder, 3, null);
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				db.Open ();
				using var command = db.CreateCommand ();
				command.CommandText = @"UPDATE entries SET payload=json_set(payload,'$.Envelope',$env,'$.BodyStructure',$body,
					'$.KnownFlags',$known) WHERE kind=1 AND json_extract(payload,'$.Uid')=1;
					UPDATE entries SET payload=json_set(json_remove(payload,'$.Envelope'),'$.BodyStructure','invalid')
					WHERE kind=1 AND json_extract(payload,'$.Uid')=2;
					UPDATE entries SET payload=json_set(payload,'$.BodyStructure',$inline) WHERE kind=1 AND json_extract(payload,'$.Uid')=3;";
				command.Parameters.AddWithValue ("$env", envelope.ToString ());
				command.Parameters.AddWithValue ("$body", "(\"application\" \"pdf\" NIL NIL NIL \"base64\" 12 NIL (\"attachment\" (\"filename\" \"re\u0301sume\u0301.pdf\")) NIL NIL)");
				command.Parameters.AddWithValue ("$inline", "(\"image\" \"png\" NIL NIL NIL \"base64\" 12 NIL (\"inline\" (\"filename\" \"icon.png\")) NIL NIL)");
				command.Parameters.AddWithValue ("$known", (int) MessageFlags.Deleted);
				command.ExecuteNonQuery ();

				var query = SearchQuery.SubjectContains ("re: gcc \u00e4").And (SearchQuery.NotDeleted)
					.And (SearchQuery.FromContains ("ANDRE\u0301")).And (SearchQuery.ToContains ("to@"))
					.And (SearchQuery.CcContains ("copy@")).And (SearchQuery.BccContains ("blind@"))
					.And (SearchQuery.SentOn (new DateTime (2025, 4, 2)));

				for (int i = 0; i < 2; i++) {
					using var account = new OfflineImapAccount (directory, "test", true);
					var names = account.EnumerateCachedAttachmentNames (folder).ToArray ();
					var result = account.SearchIndex (folder, query);
					var parent = SearchQuery.HeaderContains ("In-Reply-To", "<parent@example.org>");
					var other = SearchQuery.HeaderContains ("In-Reply-To", "<other@example.org>");

					Assert.That (names[0].Key, Is.EqualTo (result.Matches.Single ()));
					Assert.That (names[0].FileNames, Is.EqualTo (new[] { "r\u00e9sum\u00e9.pdf" }));
					Assert.That (names[1].FileNames, Is.Null);
					Assert.That (names[2].FileNames, Is.Empty);
					Assert.Throws<OperationCanceledException> (() => account.EnumerateCachedAttachmentNames (folder, new CancellationToken (true)).ToArray ());
					Assert.That (result.Examined, Is.EqualTo (3));
					Assert.That (result.Matches, Is.EqualTo (account.Search (folder, query).Matches.Select (item => item.Key)));
					Assert.That (result.Matches, Has.Count.EqualTo (1));
					Assert.That (result.UnknownCount, Is.EqualTo (1));
					Assert.That (account.SearchIndex (folder, SearchQuery.Not (query)).UnknownCount, Is.EqualTo (1));

					Assert.That (account.Search (folder, parent).Matches.Single ().Uid, Is.EqualTo (1));
					Assert.That (account.Search (folder, SearchQuery.Not (other)).Unknown.Select (m => m.Uid), Does.Contain (1u));
				}

				command.CommandText = @"SELECT sender,reply_to,in_reply_to,message_id,json_extract(filenames,'$[0]'),subject
					FROM search_values WHERE uid=1";
				using (var reader = command.ExecuteReader ()) {
					Assert.That (reader.Read (), Is.True);
					Assert.That (reader.GetString (0), Does.Contain ("sender@"));
					Assert.That (reader.GetString (1), Does.Contain ("reply@"));
					Assert.That (reader.GetString (2), Does.Contain ("parent@"));
					Assert.That (reader.GetString (3), Does.Contain ("child@"));
					Assert.That (reader.GetString (4), Is.EqualTo ("r\u00e9sum\u00e9.pdf"));
					Assert.That (reader.GetString (5), Is.EqualTo ("Re: Gcc \u00c4"));
				}

				command.CommandText = @"INSERT OR REPLACE INTO entries SELECT kind,key,json_replace(payload,'$.Envelope','invalid')
					FROM entries WHERE kind=1 AND json_extract(payload,'$.Uid')=1;
					DELETE FROM entries WHERE kind=1 AND json_extract(payload,'$.Uid')=2;";
				command.ExecuteNonQuery ();
				using var reopened = new OfflineImapAccount (directory, "test", true);
				var changed = reopened.SearchIndex (folder, query);
				Assert.That (changed.Examined, Is.EqualTo (2));
				Assert.That (changed.Matches, Is.Empty);
				Assert.That (changed.UnknownCount, Is.EqualTo (1));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestSearchTrigramsPreserveUnknownEnvelopesAndSkipUnrelatedContent ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var envelope = new Envelope { Subject = "Re: [Patch] \"AND\" C++" };
			var subject = SearchQuery.SubjectContains ("ch] \"and\" c+");

			try {
				SeedDeferredInbox (directory, folder, 3, null);
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				using var command = db.CreateCommand ();

				db.Open ();
				command.CommandText = @"UPDATE entries SET payload=json_set(payload,'$.Envelope',$env) WHERE kind=1 AND key=printf('%032x',1);
					UPDATE entries SET payload=json_remove(payload,'$.Envelope') WHERE kind=1 AND key=printf('%032x',3)";
				command.Parameters.AddWithValue ("$env", envelope.ToString ());
				command.ExecuteNonQuery ();

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					var cold = account.SearchIndex (folder, subject);

					Assert.That (cold.Matches, Has.Count.EqualTo (1));
					Assert.That (cold.UnknownCount, Is.EqualTo (1));
				}

				// A BODY-first scan would try to open the invalid reference for the unrelated envelope.
				File.WriteAllText (Path.Combine (directory, "messages", 2.ToString ("x32") + ".ref"), "unreadable");
				using var reopened = new OfflineImapAccount (directory, "test", true);
				var mixed = SearchQuery.BodyContains ("needle").And (subject);
				int examined = 0;
				var warm = reopened.SearchIndex (folder, subject, (count, _, _) => examined = count);

				Assert.That (examined, Is.EqualTo (3));
				Assert.That (warm.Matches, Has.Count.EqualTo (1));
				Assert.That (warm.UnknownCount, Is.EqualTo (1));
				Assert.That (reopened.SearchIndex (folder, mixed).UnknownCount, Is.EqualTo (2));
				Assert.That (reopened.Search (folder, mixed).Unknown.Select (item => item.Uid), Is.EqualTo (new uint[] { 1, 3 }));
				Assert.That (reopened.SearchIndex (folder, subject.Or (SearchQuery.SubjectContains ("ch"))).Matches, Has.Count.EqualTo (2));
				Assert.That (reopened.SearchIndex (folder, SearchQuery.Not (subject)).UnknownCount, Is.EqualTo (1));

				var decisions = reopened.SearchCachedUids (folder, 10, subject);

				Assert.That (decisions.Matches, Is.EqualTo (new[] { new UniqueId (10, 1) }));
				Assert.That (decisions.NonMatches, Is.EqualTo (new[] { new UniqueId (10, 2) }));
				Assert.That (reopened.SearchCachedUids (folder, 10, mixed).NonMatches, Is.EqualTo (decisions.NonMatches));
				Assert.Catch<InvalidOperationException> (() => reopened.SearchCachedUids (folder, 11, subject));
				Assert.Throws<OperationCanceledException> (() => reopened.SearchCachedUids (folder, 10, subject, new CancellationToken (true)));

				command.CommandText = "SELECT count(*) FROM search_trigrams";
				Assert.That (command.ExecuteScalar (), Is.EqualTo (2));
				command.CommandText = "DELETE FROM entries WHERE kind=1 AND key=printf('%032x',1)";
				command.ExecuteNonQuery ();
				command.CommandText = "SELECT count(*) FROM search_trigrams";
				Assert.That (command.ExecuteScalar (), Is.EqualTo (1));
				Assert.That (reopened.SearchIndex (folder, subject).Matches, Is.Empty);
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestPreviewIndexRequiresCompleteMatchingSectionAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var commands = CreateCommands ();
			var ids = Enumerable.Range (1, 5).Select (i => new UniqueId (10, (uint) i)).ToArray ();
			var plain = Convert.ToBase64String (Encoding.UTF8.GetBytes (new string ('a', 280) + " caf\u00e9 needle"));
			var html = "<html><body>example &amp; needle</body></html>";
			var query = SearchQuery.BodyContains ("needle");

			Add (commands, "EXAMINE INBOX", SelectResponse (10, 5, 0));
			Add (commands, "UID FETCH 1:5 (UID BODYSTRUCTURE)",
				$"* 1 FETCH (UID 1 BODYSTRUCTURE (\"TEXT\" \"PLAIN\" (\"CHARSET\" \"UTF-8\") NIL NIL \"BASE64\" {plain.Length} 1))\r\n" +
				"* 2 FETCH (UID 2 BODYSTRUCTURE (\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 600 1))\r\n" +
				"* 3 FETCH (UID 3 BODYSTRUCTURE (\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 6 1))\r\n" +
				"* 4 FETCH (UID 4 BODYSTRUCTURE (\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 6 1))\r\n" +
				$"* 5 FETCH (UID 5 BODYSTRUCTURE ((\"TEXT\" \"HTML\" NIL NIL NIL \"7BIT\" {html.Length} 1) \"MIXED\"))\r\n");
			Add (commands, "UID FETCH 1:4 (BODY.PEEK[TEXT]<0.512>)",
				$"* 1 FETCH (BODY[TEXT]<0> {{{plain.Length}}}\r\n{plain} UID 1)\r\n" +
				"* 2 FETCH (UID 2 BODY[TEXT]<0> {6}\r\nneedle)\r\n" +
				"* 3 FETCH (UID 3 BODY[TEXT]<2> {6}\r\nneedle)\r\n" +
				"* 4 FETCH (UID 4 BODY[2]<0> {6}\r\nneedle)\r\n");
			Add (commands, "UID FETCH 5 (BODY.PEEK[1]<0.16384>)", $"* 5 FETCH (UID 5 BODY[1]<0> {{{html.Length}}}\r\n{html})\r\n");

			try {
				SeedDeferredInbox (directory, folder, 5, null);
				using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ())) {
					using var command = db.CreateCommand ();

					db.Open ();
					command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.InternalDate','2025-02-01T00:00:00Z') WHERE kind=1";
					command.ExecuteNonQuery ();
				}

				using var indexer = new OfflineImapAccount.ContentIndexer ();
				using (var account = new OfflineImapAccount (directory, "test", true, OfflineImapSummaryPolicy.Reader)) {
					using var client = new ImapClient { TagPrefix = 'A' };

					indexer.Attach (account);
					await ConnectAsync (client, commands, false, false);
					await account.RefreshCachedPageExtrasAsync (client, folder, ids);
					Assert.That (account.SearchIndex (folder, query).Matches, Is.Empty);
				}

				using (var worker = new OfflineImapAccount (directory, "test", true)) {
					indexer.Attach (worker);
					while (indexer.HasPendingWork)
						indexer.ProcessBatch (worker);
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var rows = reopened.GetSummaries (folder, 0, 5, SortOrder.Ascending);
				var decisions = reopened.SearchCachedUids (folder, 10, query);

				Assert.That (decisions.Matches, Is.EqualTo (new[] { ids[0], ids[4] }));
				Assert.That (decisions.NonMatches, Is.Empty);
				Assert.That (reopened.SearchCachedUids (folder, 10, SearchQuery.Not (query)).NonMatches, Is.EqualTo (decisions.Matches));
				Assert.That (await reopened.GetCachedBodyPartAsync (rows[0].Key, rows[0].TextBody), Is.Null);
				using var text = await reopened.GetCachedSearchTextAsync (rows[0].Key, rows[0].TextBody);
				using var rich = await reopened.GetCachedSearchTextAsync (rows[4].Key, rows[4].HtmlBody);

				Assert.That (text.Text, Does.EndWith ("caf\u00e9 needle"));
				Assert.That (rich.Text, Is.EqualTo (html));

				using (var client = new ImapClient { TagPrefix = 'A' }) {
					commands = CreateCommands ();
					Add (commands, "EXAMINE INBOX", SelectResponse (10, 5, 0));
					await ConnectAsync (client, commands, false, false);
					await client.Inbox.OpenAsync (FolderAccess.ReadOnly);

					Assert.That (await reopened.PrefetchMessagesAsync (client, folder, new[] { ids[0], ids[4] }, 2048, 4096), Is.Zero);
				}

				Assert.That (reopened.TrimContent (0), Is.Zero);
				Assert.That (reopened.SearchCachedUids (folder, 10, query).Matches, Is.Empty);
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestPrefetchExpiresOldestUnpinnedOriginalAcrossFoldersAsync ()
		{
			const string raw = "Subject: test\r\n\r\nneedle";
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var trash = Guid.NewGuid ();
			var commands = CreateCommands ();
			var ids = Enumerable.Range (1, 6).Select (i => new UniqueId (10, (uint) i)).ToArray ();
			var query = SearchQuery.BodyContains ("needle");
			int budget = 4 * raw.Length;

			Add (commands, "EXAMINE INBOX", SelectResponse (10, 6, 0));
			Add (commands, "UID FETCH 1:4 (BODY.PEEK[])", string.Concat (Enumerable.Range (1, 4).Select (i =>
				$"* {i} FETCH (UID {i} BODY[] {{{raw.Length}}}\r\n{raw})\r\n")));
			Add (commands, "EXAMINE Trash", SelectResponse (10, 3, 0));
			Add (commands, "UID FETCH 1:2 (BODY.PEEK[])", $"* 1 FETCH (UID 1 BODY[] {{{raw.Length}}}\r\n{raw})\r\n" +
				$"* 2 FETCH (BODY[] {{{raw.Length}}}\r\n{raw} UID 2)\r\n");
			Add (commands, "UID FETCH 3 (BODY.PEEK[])", "* 3 FETCH (UID 3 BODY[] {4}\r\npart)\r\n");
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 6, 0));

			try {
				SeedDeferredInbox (directory, inbox, 6, null);
				SeedDeferredFolder (directory, trash, "Trash", FolderAttributes.Trash, 3, 6, null);
				SeedCachedOriginal (directory, 5, raw);
				using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ())) {
					using var command = db.CreateCommand ();

					db.Open ();
					command.CommandText = @"UPDATE entries SET payload=json_set(payload,
						'$.Size', $size + (key=printf('%032x',6)), '$.InternalDate',
						printf('2025-01-%02dT00:00:00Z',CASE WHEN key>printf('%032x',6) THEN 10+json_extract(payload,'$.Uid')
						ELSE 7-json_extract(payload,'$.Uid') END)) WHERE kind=1";
					command.Parameters.AddWithValue ("$size", raw.Length);
					command.ExecuteNonQuery ();
				}

				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, false, false);
				await client.Inbox.OpenAsync (FolderAccess.ReadOnly);
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					Assert.That (await account.PrefetchMessagesAsync (client, inbox, ids, raw.Length, budget), Is.EqualTo (4));
					Assert.That (await account.PrefetchMessagesAsync (client, inbox, ids, raw.Length, budget), Is.Zero);
					var rows = account.GetSummaries (inbox, 0, 6, SortOrder.Ascending);

					using var opened = account.OpenRetainedContent (rows[1].Key);
					Assert.That (opened.Length, Is.EqualTo (raw.Length));
					account.QueueAddFlags (rows[3].Key, MessageFlags.Flagged);
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				using var indexer = new OfflineImapAccount.ContentIndexer ();

				indexer.Attach (reopened);
				while (indexer.HasPendingWork)
					indexer.ProcessBatch (reopened);
				Assert.That (reopened.SearchCachedUids (inbox, 10, query).Matches, Is.EqualTo (ids.Take (5)));

				await client.GetFolder (SpecialFolder.Trash).OpenAsync (FolderAccess.ReadOnly);
				Assert.That (await reopened.PrefetchMessagesAsync (client, trash, ids.Take (2).ToArray (), raw.Length, budget), Is.EqualTo (2));
				Assert.That (await reopened.PrefetchMessagesAsync (client, trash, new[] { ids[2] }, raw.Length, budget), Is.Zero);
				Assert.That (reopened.SearchCachedUids (trash, 10, query).Matches, Is.EqualTo (ids.Take (2)));
				Assert.That (reopened.SearchCachedUids (inbox, 10, query).Matches, Is.EqualTo (new[] { ids[0], ids[1], ids[3], ids[4] }));

				await client.Inbox.OpenAsync (FolderAccess.ReadOnly);
				Assert.That (await reopened.PrefetchMessagesAsync (client, inbox, ids, raw.Length, budget), Is.Zero);
				// Shrinking the budget must work even when the requested UID is already retained.
				Assert.That (await reopened.PrefetchMessagesAsync (client, inbox, new[] { ids[1] }, raw.Length, 2 * raw.Length), Is.Zero);
				Assert.That (reopened.SearchCachedUids (inbox, 10, query).Matches, Is.EqualTo (new[] { ids[1], ids[3], ids[4] }));
				Assert.That (reopened.SearchCachedUids (trash, 10, query).Matches, Is.EqualTo (new[] { ids[1] }));
				Assert.That (reopened.TrimContent (0), Is.EqualTo (raw.Length));
				Assert.That (reopened.SearchCachedUids (inbox, 10, query).Matches, Is.EqualTo (new[] { ids[3] }));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestBackgroundContentIndexResumesAcrossCacheHandles ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, 70, null);
				for (int i = 1; i <= 70; i++)
					SeedCachedOriginal (directory, i, $"Subject: {i}\r\n\r\nbody {i % 69}");
				SeedCachedOriginal (directory, 70, "Subject: 1\r\n\r\nbody 1");

				using var indexer = new OfflineImapAccount.ContentIndexer ();
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					indexer.Attach (account);
					indexer.ProcessBatch (account);
					Assert.That (indexer.HasPendingWork, Is.True);
					Assert.Throws<OperationCanceledException> (() => indexer.ProcessBatch (account, new CancellationToken (true)));
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				using var command = db.CreateCommand ();

				db.Open ();
				command.CommandText = "SELECT count(*) FROM content_trigrams";
				Assert.That (command.ExecuteScalar (), Is.InRange (1L, 64L));
				indexer.Attach (reopened);
				while (indexer.HasPendingWork)
					indexer.ProcessBatch (reopened);

				Assert.That (command.ExecuteScalar (), Is.EqualTo (69));
				Assert.That (reopened.SearchIndex (folder, SearchQuery.BodyContains ("body 68")).Matches, Has.Count.EqualTo (1));
				Assert.That (reopened.TrimContent (0), Is.Zero);
				Assert.That (command.ExecuteScalar (), Is.Zero);
			} finally {
				Directory.Delete (directory, true);
			}
		}

		static string SeedCachedOriginal (string directory, int uid, string raw)
		{
			return SeedCachedOriginal (directory, uid, Encoding.UTF8.GetBytes (raw));
		}

		static string SeedCachedOriginal (string directory, int uid, byte[] bytes)
		{
			var digest = Convert.ToHexString (System.Security.Cryptography.SHA256.HashData (bytes)).ToLowerInvariant ();
			var bodies = Path.Combine (directory, "messages");
			var blob = Path.Combine (bodies, digest + ".blob");

			File.WriteAllBytes (blob, bytes);
			File.WriteAllText (Path.Combine (bodies, uid.ToString ("x32") + ".ref"), digest);

			return blob;
		}

		[Test]
		public void TestCachedBodyTrigramsFollowSharedContent ()
		{
			const string raw = "Subject: header-only\r\nContent-Type: multipart/mixed; boundary=outer\r\n\r\n" +
				"--outer\r\nContent-Type: text/plain\r\nContent-Transfer-Encoding: base64\r\n\r\naW52b2ljZQ==\r\n" +
				"--outer\r\nContent-Type: text/plain\r\nContent-Disposition: attachment\r\n\r\nprivate\r\n--outer--\r\n";
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var body = SearchQuery.BodyContains ("VoIcE");
			var header = SearchQuery.BodyContains ("header-only");

			try {
				SeedDeferredInbox (directory, folder, 2, null);
				var blob = SeedCachedOriginal (directory, 1, raw);
				SeedCachedOriginal (directory, 2, raw);

				using (var account = new OfflineImapAccount (directory, "test", true))
					Assert.That (account.SearchIndex (folder, body).Matches, Has.Count.EqualTo (2));

				using var reopened = new OfflineImapAccount (directory, "test", true);
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				using var command = db.CreateCommand ();

				db.Open ();
				command.CommandText = "SELECT count(*) FROM content_trigrams";
				Assert.That (command.ExecuteScalar (), Is.EqualTo (1));

				using (File.Open (blob, FileMode.Open, FileAccess.Read, FileShare.None)) {
					Assert.That (reopened.Search (folder, SearchQuery.Not (header)).Matches, Has.Count.EqualTo (2));
					Assert.That (reopened.SearchIndex (folder, SearchQuery.BodyContains ("private")).Matches, Is.Empty);
				}

				Assert.That (reopened.Search (folder, header.Or (body)).Matches, Has.Count.EqualTo (2));
				Assert.That (reopened.SearchIndex (folder, SearchQuery.MessageContains ("HEADER-ONLY")).Matches, Has.Count.EqualTo (2));
				Assert.That (reopened.Search (folder, SearchQuery.BodyContains ("oi")).Matches, Has.Count.EqualTo (2));

				File.Move (blob, blob + ".offline");
				Assert.That (reopened.SearchIndex (folder, SearchQuery.Not (header)).UnknownCount, Is.EqualTo (2));
				File.Move (blob + ".offline", blob);
				Assert.That (reopened.TrimContent (0), Is.Zero);
				Assert.That (command.ExecuteScalar (), Is.Zero);
				Assert.That (reopened.SearchIndex (folder, body).UnknownCount, Is.EqualTo (2));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestContentTrigramsVerifyIndividualParts ()
		{
			const string raw = "Content-Type: multipart/mixed; boundary=outer\r\n\r\n" +
				"--outer\r\nContent-Type: text/plain; charset=utf-8\r\n\r\ncaf\u00e9\0first\r\n" +
				"--outer\r\nContent-Type: text/plain\r\n\r\nsecond \"quoted\"\r\n--outer--\r\n";
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, 1, null);
				SeedCachedOriginal (directory, 1, raw);

				using var account = new OfflineImapAccount (directory, "test", true);

				Assert.That (account.Search (folder, SearchQuery.BodyContains ("second")).Matches, Has.Count.EqualTo (1));
				Assert.That (account.Search (folder, SearchQuery.BodyContains ("FIRST")).Matches, Has.Count.EqualTo (1));
				Assert.That (account.Search (folder, SearchQuery.BodyContains ("\"quoted\"")).Matches, Has.Count.EqualTo (1));
				Assert.That (account.Search (folder, SearchQuery.BodyContains ("CAF\u00c9")).Matches, Has.Count.EqualTo (1));
				Assert.That (account.Search (folder, SearchQuery.BodyContains ("first\nsecond")).Matches, Is.Empty);
			} finally {
				Directory.Delete (directory, true);
			}
		}

		sealed class TestContentProtector : IOfflineImapContentProtector
		{
			public void Protect (Stream input, Stream output)
			{
				using var stream = new GZipStream (output, CompressionMode.Compress, true);

				input.CopyTo (stream);
			}

			public Stream OpenRead (Stream input)
			{
				return new GZipStream (input, CompressionMode.Decompress);
			}
		}

		static IOfflineImapMetadataStore OpenSqliteStore (string path, string identity)
		{
			// The public content protector overload takes a store factory, not the built-in SQLite options.
			var type = typeof (OfflineImapAccount).Assembly.GetType ("MailKit.Net.Imap.Offline.OfflineImapDatabase", true);

			return (IOfflineImapMetadataStore) Activator.CreateInstance (type, path, identity, true);
		}

		[Test]
		public void TestProtectedContentIsNotIndexed ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, 1, null);
				var protector = new TestContentProtector ();
				using var input = new MemoryStream (Encoding.ASCII.GetBytes ("Subject: private\r\n\r\nconfidential"));
				using var bytes = new MemoryStream ();

				protector.Protect (input, bytes);
				SeedCachedOriginal (directory, 1, bytes.ToArray ());

				using var account = new OfflineImapAccount (directory, "test", OpenSqliteStore, protector);
				using var indexer = new OfflineImapAccount.ContentIndexer ();
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				using var command = db.CreateCommand ();

				indexer.Attach (account);
				indexer.ProcessBatch (account);
				Assert.That (indexer.HasPendingWork, Is.False);
				Assert.That (account.SearchIndex (folder, SearchQuery.BodyContains ("confidential")).Matches, Has.Count.EqualTo (1));
				Assert.That (account.Search (folder, SearchQuery.MessageContains ("private")).Matches, Has.Count.EqualTo (1));

				db.Open ();
				command.CommandText = "SELECT count(*) FROM content_trigrams";
				Assert.That (command.ExecuteScalar (), Is.Zero);
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestContentIndexResumesAndDoesNotRestoreEvictedBlobs ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var query = SearchQuery.BodyContains ("needle");

			try {
				SeedDeferredInbox (directory, folder, 101, null);
				for (int i = 1; i <= 101; i++)
					SeedCachedOriginal (directory, i, $"Subject: {i}\r\n\r\nneedle");

				using var account = new OfflineImapAccount (directory, "test", true);
				using var stop = new CancellationTokenSource ();
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				using var command = db.CreateCommand ();

				db.Open ();
				command.CommandText = "SELECT count(*) FROM content_trigrams";
				Assert.Throws<OperationCanceledException> (() => account.SearchIndex (folder, query, (count, _, _) => {
					if (count == 100)
						stop.Cancel ();
				}, stop.Token));
				Assert.That (command.ExecuteScalar (), Is.InRange (1L, 99L));

				var resumed = account.SearchIndex (folder, query, (count, _, _) => {
					if (count == 100)
						account.TrimContent (0);
				});

				Assert.That (resumed.Matches, Has.Count.EqualTo (100));
				Assert.That (resumed.UnknownCount, Is.EqualTo (1));
				Assert.That (command.ExecuteScalar (), Is.Zero);
				Assert.That (account.SearchIndex (folder, SearchQuery.Not (query)).UnknownCount, Is.EqualTo (101));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestSearchBackfillDoesNotRestoreReplacedRows ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, 1500, null);
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				db.Open ();
				using var command = db.CreateCommand ();
				using var account = new OfflineImapAccount (directory, "test", true);
				using var stop = new CancellationTokenSource ();

				Assert.Throws<OperationCanceledException> (() => account.SearchIndex (folder, SearchQuery.SubjectContains ("cached"), (examined, keys, unknown) => {
					if (examined == 50) {
						command.CommandText = @"UPDATE entries SET payload=replace(payload,'cached','changed')
							WHERE kind=1 AND json_extract(payload,'$.Uid')=1";
						command.ExecuteNonQuery ();
					}
					if (examined >= 1100)
						stop.Cancel ();
				}, stop.Token));

				command.CommandText = "SELECT count(*) FROM search_values";
				Assert.That (command.ExecuteScalar (), Is.InRange (1L, 1099L));
				var resumed = account.SearchIndex (folder, SearchQuery.SubjectContains ("changed"));
				Assert.That (resumed.Matches, Has.Count.EqualTo (1));
				Assert.That (resumed.Examined, Is.EqualTo (1500));
				Assert.That (command.ExecuteScalar (), Is.EqualTo (1500));
				account.QueueAddFlags (resumed.Matches[0], MessageFlags.Deleted);
				Assert.That (account.SearchIndex (folder, SearchQuery.NotDeleted.And (SearchQuery.SubjectContains ("changed"))).Matches, Is.Empty);
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public void TestPartialSearchEvidenceAfterRestart ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, 1, null);
				using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ())) {
					db.Open ();
					using var command = db.CreateCommand ();
					command.CommandText = @"UPDATE entries SET payload=json_set(payload,'$.HeaderValues',
						json_object('LIST-ID',json_array('first','SECOND'),'LIST-HELP',json_array())) WHERE kind=1";
					command.ExecuteNonQuery ();
				}

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					var key = account.GetSummaries (folder, 0, 1, SortOrder.Ascending).Single ().Key;
					Assert.That (account.Search (folder, SearchQuery.NotSeen).Unknown.Single ().Key, Is.EqualTo (key));
					account.QueueAddFlags (key, MessageFlags.Flagged, new[] { "local" });
					account.QueueRemoveFlags (key, MessageFlags.Draft, new[] { "removed" });
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);
				Assert.That (reopened.Search (folder, SearchQuery.HeaderContains ("List-Id", "second")).Matches, Has.Count.EqualTo (1));
				Assert.That (reopened.Search (folder, SearchQuery.Not (SearchQuery.HeaderContains ("LIST-HELP", ""))).Matches, Has.Count.EqualTo (1));
				Assert.That (reopened.Search (folder, SearchQuery.HeaderContains ("List-Post", "")).Unknown, Has.Count.EqualTo (1));
				Assert.That (reopened.Search (folder, SearchQuery.Flagged.And (SearchQuery.NotDraft)).Matches, Has.Count.EqualTo (1));
				Assert.That (reopened.Search (folder, SearchQuery.NotSeen).Unknown, Has.Count.EqualTo (1));
				Assert.That (reopened.Search (folder, SearchQuery.HasKeyword ("LOCAL").And (SearchQuery.NotKeyword ("REMOVED"))).Matches, Has.Count.EqualTo (1));
				Assert.That (reopened.Search (folder, SearchQuery.NotKeyword ("other")).Unknown, Has.Count.EqualTo (1));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestExplicitWorkerSearchAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				SeedDeferredInbox (directory, folder, 1, null);
				using var account = new OfflineImapAccount (directory, "test", true);
				var commands = CreateCommands ();
				Add (commands, ListCommand, Inbox);
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 1, 5));
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 1, 5));
				Add (commands, "UID SEARCH UID 1 UNSEEN", "* SEARCH 1\r\n");
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, true, false);
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				var worker = account.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false }, stop.Token);

				try {
					Assert.That (account.Search (folder, SearchQuery.NotSeen).Unknown, Has.Count.EqualTo (1));
					var result = await account.SearchAsync (folder, SearchQuery.NotSeen, stop.Token);
					Assert.That (result.Matches.Single ().Uid, Is.EqualTo (1));
					Assert.That (result.Unknown, Is.Empty);
				} finally {
					stop.Cancel ();
					if (worker.IsFaulted)
						await worker;
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestSearchIndexCompletionAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			try {
				SeedDeferredInbox (directory, folder, 201, null);
				using var account = new OfflineImapAccount (directory, "test", true);
				var commands = CreateCommands ();
				Add (commands, ListCommand, Inbox);
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 201, 5));
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 201, 5));
				Add (commands, "UID SEARCH UID 1:200 BODY needle", "* OK [ALERT] cancel search\r\n* SEARCH 1\r\n");
				// No SEARCH for UID 201 after cancellation. Fetch an original on the
				// same connection, which invalidates only the content generation.
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 201, 5));
				const string body = "Subject: example\r\n\r\nneedle";
				Add (commands, "UID FETCH 1 (BODY.PEEK[])", $"* 1 FETCH (UID 1 BODY[] {{{body.Length}}}\r\n{body})\r\n");
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 201, 5));
				Add (commands, "UID SEARCH UID 2:201 BODY needle", "* SEARCH 201\r\n");
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, true, false);
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (20));
				using var cancel = new CancellationTokenSource ();
				client.Alert += (_, _) => cancel.Cancel ();
				var worker = account.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false }, stop.Token);
				try {
					var index = account.SearchIndex (folder, SearchQuery.BodyContains ("needle"));
					Assert.That (index.UnknownCount, Is.EqualTo (201));
					// Make a second local evaluation fail if unchanged completion rescans.
					using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
					db.Open ();
					using var command = db.CreateCommand ();
					command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.Size','unreadable') WHERE kind=1 AND key=printf('%032x',1)";
					command.ExecuteNonQuery ();
					Assert.CatchAsync<OperationCanceledException> (async () => await account.CompleteSearchAsync (index, cancel.Token));
					Assert.That (cancel.IsCancellationRequested, Is.True);
					command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.Size',2048) WHERE kind=1 AND key=printf('%032x',1)";
					command.ExecuteNonQuery ();
					var first = account.GetSummaries (folder, 0, 1, SortOrder.Ascending).Single ().Key;
					using var original = await account.GetMessageAsync (first, stop.Token);
					var result = await account.CompleteSearchAsync (index, stop.Token);
					Assert.That (result.Matches, Has.Count.EqualTo (2));
					Assert.That (result.Matches[0], Is.EqualTo (first));
					Assert.That (result.UnknownCount, Is.Zero);
				} finally {
					stop.Cancel ();
					if (worker.IsFaulted)
						await worker;
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (2001, 0)]
		[TestCase (2001, 0, true)]
		[TestCase (401, 0, false, true, true)]
		[TestCase (401, 0, true, true, true)]
		[TestCase (500000, 1, Explicit = true, TestName = "BenchmarkContentDuringServerSearch")]
		[TestCase (500000, 1, false, true, Explicit = true, TestName = "BenchmarkBodyDuringServerSearch")]
		public async Task TestContentDuringServerSearchAsync (int count, int delay, bool reset = false, bool body = false, bool pause = false)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var trash = Guid.NewGuid ();
			try {
				SeedDeferredInbox (directory, inbox, count, null);
				SeedDeferredFolder (directory, trash, "Trash", FolderAttributes.Trash, 1, count, null);
				using var account = new OfflineImapAccount (directory, "test", true);
				var key = account.GetSummaries (trash, 0, 1, SortOrder.Ascending).Single ().Key;
				var commands = CreateCommands ();
				Add (commands, ListCommand, Inbox + "* LIST (\\Trash) \".\" Trash\r\n");
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, 5));
				Add (commands, "EXAMINE Trash (CONDSTORE)", SelectResponse (10, 1, 5));
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, 5));
				int batchSize = body ? 200 : 1000;
				string term = body ? "BODY needle" : "UNSEEN";
				for (int start = 1; start <= count; start += batchSize) {
					var end = Math.Min (start + batchSize - 1, count);
					var subset = end == start ? start.ToString () : $"{start}:{end}";
					Add (commands, $"UID SEARCH UID {subset} {term}", (start == 1 ? "* OK [ALERT] open message\r\n" : "") + $"* SEARCH {start}\r\n");
					if (start == 1) {
						Add (commands, "EXAMINE Trash (CONDSTORE)", SelectResponse (10, 1, 5));
						const string raw = "Subject: foreground\r\n\r\nbody";
						Add (commands, "UID FETCH 1 (BODY.PEEK[])", $"* 1 FETCH (UID 1 BODY[] {{{raw.Length}}}\r\n{raw})\r\n");
						Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (reset ? 11u : 10u, count, 5));
						if (reset)
							break;
					}
				}

				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, true, false, stream: new LatencyReplayStream (commands, delay));
				using var stop = new CancellationTokenSource (TimeSpan.FromMinutes (3));
				Task<long> read = null;
				client.Alert += (_, _) => read = TimeForegroundMessageAsync (account, key, stop.Token);
				var worker = account.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false, PollInterval = TimeSpan.FromMinutes (5) }, stop.Token);
				try {
					var index = account.SearchIndex (inbox, body ? SearchQuery.BodyContains ("needle") : SearchQuery.NotSeen);
					var reported = new List<Guid> ();
					long firstHit = -1;
					var timer = System.Diagnostics.Stopwatch.StartNew ();
					Func<OfflineImapSearchIndex, IReadOnlyList<Guid>, int, bool> progress = (baseline, keys, remaining) => {
						if (firstHit == -1 && keys.Count > 0)
							firstHit = timer.ElapsedMilliseconds;
						Assert.That (baseline, Is.SameAs (index));
						reported.Add (keys.Single ());
						Assert.That (remaining, Is.EqualTo (Math.Max (0, count - reported.Count * batchSize)));
						return !pause || reported.Count != 1;
					};
					if (pause) {
						index = await account.CompleteSearchAsync (index, progress, stop.Token);
						Assert.That (index.Matches, Is.EqualTo (reported));
						Assert.That (index.UnknownCount, Is.EqualTo (count - batchSize));
					}
					if (reset) {
						Assert.ThrowsAsync<InvalidOperationException> (async () => await account.CompleteSearchAsync (index, progress, stop.Token));
						Assert.That (reported, Has.Count.EqualTo (1));
					} else {
						var result = await account.CompleteSearchAsync (index, progress, stop.Token);
						Assert.That (result.Matches, Is.EqualTo (reported));
						Assert.That (result.Matches.Count, Is.EqualTo ((count + batchSize - 1) / batchSize));
					}
					timer.Stop ();
					TestContext.Out.WriteLine ($"{term}: first match {firstHit} ms, server completion {timer.ElapsedMilliseconds} ms, foreground wait {await read} ms; {count} messages, {delay} ms simulated response delay.");
				} finally {
					stop.Cancel ();
					if (worker.IsFaulted)
						await worker;
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestSearchIndexSharedSectionAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var trash = Guid.NewGuid ();
			var text = new BodyPartText (new MimeKit.ContentType ("text", "plain"), "1");
			try {
				SeedDeferredInbox (directory, inbox, 2, null);
				SeedDeferredFolder (directory, trash, "Trash", FolderAttributes.Trash, 1, 2, null);
				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				db.Open ();
				using var command = db.CreateCommand ();
				command.CommandText = @"UPDATE entries SET payload=json_set(payload,'$.BodyStructure',$body,'$.PartCacheKey',$source) WHERE kind=1 AND key=printf('%032x',3)";
				command.Parameters.AddWithValue ("$body", text.ToString ());
				command.Parameters.AddWithValue ("$source", new Guid (1.ToString ("x32")).ToString ());
				command.ExecuteNonQuery ();
				using var account = new OfflineImapAccount (directory, "test", true);
				var commands = CreateCommands ();
				Add (commands, ListCommand, Inbox + "* LIST (\\Trash) \".\" Trash\r\n");
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 2, 5));
				Add (commands, "EXAMINE Trash (CONDSTORE)", SelectResponse (10, 1, 5));
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 2, 5));
				const string body = "Subject: other\r\n\r\nbody";
				Add (commands, "UID FETCH 2 (BODY.PEEK[])", $"* 2 FETCH (UID 2 BODY[] {{{body.Length}}}\r\n{body})\r\n");
				Add (commands, "EXAMINE Trash (CONDSTORE)", SelectResponse (10, 1, 5));
				Add (commands, "UID SEARCH UID 1 BODY needle", "* SEARCH\r\n");
				AddReaderSection (commands, "1", "Content-Type: text/plain\r\n\r\n", "needle", 2, 1);
				Add (commands, "EXAMINE Trash (CONDSTORE)", SelectResponse (10, 1, 5));
				Add (commands, "UID SEARCH UID 1 SEEN", "* SEARCH\r\n");
				using var client = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (client, commands, true, false);
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				var worker = account.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false }, stop.Token);
				try {
					var bodyIndex = account.SearchIndex (trash, SearchQuery.BodyContains ("needle"));
					var flagIndex = account.SearchIndex (trash, SearchQuery.Seen);
					Assert.That (bodyIndex.UnknownCount, Is.EqualTo (1));
					command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.Size','unreadable') WHERE kind=1 AND key=printf('%032x',3)";
					command.ExecuteNonQuery ();
					using var other = await account.GetMessageAsync (new Guid (2.ToString ("x32")), stop.Token);
					Assert.That ((await account.CompleteSearchAsync (bodyIndex, stop.Token)).Matches, Is.Empty);
					using var shared = await account.GetBodyPartAsync (new Guid (1.ToString ("x32")), text, stop.Token);
					Assert.That ((await account.CompleteSearchAsync (flagIndex, stop.Token)).Matches, Is.Empty);
					command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.Size',2048) WHERE kind=1 AND key=printf('%032x',3)";
					command.ExecuteNonQuery ();
					var updated = await account.CompleteSearchAsync (bodyIndex, stop.Token);
					Assert.That (updated.UnknownCount, Is.Zero);
					Assert.That (updated.Matches.Single (), Is.EqualTo (new Guid (3.ToString ("x32"))));
				} finally {
					stop.Cancel ();
					if (worker.IsFaulted)
						await worker;
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		static async Task<long> TimeForegroundMessageAsync (OfflineImapAccount account, Guid key, CancellationToken token)
		{
			var timer = System.Diagnostics.Stopwatch.StartNew ();
			using var message = await account.GetMessageAsync (key, token);
			Assert.That (message.Subject, Is.EqualTo ("foreground"));
			return timer.ElapsedMilliseconds;
		}

		[TestCase ("subject", Explicit = true, TestName = "BenchmarkInboxSearchSubject")]
		[TestCase ("flags", Explicit = true, TestName = "BenchmarkInboxSearchFlags")]
		[TestCase ("text", Explicit = true, TestName = "BenchmarkInboxSearchText")]
		public void BenchmarkInboxSearch (string kind)
		{
			const int count = 500000;
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			try {
				SeedDeferredInbox (directory, folder, count, null);
				using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ())) {
					db.Open ();
					using var command = db.CreateCommand ();
					if (kind == "flags")
						command.CommandText = $"UPDATE entries SET payload=json_set(payload,'$.Fields',{(int) MessageSummaryItems.Flags},'$.Flags',{(int) MessageFlags.Seen}) WHERE kind=1";
					else
						command.CommandText = "UPDATE entries SET payload=replace(payload,'cached','needle') WHERE kind=1 AND json_extract(payload,'$.Uid')%10000=0";
					command.ExecuteNonQuery ();
				}
				if (kind == "text") {
					var bytes = Encoding.ASCII.GetBytes ("Subject: test\r\n\r\nneedle");
					string digest = Convert.ToHexString (System.Security.Cryptography.SHA256.HashData (bytes)).ToLowerInvariant ();
					var bodies = Path.Combine (directory, "messages");
					File.WriteAllBytes (Path.Combine (bodies, digest + ".blob"), bytes);
					for (int uid = 10000; uid <= count; uid += 10000)
						File.WriteAllText (Path.Combine (bodies, uid.ToString ("x32") + ".ref"), digest);
				}

				using var account = new OfflineImapAccount (directory, "test", true);
				var query = kind == "flags" ? SearchQuery.Seen : kind == "text" ? SearchQuery.MessageContains ("needle") : SearchQuery.SubjectContains ("needle");
				using var process = System.Diagnostics.Process.GetCurrentProcess ();
				GC.Collect ();
				var timer = System.Diagnostics.Stopwatch.StartNew ();
				long first = -1, sample = -100, peak = process.WorkingSet64;
				int matches = 0;
				var result = account.SearchIndex (folder, query, (examined, keys, unknown) => {
					matches += keys.Count;
					if (matches >= 50 && first < 0)
						first = timer.ElapsedMilliseconds;
					if (timer.ElapsedMilliseconds - sample >= 100 || examined == count) {
						process.Refresh ();
						peak = Math.Max (peak, process.WorkingSet64);
						sample = timer.ElapsedMilliseconds;
					}
				});
				TestContext.Out.WriteLine ($"{kind}: first 50 {first} ms, total {timer.ElapsedMilliseconds} ms, sampled peak working set {peak / 1048576.0:F1} MiB");
				Assert.That (result.Examined, Is.EqualTo (count));
				Assert.That (result.Matches.Count, Is.EqualTo (kind == "flags" ? count : 50));
				Assert.That (result.UnknownCount, Is.EqualTo (kind == "text" ? count - 50 : 0));
				if (kind == "subject") {
					timer.Restart ();
					var warm = account.SearchIndex (folder, query);
					TestContext.Out.WriteLine ($"Indexed subject: total {timer.ElapsedMilliseconds} ms");
					Assert.That (warm.Matches, Is.EqualTo (result.Matches));
					Assert.That (warm.UnknownCount, Is.Zero);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		static void SeedDeferredInbox (string directory, Guid folder, int count, int? sentinel, int firstReadable = 1)
		{
			using (new OfflineImapAccount (directory, "test", true)) { }

			SeedDeferredFolder (directory, folder, "INBOX", FolderAttributes.Inbox | FolderAttributes.Subscribed | FolderAttributes.HasNoChildren, count, 0, sentinel, firstReadable);
		}

		static void SeedDeferredFolder (string directory, Guid folder, string name, FolderAttributes attributes, int count, int keyOffset, int? sentinel, int firstReadable = 1)
		{
			using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());

			db.Open ();

			using var command = db.CreateCommand ();
			command.CommandText = @"INSERT INTO entries VALUES (0,replace($f,'-',''),json_object('Key',$f,'FullName',$name,'EncodedName',$name,
				'Attributes',$attributes,'UidValidity',10,'HighestModSeq',5,'SynchronizedCount',$count));
				WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<$count)
				INSERT INTO entries SELECT 1,printf('%032x',i+$offset),json_object('Key',printf('00000000-0000-0000-0000-%012x',i+$offset),
					'FolderKey',$f,'Uid',i,'Size',CASE WHEN i<$first THEN 'unreadable' ELSE 2048 END,'Envelope','(NIL ""cached"" NIL NIL NIL NIL NIL NIL NIL NIL)') FROM n;";
			command.Parameters.AddWithValue ("$f", folder.ToString ());
			command.Parameters.AddWithValue ("$count", count);
			command.Parameters.AddWithValue ("$attributes", (int) attributes);
			command.Parameters.AddWithValue ("$name", name);
			command.Parameters.AddWithValue ("$offset", keyOffset);
			command.Parameters.AddWithValue ("$first", firstReadable);
			command.ExecuteNonQuery ();

			if (sentinel.HasValue) {
				command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.Size','unreadable') WHERE kind=1 AND key=printf('%032x',$sentinel)";
				command.Parameters.AddWithValue ("$sentinel", sentinel.Value);
				Assert.That (command.ExecuteNonQuery (), Is.EqualTo (1), "Unreadable sentinel row was not seeded.");
			}
		}

		[TestCase (100, false)]
		[TestCase (100, true)]
		[TestCase (300000, false, Explicit = true)]
		[TestCase (500000, false, Explicit = true)]
		[TestCase (300000, true, Explicit = true)]
		[TestCase (500000, true, Explicit = true)]
		[TestCase (100, false, "arrival")]
		[TestCase (100, false, "flags")]
		[TestCase (100, false, "replace")]
		[TestCase (500000, false, "arrival", Explicit = true, TestName = "BenchmarkDeltaArrival")]
		[TestCase (500000, false, "flags", Explicit = true, TestName = "BenchmarkDeltaFlags")]
		[TestCase (500000, false, "replace", Explicit = true, TestName = "BenchmarkDeltaReplacement")]
		[TestCase (300, false, "flags", 201)]
		[TestCase (300, false, "flags", 201, true)]
		[TestCase (500000, false, "flags", 200, Explicit = true, TestName = "BenchmarkDeltaFlags200")]
		[TestCase (500000, false, "flags", 201, Explicit = true, TestName = "BenchmarkDeltaFlags201")]
		[TestCase (500000, false, "flags", 1000, Explicit = true, TestName = "BenchmarkDeltaFlags1000")]
		public async Task TestDeferredReconnectPageAsync (int count, bool unchanged, string delta = null, int changes = 1, bool disconnect = false)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();

			try {
				// The page path must not deserialize unrelated rows.
				SeedDeferredInbox (directory, folder, count, count <= 300 ? (delta != null ? 51 : 1) : null);

				var commands = CreateCommands ();

				Add (commands, ListCommand, Inbox);

				int exists = unchanged || delta == "flags" || delta == "replace" ? count : count + 1, modseq = unchanged ? 5 : 7;

				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, exists, modseq));

				const string fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
				int first = delta == null ? exists - 49 : 1;
				var response = string.Concat (Enumerable.Range (first, 50).Select (i => Summary (i, i, modseq)));

				Add (commands, $"FETCH {first}:{first + 49} {fields}", response);

				if (unchanged || delta != null)
					Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, exists, modseq));

				if (delta != null) {
					var membership = delta == "replace" ? $"1:{count - 1},{count + 1}" : $"1:{exists}";
					int uid = delta == "flags" ? count : count + 1;

					Add (commands, "UID SEARCH RETURN (ALL) ALL", $"* ESEARCH UID ALL {membership}\r\n");
					Add (commands, "UID SEARCH RETURN (ALL) MODSEQ 6", $"* ESEARCH UID ALL {FormatUidRange (uid - changes + 1, uid)} MODSEQ 7\r\n");

					if (delta == "flags") {
						for (int start = uid - changes + 1; start <= uid; start += 200) {
							int end = Math.Min (start + 199, uid);
							var flags = disconnect && end == uid ? "* BYE disconnected\r\n" : string.Concat (Enumerable.Range (start, end - start + 1)
								.Select (id => $"* {id} FETCH (UID {id} FLAGS (\\Seen) MODSEQ (7))\r\n"));

							Add (commands, $"UID FETCH {FormatUidRange (start, end)} (UID FLAGS MODSEQ) (CHANGEDSINCE 5)", flags);
						}
					} else {
						Add (commands, $"UID FETCH {uid} {fields}", Summary (exists, uid, 7));
					}
				}

				var timer = System.Diagnostics.Stopwatch.StartNew ();
				using var reader = new OfflineImapAccount (directory, "test", true);

				reader.SetWatchedFolder (folder);

				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, true, false, delta != null);

				if (disconnect) {
					await reader.DiscoverFoldersAsync (client);
					await reader.RefreshFirstPageAsync (client, folder, new[] { OrderBy.Index }, 50);

					Assert.ThrowsAsync<ImapProtocolException> (async () => await reader.RefreshFolderAsync (client, folder));

					reader.Dispose ();

					using var saved = new OfflineImapAccount (directory, "test", true);

					Assert.That (saved.GetFolders ().Single ().HighestModSeq, Is.EqualTo (5));
					Assert.That (saved.GetSummaries (folder, 0, changes, SortOrder.Descending).Select (m => m.Flags), Is.All.EqualTo (MessageFlags.None));
					return;
				}

				if (unchanged || delta != null) {
					using var stop = new CancellationTokenSource ();
					var options = new OfflineImapSyncOptions (_ => Task.FromResult (client)) {
						UseIdle = false, FirstPageOrder = new[] { delta == null ? OrderBy.ReverseIndex : OrderBy.Index }
					};

					// Replay I/O completes inline; the first incomplete await is the poll wait.
					var worker = reader.RunAsync (options, stop.Token);

					if (worker.IsCompleted)
						await worker;

					timer.Stop ();

					Assert.That (reader.Revision, Is.EqualTo (unchanged ? 2 : 3));

					using var host = System.Diagnostics.Process.GetCurrentProcess ();

					TestContext.Out.WriteLine ($"{count} cached messages: poll wait {timer.ElapsedMilliseconds} ms; test host peak {host.PeakWorkingSet64 / 1048576.0:F1} MiB.");
					stop.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);

					if (delta != null) {
						reader.Dispose ();

						using var saved = new OfflineImapAccount (directory, "test", true);
						var top = saved.GetSummaries (folder, 0, 2, SortOrder.Descending);

						Assert.That (top[0].Index, Is.EqualTo (exists - 1));
						Assert.That (top[0].UniqueId.Id, Is.EqualTo (delta == "flags" ? count : count + 1));
						Assert.That (top[1].UniqueId.Id, Is.EqualTo (delta == "arrival" ? count : count - 1));

						if (delta == "flags")
							Assert.That (saved.GetSummaries (folder, 0, changes, SortOrder.Descending).Select (m => m.Flags), Is.All.EqualTo (MessageFlags.Seen));

						Assert.That (saved.GetFolders ().Single ().HighestModSeq, Is.EqualTo (7));
					}

					return;
				}

				await reader.DiscoverFoldersAsync (client);

				var page = await reader.RefreshFirstPageAsync (client, folder, new[] { OrderBy.ReverseIndex }, 50);

				timer.Stop ();

				using var process = System.Diagnostics.Process.GetCurrentProcess ();

				TestContext.Out.WriteLine ($"{count} cached messages: confirmed page {timer.ElapsedMilliseconds} ms; test host peak {process.PeakWorkingSet64 / 1048576.0:F1} MiB.");
				Assert.That (page.Count, Is.EqualTo (50));
				Assert.That (page[1].Key.ToString ("N"), Is.EqualTo (count.ToString ("x32")));
				Assert.That (reader.GetFolders ().Single ().HighestModSeq, Is.EqualTo (5));

				reader.Dispose ();

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var persisted = reopened.GetSummaries (folder, 0, 50, SortOrder.Descending);

				Assert.That (persisted.Select (m => m.Key), Is.EqualTo (page.Select (m => m.Key)));
				Assert.That (persisted[1].Size, Is.EqualTo (2048));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		static async Task<long> MeasureBodyWaitAsync (OfflineImapAccount account, Guid key, CancellationToken token)
		{
			var timer = System.Diagnostics.Stopwatch.StartNew ();
			await account.EnsureContentAsync (key, token).ConfigureAwait (false);
			return timer.ElapsedMilliseconds;
		}

		static string SeenResponses (int start, int end)
		{
			return string.Concat (Enumerable.Range (start, Math.Max (0, end - start + 1))
				.Select (id => $"* {id} FETCH (UID {id} FLAGS (\\Seen) MODSEQ (7))\r\n"));
		}

		[TestCase (1200)]
		[TestCase (500000, Explicit = true, TestName = "BenchmarkForegroundDelta")]
		public async Task TestForegroundDeltaAsync (int count)
		{
			const int changes = 1000, batchSize = 200;
			const string raw = "Subject: foreground\r\n\r\nbody\r\n";
			var key = Guid.ParseExact (1.ToString ("x32"), "N");
			var folder = Guid.NewGuid ();
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			int first = count - changes + 1;
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, 7));
			Add (commands, "UID SEARCH RETURN (ALL) ALL", $"* ESEARCH UID ALL 1:{count}\r\n");
			Add (commands, "UID SEARCH RETURN (ALL) MODSEQ 6", $"* ESEARCH UID ALL {first}:{count} MODSEQ 7\r\n");
			Add (commands, $"UID FETCH {first}:{first + batchSize - 1} (UID FLAGS MODSEQ) (CHANGEDSINCE 5)",
				SeenResponses (first, first + batchSize - 1), "OK [ALERT] request body");
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, 7));
			Add (commands, "UID FETCH 1 (BODY.PEEK[])", $"* 1 FETCH (UID 1 BODY[] {{{raw.Length}}}\r\n{raw})\r\n");
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, 7));
			Add (commands, "UID SEARCH RETURN (ALL) ALL", $"* ESEARCH UID ALL 1:{count}\r\n");
			Add (commands, "UID SEARCH RETURN (ALL) MODSEQ 6", $"* ESEARCH UID ALL {first}:{count} MODSEQ 7\r\n");

			for (int start = first + batchSize; start <= count; start += batchSize) {
				int end = Math.Min (start + batchSize - 1, count);

				Add (commands, $"UID FETCH {start}:{end} (UID FLAGS MODSEQ) (CHANGEDSINCE 5)", SeenResponses (start, end));
			}

			try {
				SeedDeferredInbox (directory, folder, count, count == 1200 ? 2 : null);

				using var account = new OfflineImapAccount (directory, "test", true);
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, true, false, true);

				using var stop = new CancellationTokenSource (TimeSpan.FromMinutes (2));
				Task<long> wait = null;

				client.Alert += (sender, args) => wait = MeasureBodyWaitAsync (account, key, stop.Token);
				var timer = System.Diagnostics.Stopwatch.StartNew ();
				var worker = account.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false }, stop.Token);

				try {
					if (worker.IsCompleted)
						await worker;

					Assert.That (wait, Is.Not.Null);

					var elapsed = await wait;
					using var body = new StreamReader (account.OpenContent (key));

					Assert.That (body.ReadToEnd (), Is.EqualTo (raw));
					Assert.That (account.GetFolders ().Single ().HighestModSeq, Is.EqualTo (7));

					using var host = System.Diagnostics.Process.GetCurrentProcess ();

					TestContext.Out.WriteLine ($"Body wait {elapsed} ms; cycle {timer.ElapsedMilliseconds} ms; {changes / batchSize - 1} resumed flag FETCHes; peak {host.PeakWorkingSet64 / 1048576.0:F1} MiB.");
				} finally {
					stop.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		static void AddSwitchPage (List<ImapReplayCommand> commands, string name, int count, int modseq)
		{
			const string fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
			Add (commands, $"EXAMINE {name} (CONDSTORE)", SelectResponse (10, count, modseq));
			Add (commands, $"FETCH 1:50 {fields}", string.Concat (Enumerable.Range (1, 50).Select (id => Summary (id, id, modseq))));
		}

		[TestCase (1200)]
		[TestCase (1200, true)]
		[TestCase (1200, false, true)]
		[TestCase (500000, Explicit = true, TestName = "BenchmarkLateFolderSwitch")]
		[TestCase (500000, false, false, 80, Explicit = true, TestName = "BenchmarkSwitch80msReuse")]
		[TestCase (500000, true, false, 80, Explicit = true, TestName = "BenchmarkSwitch80msRestart")]
		public async Task TestLateFolderSwitchAsync (int count, bool changedWhileAway = false, bool arrivals = false, int latency = 0)
		{
			const int changes = 1000, batchSize = 200;
			var inbox = Guid.NewGuid ();
			var archive = Guid.NewGuid ();
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox + "* LIST (\\HasNoChildren) \".\" Archive\r\n");

			int first = count - changes + 1;

			for (int pass = 0; pass < 2; pass++) {
				int highest = changedWhileAway && pass == 1 ? 8 : 7;

				AddSwitchPage (commands, "INBOX", count, highest);
				Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, highest));
				Add (commands, "UID SEARCH RETURN (ALL) ALL", $"* ESEARCH UID ALL 1:{count}\r\n");
				Add (commands, "UID SEARCH RETURN (ALL) MODSEQ 6", $"* ESEARCH UID ALL {first}:{count} MODSEQ 7\r\n");

				int resume = pass == 1 && !changedWhileAway ? count - batchSize + 1 : first;

				for (int start = resume; start <= count; start += batchSize) {
					int end = start + batchSize - 1;
					bool switchNow = pass == 0 && end == count - batchSize;
					string fields = arrivals ? "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])" :
						"(UID FLAGS MODSEQ) (CHANGEDSINCE 5)";
					string response = arrivals ? string.Concat (Enumerable.Range (start, batchSize).Select (uid => Summary (uid, uid, highest))) : SeenResponses (start, end);

					Add (commands, $"UID FETCH {start}:{end} {fields}", response, switchNow ? "OK [ALERT] switch to Archive" : "OK completed");

					if (switchNow)
						break;
				}

				if (pass == 0) {
					AddSwitchPage (commands, "Archive", 50, 5);
					Add (commands, "EXAMINE Archive (CONDSTORE)", SelectResponse (10, 50, 5), "OK [ALERT] return to Inbox");
				}
			}

			try {
				SeedDeferredInbox (directory, inbox, arrivals ? count - changes : count, count == 1200 ? 51 : null);
				SeedDeferredFolder (directory, archive, "Archive", FolderAttributes.HasNoChildren, 50, count, null);

				using var account = new OfflineImapAccount (directory, "test", true);
				using var client = new ImapClient { TagPrefix = 'A' };
				using var stream = new LatencyReplayStream (commands, latency);

				await ConnectAsync (client, commands, true, false, true, stream);

				var timer = new System.Diagnostics.Stopwatch ();
				var resumeTimer = new System.Diagnostics.Stopwatch ();
				long beforeArchivePage = 0;

				stream.BeforeResponse = () => {
					if (timer.IsRunning && account.Revision > beforeArchivePage) {
						var page = account.GetSummaries (archive, 0, 50, SortOrder.Ascending);

						timer.Stop ();

						Assert.That (page.Select (m => m.Envelope.Subject), Is.EqualTo (Enumerable.Range (1, 50).Select (id => $"message {id}")));
					}
				};

				client.Alert += (sender, args) => {
					if (args.Message == "switch to Archive") {
						beforeArchivePage = account.Revision;
						timer.Start ();
						account.SetWatchedFolder (archive);
					} else {
						Assert.That (timer.IsRunning, Is.False);
						Assert.That (account.GetFolders ().Single (f => f.Key == inbox).HighestModSeq, Is.EqualTo (5));

						resumeTimer.Start ();
						account.SetWatchedFolder (inbox);
					}
				};

				using var stop = new CancellationTokenSource (TimeSpan.FromMinutes (2));
				var options = new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false, FirstPageOrder = new[] { OrderBy.Index } };
				var worker = account.RunAsync (options, stop.Token);

				try {
					if (worker.IsCompleted)
						await worker;

					resumeTimer.Stop ();

					Assert.That (timer.ElapsedTicks, Is.Positive);
					Assert.That (account.GetFolders ().Single (f => f.Key == inbox).HighestModSeq, Is.EqualTo (changedWhileAway ? 8 : 7));

					var page = account.GetSummaries (inbox, 0, changes, SortOrder.Descending);

					Assert.That (page.Select (m => (int) m.UniqueId.Id), Is.EqualTo (Enumerable.Range (first, changes).Reverse ()));

					if (arrivals)
						Assert.That (page.Select (m => m.Envelope.Subject), Is.EqualTo (page.Select (m => $"message {m.UniqueId.Id}")));
					else
						Assert.That (page.Select (m => m.Flags), Is.All.EqualTo (MessageFlags.Seen));

					TestContext.Out.WriteLine ($"{count} cached Inbox messages at {latency} ms RTT: Archive page {timer.Elapsed.TotalMilliseconds:F1} ms; return through Inbox checkpoint {resumeTimer.Elapsed.TotalMilliseconds:F1} ms; {(changedWhileAway ? 4 : 0)} repeated batches.");
				} finally {
					stop.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (false)]
		[TestCase (true)]
		public async Task TestUidNextContradictsUnchangedCheckpointAsync (bool cancel)
		{
			const string fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 1, 5) + "* OK [UIDNEXT 2] next\r\n");
			Add (commands, "UID SEARCH ALL", "* SEARCH 1\r\n");
			Add (commands, $"UID FETCH 1 {fields}", Summary (1, 1, 5));

			var replaced = SelectResponse (10, 1, 5) + "* OK [UIDNEXT 3] next\r\n";

			Add (commands, "EXAMINE INBOX (CONDSTORE)", replaced);
			Add (commands, "EXAMINE INBOX (CONDSTORE)", replaced);
			Add (commands, "UID SEARCH ALL", "* SEARCH 2\r\n");
			Add (commands, $"UID FETCH 2 {fields}", Summary (1, 2, 5) + (cancel ? "* OK [ALERT] cancel refresh\r\n" : ""));
			if (!cancel)
				Add (commands, "EXAMINE INBOX (CONDSTORE)", replaced);

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, true, false);

				Guid folder;

				using (var account = new OfflineImapAccount (directory, "test")) {
					await account.RefreshAsync (client);
					folder = account.GetFolders ().Single ().Key;
				}

				// An unrelated unreadable summary must never be materialized by the fallback.
				SeedDeferredFolder (directory, Guid.NewGuid (), "Archive", FolderAttributes.Archive, 50, 0, 1);

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					using var stop = new CancellationTokenSource ();
					client.Alert += (sender, args) => stop.Cancel ();

					if (cancel)
						Assert.CatchAsync<OperationCanceledException> (async () => await account.RefreshFolderAsync (client, folder, stop.Token));
					else
						await account.RefreshFolderAsync (client, folder, stop.Token);
				}

				using var reopened = new OfflineImapAccount (directory, "test", true);

				if (!cancel)
					await reopened.RefreshFolderAsync (client, folder);

				using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
				db.Open ();

				using var command = db.CreateCommand ();
				command.CommandText = "SELECT json_extract(payload,'$.SynchronizedUidNext') FROM entries WHERE kind=0 AND key=$key";
				command.Parameters.AddWithValue ("$key", folder.ToString ("N"));

				Assert.That (command.ExecuteScalar (), Is.EqualTo (cancel ? 2 : 3));
				Assert.That (reopened.GetSummaries (folder, 0, 2, SortOrder.Ascending).Single ().UniqueId.Id, Is.EqualTo (cancel ? 1 : 2));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (true, 5)]
		[TestCase (true, 6)]
		[TestCase (false, 5)]
		public async Task TestDeferredFullFolderCheckpointAsync (bool full, int highest)
		{
			const string fields = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 1, 5));
			if (full)
				Add (commands, "UID SEARCH ALL", "* SEARCH 1\r\n");
			Add (commands, (full ? "UID FETCH 1 " : "FETCH 1 ") + fields, Summary (1, 1, 5));
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 1, highest));

			if (!full || highest != 5) {
				Add (commands, "UID SEARCH ALL", "* SEARCH 1\r\n");
				if (full)
					Add (commands, "UID SEARCH MODSEQ 6", "* SEARCH 1 (MODSEQ 6)\r\n");
				Add (commands, "UID FETCH 1 (UID FLAGS MODSEQ)" + (full ? " (CHANGEDSINCE 5)" : ""), Summary (1, 1, highest));
			}

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, true, false);

				Guid key;

				using (var account = new OfflineImapAccount (directory, "test")) {
					await account.DiscoverFoldersAsync (client);

					key = account.GetFolders ().Single ().Key;

					if (full)
						await account.RefreshFolderAsync (client, key);
					else
						await account.RefreshFirstPageAsync (client, key, new[] { OrderBy.Index }, 1);
				}

				using var reader = new OfflineImapAccount (directory, "test", true);

				await reader.RefreshFolderAsync (client, key);

				Assert.That (reader.GetFolders ().Single ().HighestModSeq, Is.EqualTo (highest));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		/// <summary>
		/// Check the identity fields requested and persisted for a cached page.
		/// </summary>
		/// <remarks>
		/// Gmail identifiers can exceed the signed 64-bit range. If both extensions are available,
		/// use OBJECTID, including an explicit NIL thread identifier.
		/// </remarks>
		/// <param name="items">The identity fields requested by the folder policy.</param>
		/// <param name="objectId">Whether the server also advertises OBJECTID.</param>
		/// <param name="fetch">The expected additional FETCH items.</param>
		/// <param name="response">The corresponding server response fields.</param>
		/// <param name="emailId">The expected cached message identity.</param>
		/// <param name="threadId">The expected cached thread identity.</param>
		[TestCase (MessageSummaryItems.EmailId | MessageSummaryItems.ThreadId, false, "X-GM-MSGID X-GM-THRID",
			"X-GM-MSGID 18446744073709551615 X-GM-THRID 23", "gmail:18446744073709551615", "gmail:23")]
		[TestCase (MessageSummaryItems.EmailId, false, "X-GM-MSGID", "X-GM-MSGID 12", "gmail:12", null)]
		[TestCase (MessageSummaryItems.ThreadId, false, "X-GM-THRID", "X-GM-THRID 23", null, "gmail:23")]
		[TestCase (MessageSummaryItems.EmailId | MessageSummaryItems.ThreadId, true, "EMAILID THREADID",
			"EMAILID (12) THREADID NIL", "12", null)]
		public async Task TestCachedMessageIdentitiesAsync (MessageSummaryItems items, bool objectId, string fetch, string response,
			string emailId, string threadId)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var commands = CreateCommands ();
			var folder = Guid.NewGuid ();

			Add (commands, "EXAMINE INBOX", SelectResponse (10, 1, 0));
			Add (commands, $"UID FETCH 1 (UID FLAGS ENVELOPE {fetch})", Summary (1, 1, 0).Replace ("FLAGS ()", $"FLAGS () {response}"));

			try {
				SeedDeferredInbox (directory, folder, 1, null);
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, false, false);
				client.Capabilities.Add (ImapCapability.GMailExt1);
				if (objectId)
					client.Capabilities.Add (ImapCapability.ObjectID);

				using (var account = new OfflineImapAccount (directory, "test", true, new OfflineImapSummaryPolicy (items)))
					await account.RefreshUidPageAsync (client, folder, new[] { new UniqueId (10, 1) });

				using var reopened = new OfflineImapAccount (directory, "test", true);
				var message = reopened.GetSnapshot ().Messages.Single ();
				var summary = reopened.GetSummaries (folder).Single ();

				Assert.That (message.Fields & (MessageSummaryItems.EmailId | MessageSummaryItems.ThreadId), Is.EqualTo (items));
				Assert.That (summary.EmailId, Is.EqualTo (emailId));
				Assert.That (summary.ThreadId, Is.EqualTo (threadId));
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		/// <summary>
		/// Verify that refreshing the same UID after an OBJECTID upgrade replaces both Gmail identifiers.
		/// </summary>
		/// <remarks>
		/// The membership key survives the change, but a NIL THREADID must clear the old Gmail thread.
		/// </remarks>
		[Test]
		public async Task TestObjectIdReplacesCachedGMailIdentitiesAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var policy = new OfflineImapSummaryPolicy (MessageSummaryItems.EmailId | MessageSummaryItems.ThreadId);
			var commands = CreateCommands ();
			var folder = Guid.NewGuid ();

			Add (commands, "EXAMINE INBOX", SelectResponse (10, 1, 0));
			Add (commands, "UID FETCH 1 (UID FLAGS ENVELOPE X-GM-MSGID X-GM-THRID)",
				Summary (1, 1, 0).Replace ("FLAGS ()", "FLAGS () X-GM-MSGID 12 X-GM-THRID 23"));
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 1, 0));
			Add (commands, "FETCH 1 (UID FLAGS ENVELOPE EMAILID THREADID)",
				Summary (1, 1, 0).Replace ("FLAGS ()", "FLAGS () EMAILID (12) THREADID NIL"));

			try {
				SeedDeferredInbox (directory, folder, 1, null);
				using var account = new OfflineImapAccount (directory, "test", true, policy);
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, false, false);
				client.Capabilities.Add (ImapCapability.GMailExt1);

				var original = (await account.RefreshUidPageAsync (client, folder, new[] { new UniqueId (10, 1) })).Single ();

				Assert.That (original.EmailId, Is.EqualTo ("gmail:12"));
				Assert.That (original.ThreadId, Is.EqualTo ("gmail:23"));

				client.Capabilities.Add (ImapCapability.ObjectID);
				await account.RefreshFirstPageAsync (client, folder, new[] { OrderBy.Index }, 1);

				var updated = account.GetSummaries (folder).Single ();

				Assert.That (updated.Key, Is.EqualTo (original.Key));
				Assert.That (updated.EmailId, Is.EqualTo ("12"));
				Assert.That (updated.ThreadId, Is.Null);
				Assert.That (updated.Fields & MessageSummaryItems.ThreadId, Is.EqualTo (MessageSummaryItems.ThreadId));
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestUidValidityResetRebindsOnlyUniqueIdentitiesAsync ()
		{
			const string fetch = "(UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE BODY.PEEK[HEADER.FIELDS (REFERENCES)])";
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (20, 2, 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH 1 2\r\n");
			Add (commands, $"UID FETCH 1:2 {fetch}", Summary (1, 1, 0) + Summary (2, 2, 0));
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (21, 3, 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH 1 2 3\r\n");
			Add (commands, $"UID FETCH 1:3 {fetch}", Summary (1, 1, 0).Replace ("m1@", "m2@") +
				Summary (2, 2, 0).Replace ("m2@", "m1@") + Summary (3, 3, 0).Replace ("m3@", "m2@"));

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, false, false);
				await account.RefreshAsync (client);

				var original = account.GetSnapshot ().Messages.ToDictionary (m => m.Uid);
				account.QueueAddFlags (original[1].Key, MessageFlags.Seen);

				await account.RefreshAsync (client);

				var snapshot = account.GetSnapshot ();
				var current = snapshot.Messages;

				Assert.That (current.Single (m => m.Uid == 2).Key, Is.EqualTo (original[1].Key));
				Assert.That (current.Select (m => m.Key), Does.Not.Contain (original[2].Key));

				var pending = snapshot.Operations.Single ();

				Assert.That (pending.ExpectedValidity, Is.EqualTo (20));
				Assert.That (pending.ExpectedUid, Is.EqualTo (1));
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		static string Listed (string name, string id)
		{
			return $"* LIST () \".\" {name}\r\n* STATUS {name} (MAILBOXID ({id}))\r\n";
		}

		static void AddEmptyFolder (List<ImapReplayCommand> commands, string name, string id)
		{
			Add (commands, $"EXAMINE {name}", SelectResponse (10, 0, 0) + $"* OK [MAILBOXID ({id})] id\r\n");
			Add (commands, "UID SEARCH ALL", "* SEARCH\r\n");
		}

		[Test]
		public async Task TestMailboxIdTracksRenameDespiteNameReuseAsync ()
		{
			var commands = CreateCommands ();
			var login = commands[1];
			var caps = Encoding.ASCII.GetString (login.Response).Replace ("SPECIAL-USE]", "SPECIAL-USE OBJECTID]");
			commands[1] = new ImapReplayCommand (login.Command, Encoding.ASCII.GetBytes (caps));
			const string list = "LIST \"\" \"*\" RETURN (SUBSCRIBED CHILDREN STATUS (MAILBOXID))";
			const string inbox = Inbox + "* STATUS INBOX (MAILBOXID (i))\r\n";

			Add (commands, list, inbox + Listed ("Old", "a"));
			AddEmptyFolder (commands, "INBOX", "i");
			AddEmptyFolder (commands, "Old", "a");
			Add (commands, list, inbox + Listed ("Old", "b") + Listed ("Renamed", "a"));
			AddEmptyFolder (commands, "INBOX", "i");
			AddEmptyFolder (commands, "Old", "b");
			AddEmptyFolder (commands, "Renamed", "a");

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, false, false);
				await account.RefreshAsync (client);

				var old = account.GetSnapshot ().Folders.Single (f => f.FullName == "Old");

				await account.RefreshAsync (client);

				var folders = account.GetSnapshot ().Folders;

				Assert.That (folders.Single (f => f.FullName == "Renamed").Key, Is.EqualTo (old.Key));
				Assert.That (folders.Single (f => f.FullName == "Old").Key, Is.Not.EqualTo (old.Key));
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestNoncanonicalMailboxLocatorAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			const string broken = "* LIST () \".\" R&ACY-D\r\n";
			const string canonical = "* LIST () \".\" R&-D\r\n";

			try {
				Guid oldKey;
				var commands = CreateCommands ();

				Add (commands, ListCommand, Inbox + broken + canonical);
				AddEmptyMailbox (commands, "INBOX");
				AddEmptyMailbox (commands, "R&ACY-D");
				AddEmptyMailbox (commands, "R&-D");
				AddEmptyMailbox (commands, "R&ACY-D");

				using (var account = new OfflineImapAccount (directory, "test"))
				using (var client = new ImapClient { TagPrefix = 'A' }) {
					await ConnectAsync (client, commands, false, false);
					await account.RefreshAsync (client);
					var folders = account.GetSnapshot ().Folders.Where (f => f.FullName == "R&D").ToList ();
					Assert.That (folders, Has.Count.EqualTo (2));
					oldKey = folders.Single (f => f.EncodedName == "R&ACY-D").Key;
					await account.RefreshFolderAsync (client, oldKey);
					account.QueueSubscription (oldKey, true);
				}

				commands = CreateCommands ();

				Add (commands, ListCommand, Inbox + canonical);
				AddEmptyMailbox (commands, "INBOX");
				AddEmptyMailbox (commands, "R&-D");

				using (var account = new OfflineImapAccount (directory, "test"))
				using (var client = new ImapClient { TagPrefix = 'A' }) {
					await ConnectAsync (client, commands, false, false);
					await account.RefreshAsync (client);
					await account.ReplayAsync (client);

					var snapshot = account.GetSnapshot ();

					Assert.That (snapshot.Folders.Single (f => f.FullName == "R&D").Key, Is.Not.EqualTo (oldKey));
					Assert.That (snapshot.Operations.Single ().Status, Is.EqualTo (OfflineImapOperationStatus.Conflict));
				}
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		static void AddEmptyMailbox (List<ImapReplayCommand> commands, string encodedName)
		{
			Add (commands, "EXAMINE " + encodedName, SelectResponse (10, 0, 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH\r\n");
		}

		[TestCase ("expunged")]
		[TestCase ("present")]
		[TestCase ("replaced")]
		public async Task TestReplayFlagChangesAfterSourceRemovalAsync (string outcome)
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (10, 3, 0));

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var uids = new[] { new UniqueId (10, 1), new UniqueId (10, 2), new UniqueId (10, 3) };

			try {
				IList<Guid> keys;
				using (var client = new ImapClient { TagPrefix = 'A' })
				using (var account = new OfflineImapAccount (directory, "test", true)) {
					await ConnectAsync (client, commands, false, false);
					await account.DiscoverFoldersAsync (client);
					var folder = account.GetFolders ().Single ().Key;
					var remote = await account.OpenReadOnlyFolderAsync (client, folder);

					keys = account.SeedMessageUids (folder, remote.UidValidity, uids);
					account.QueueFlagDelta (keys, StoreAction.Add, MessageFlags.Seen);
					account.RemoveExpungedUids (folder, uids.Take (2).ToArray ());

					// General replay leaves a durable conflict at the head, as did older flag replay.
					await account.ReplayAsync (client);
					Assert.That (account.GetSnapshot ().Operations[0].Status, Is.EqualTo (OfflineImapOperationStatus.Conflict));
				}

				commands = CreateCommands ();
				Add (commands, "EXAMINE INBOX", SelectResponse (outcome == "replaced" ? 11u : 10u, 1, 0));
				if (outcome != "replaced")
					Add (commands, "UID FETCH 1 (UID FLAGS)", outcome == "present" ? "* 1 FETCH (UID 1 FLAGS ())\r\n" : "");
				if (outcome == "expunged") {
					Add (commands, "EXAMINE INBOX", SelectResponse (10, 1, 0));
					Add (commands, "UID FETCH 2 (UID FLAGS)", "");
					Add (commands, "SELECT INBOX", SelectResponse (10, 1, 0) + "* OK [PERMANENTFLAGS (\\Seen)] flags\r\n", "OK [READ-WRITE] selected");
					Add (commands, "UID STORE 3 +FLAGS.SILENT (\\Seen)", "");
				}

				using var retry = new ImapClient { TagPrefix = 'A' };
				await ConnectAsync (retry, commands, false, false);
				int confirmed = 0;
				using (var reopened = new OfflineImapAccount (directory, "test", true)) {
					int rejected = await reopened.ReplayFlagChangesAsync (retry, folder => {
						confirmed++;
						return Task.CompletedTask;
					}, CancellationToken.None);

					Assert.That (rejected, Is.Zero);
					Assert.That (confirmed, Is.EqualTo (outcome == "expunged" ? 1 : 0));
				}

				using var saved = new OfflineImapAccount (directory, "test", true);
				if (outcome == "expunged") {
					Assert.That (saved.HasJournalEntries, Is.False);
					Assert.That (saved.GetCachedMembership (keys[2]).IsSeen, Is.True);
				} else {
					Assert.That (saved.GetSnapshot ().Operations.Select (op => op.MessageKey), Is.EqualTo (keys));
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase ("partial")]
		[TestCase ("rejected")]
		[TestCase ("unverified")]
		public async Task TestBatchFlagReplayAsync (string outcome)
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 4, 5));
			Add (commands, "UID SEARCH ALL", "* SEARCH 1 2 3 4\r\n");
			Add (commands, "UID FETCH 1:4 (UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])",
				string.Concat (Enumerable.Range (1, 4).Select (i => Summary (i, i, 5))));
			Add (commands, "SELECT INBOX (CONDSTORE)", SelectResponse (10, 4, 5) + "* OK [PERMANENTFLAGS (\\Seen \\Flagged)] flags\r\n", "OK [READ-WRITE] selected");
			Add (commands, "UID STORE 1:3 (UNCHANGEDSINCE 5) +FLAGS.SILENT (\\Seen)", outcome == "unverified" ? "* BYE disconnected\r\n" : "",
				outcome == "rejected" ? "NO denied" : "OK [MODIFIED 2] stored");

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, true, false);

				using (var account = new OfflineImapAccount (directory, "test")) {
					await account.RefreshAsync (client);

					foreach (var message in account.GetSnapshot ().Messages.OrderBy (m => m.Uid))
						account.QueueAddFlags (message.Key, message.Uid == 4 ? MessageFlags.Flagged : MessageFlags.Seen);

					account.Dispose ();

					using var reopened = new OfflineImapAccount (directory, "test", true);

					await reopened.ReplayAsync (client);
				}

				using (var account = new OfflineImapAccount (directory, "test")) {
					if (client.IsAuthenticated)
						await account.ReplayAsync (client); // Blocked: no retransmission.

					var snapshot = account.GetSnapshot ();
					var pending = snapshot.Operations;

					if (outcome == "partial") {
						Assert.That (pending.Select (op => op.ExpectedUid), Is.EqualTo (new uint[] { 2, 4 }));
						Assert.That (snapshot.Messages.Where (m => m.Flags == MessageFlags.Seen).Select (m => m.Uid), Is.EquivalentTo (new uint[] { 1, 3 }));
					}

					foreach (var op in pending) {
						var expected = op.ExpectedUid == 4 ? OfflineImapOperationStatus.Pending :
							outcome == "unverified" ? OfflineImapOperationStatus.Uncertain : OfflineImapOperationStatus.Conflict;

						Assert.That (op.Status, Is.EqualTo (expected));
					}
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task TestReplaySetFlagsAsync (bool modified)
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 1, 5));
			Add (commands, "UID SEARCH ALL", "* SEARCH 1\r\n");
			Add (commands, "UID FETCH 1 (UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE MODSEQ BODY.PEEK[HEADER.FIELDS (REFERENCES)])",
				Summary (1, 1, 5).Replace ("FLAGS ()", "FLAGS (\\Recent \\Flagged old)"));
			// A UID expunged since our last sync is ignored by STORE, not a replay conflict.
			Add (commands, "SELECT INBOX (CONDSTORE)", SelectResponse (10, modified ? 1 : 0, 5) + "* OK [PERMANENTFLAGS (\\Seen \\Flagged \\*)] flags\r\n", "OK [READ-WRITE] selected");
			Add (commands, "UID STORE 1 (UNCHANGEDSINCE 5) FLAGS.SILENT (\\Seen)", "", modified ? "OK [MODIFIED 1] conflict" : "OK stored");

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, true, false);

				Guid folder;

				using (var account = new OfflineImapAccount (directory, "test")) {
					await account.RefreshAsync (client);

					folder = account.GetSnapshot ().Folders.Single ().Key;

					var original = account.GetSummaries (folder).Single ();

					account.QueueSetFlags (original.Key, MessageFlags.Seen);

					var edited = account.GetSummaries (folder).Single ();

					Assert.That (edited.Flags, Is.EqualTo (MessageFlags.Recent | MessageFlags.Seen));
					Assert.That (edited.Keywords, Is.Empty);
					Assert.That (original.Keywords, Does.Contain ("old"));
				}

				using (var account = new OfflineImapAccount (directory, "test")) {
					Assert.That (account.GetSummaries (folder).Single ().Keywords, Is.Empty);

					await account.ReplayAsync (client);

					var snapshot = account.GetSnapshot ();

					if (modified) {
						Assert.That (snapshot.Operations.Single ().Status, Is.EqualTo (OfflineImapOperationStatus.Conflict));
						Assert.That (snapshot.Messages.Single ().Keywords, Does.Contain ("old"));
					} else {
						Assert.That (snapshot.Operations, Is.Empty);
						Assert.That (snapshot.Messages.Single ().Keywords, Is.Empty);
					}
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase (true)]
		[TestCase (false)]
		[TestCase (false, true)]
		public async Task TestFiledPartSurvivesReplayAsync (bool move, bool chain = false)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var inbox = Guid.NewGuid ();
			var trash = Guid.NewGuid ();
			var junk = Guid.NewGuid ();
			var html = new BodyPartText (new MimeKit.ContentType ("text", "html"), "1");
			var pdf = PdfAttachment ("large.pdf", "2", 20000000);

			try {
				SeedDeferredInbox (directory, inbox, 2, 1);
				SeedDeferredFolder (directory, trash, "Trash", FolderAttributes.Trash, 1, 2, null);

				Guid source, result;

				using (var account = new OfflineImapAccount (directory, "test", true)) {
					source = account.GetSummaries (inbox, 0, 1, SortOrder.Descending).Single ().Key;

					var commands = CreateCommands ();
					Add (commands, ListCommand, Inbox + "* LIST (\\Trash) \".\" Trash\r\n");
					Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 2, 5));
					Add (commands, "EXAMINE Trash (CONDSTORE)", SelectResponse (10, 1, 5));
					AddReaderSection (commands, "1", "Content-Type: text/html\r\n\r\n", "<p>Filed</p>", 2, 2);

					using var client = new ImapClient { TagPrefix = 'A' };

					await ConnectAsync (client, commands, true, false);

					using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
					var worker = account.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false }, stop.Token);

					try {
						using var original = await account.GetBodyPartAsync (source, html, stop.Token);
					} finally {
						stop.Cancel ();

						if (worker.IsFaulted)
							await worker;

						Assert.CatchAsync<OperationCanceledException> (async () => await worker);
					}

					result = account.QueueCopy (source, trash, move).ResultKey;
					using var pending = await account.GetBodyPartAsync (result, html);

					Assert.That (((MimeKit.TextPart) pending).Text, Is.EqualTo ("<p>Filed</p>"));
				}

				if (chain) {
					SeedDeferredFolder (directory, junk, "Junk", FolderAttributes.Junk, 1, 3, null);
					using var offline = new OfflineImapAccount (directory, "test", true);
					result = offline.QueueCopy (result, junk, move: true).ResultKey;
				}

				for (int pass = 0; pass < 2; pass++) {
					using var account = new OfflineImapAccount (directory, "test", true);
					var filed = account.GetSummaries (chain ? junk : trash, 0, 1, SortOrder.Descending).Single ();

					if (pass == 0)
						Assert.That (account.TrimContent (0), Is.Positive);

					Assert.That (filed.Key, Is.EqualTo (result));
					Assert.That (filed.UniqueId.IsValid, Is.EqualTo (pass == 1));

					using var cached = await account.GetCachedBodyPartAsync (result, html);

					Assert.That (((MimeKit.TextPart) cached).Text, Is.EqualTo ("<p>Filed</p>"));
					Assert.That (await account.GetCachedBodyPartAsync (result, pdf), Is.Null);
					Assert.Throws<FileNotFoundException> (() => account.OpenContent (result));

					var files = Path.Combine (directory, "messages");

					Assert.That (Directory.GetFiles (files, "*.part"), Has.Length.EqualTo (1));
					Assert.That (Directory.GetFiles (files, "*.blob"), Has.Length.EqualTo (1));

					if (pass == 0) {
						var commands = CreateCommands ();
						Add (commands, "STATUS Trash (UIDVALIDITY)", "* STATUS Trash (UIDVALIDITY 10)\r\n");
						Add (commands, (move ? "SELECT" : "EXAMINE") + " INBOX (CONDSTORE)", SelectResponse (10, 2, 5),
							move ? "OK [READ-WRITE] selected" : "OK [READ-ONLY] selected");
						Add (commands, "UID FETCH 2 (UID FLAGS MODSEQ)", "* 2 FETCH (UID 2 FLAGS () MODSEQ (5))\r\n");
						Add (commands, $"UID {(move ? "MOVE" : "COPY")} 2 Trash", move ? "* 2 EXPUNGE\r\n" : "", "OK [COPYUID 10 2 37] completed");
						if (chain) {
							Add (commands, "STATUS Junk (UIDVALIDITY)", "* STATUS Junk (UIDVALIDITY 10)\r\n");
							Add (commands, "SELECT Trash (CONDSTORE)", SelectResponse (10, 2, 6), "OK [READ-WRITE] selected");
							Add (commands, "UID FETCH 37 (UID FLAGS MODSEQ)", "* 2 FETCH (UID 37 FLAGS () MODSEQ (6))\r\n");
							Add (commands, "UID MOVE 37 Junk", "* 2 EXPUNGE\r\n", "OK [COPYUID 10 37 81] moved");
						}

						using var client = new ImapClient { TagPrefix = 'A' };

						await ConnectAsync (client, commands, true, false);
						await account.ReplayAsync (client);

						Assert.That (account.HasJournalEntries, Is.False);
					} else {
						Assert.That (filed.UniqueId, Is.EqualTo (new UniqueId (10, chain ? 81u : 37u)));
						if (chain)
							await FetchFiledAttachmentAsync (account, result, pdf);

						// Only the confirmed destination participates in this new edit.
						// Its cached parts are still named for the original source.
						var edit = account.QueueCopy (result, inbox);
						Assert.That (account.TrimContent (0), Is.Positive);
						using var pinned = await account.GetCachedBodyPartAsync (result, html);
						Assert.That (pinned, Is.Not.Null);
						var blocked = CreateCommands ();
						Add (blocked, "STATUS INBOX (UIDVALIDITY)", $"* STATUS INBOX (UIDVALIDITY {(move ? 11 : 10)})\r\n");
						if (!move) {
							uint uid = filed.UniqueId.Id;
							Add (blocked, $"EXAMINE {(chain ? "Junk" : "Trash")} (CONDSTORE)", SelectResponse (10, 2, 7));
							Add (blocked, $"UID FETCH {uid} (UID FLAGS MODSEQ)", $"* 2 FETCH (UID {uid} FLAGS () MODSEQ (7))\r\n");
							Add (blocked, $"UID COPY {uid} INBOX", "", "OK copied without COPYUID");
						}
						using var replay = new ImapClient { TagPrefix = 'A' };
						await ConnectAsync (replay, blocked, true, false);
						await account.ReplayAsync (replay);
						Assert.That (account.TrimContent (0), Is.Positive);
						account.ResolveOperation (edit.Key, OfflineImapResolution.Discard);
						Assert.That (account.TrimContent (0), Is.Zero);
						Assert.That (await account.GetCachedBodyPartAsync (result, html), Is.Null);

						using var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ());
						db.Open ();

						using var command = db.CreateCommand ();
						command.CommandText = "SELECT COUNT(*) FROM entries WHERE kind=1 AND key=$key";
						command.Parameters.AddWithValue ("$key", source.ToString ("N"));

						Assert.That (command.ExecuteScalar (), Is.EqualTo (move ? 0 : 1));
					}
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		static async Task FetchFiledAttachmentAsync (OfflineImapAccount account, Guid result, BodyPart pdf)
		{
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox + "* LIST (\\Trash) \".\" Trash\r\n* LIST (\\Junk) \".\" Junk\r\n");
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 2, 5));

			foreach (var folder in account.GetFolders ().Where (f => f.FullName != "INBOX")) {
				bool final = folder.FullName == "Junk";
				Add (commands, $"EXAMINE {folder.FullName} (CONDSTORE)", SelectResponse (10, final ? 2 : 1, 7));
				Add (commands, "UID SEARCH RETURN (ALL) ALL", $"* ESEARCH UID ALL {(final ? "1,81" : "1")}\r\n");
				Add (commands, "UID SEARCH RETURN (ALL) MODSEQ 6", "* ESEARCH UID\r\n");
			}

			const string headers = "Content-Type: application/pdf\r\n\r\n";
			Add (commands, "EXAMINE Junk (CONDSTORE)", SelectResponse (10, 2, 7));
			Add (commands, "UID FETCH 81 (BODY.PEEK[2.MIME])", $"* 2 FETCH (UID 81 BODY[2.MIME] {{{headers.Length}}}\r\n{headers})\r\n");
			Add (commands, "UID FETCH 81 (BODY.PEEK[2])", "* 2 FETCH (UID 81 BODY[2] {4}\r\n%PDF)\r\n");
			using var client = new ImapClient { TagPrefix = 'A' };
			await ConnectAsync (client, commands, true, false, true);

			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
			var worker = account.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false }, stop.Token);
			try {
				if (worker.IsCompleted)
					await worker;
				using var attachment = (MimeKit.MimePart) await account.GetBodyPartAsync (result, pdf, stop.Token);
				using var bytes = new MemoryStream ();
				await attachment.Content.DecodeToAsync (bytes);
				Assert.That (Encoding.ASCII.GetString (bytes.ToArray ()), Is.EqualTo ("%PDF"));
				Assert.Throws<FileNotFoundException> (() => account.OpenContent (result));
			} finally {
				stop.Cancel ();
				if (!worker.IsFaulted)
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
			}
		}

		static async Task<long> TimeBodyReadAsync (OfflineImapAccount account, Guid key)
		{
			var timer = System.Diagnostics.Stopwatch.StartNew ();
			using var part = await account.GetBodyPartAsync (key, new BodyPartText (new MimeKit.ContentType ("text", "html"), "1"));
			var elapsed = timer.ElapsedMilliseconds;

			Assert.That (((MimeKit.TextPart) part).Text, Is.EqualTo ("interactive"));
			return elapsed;
		}

		static BodyPartBasic PdfAttachment (string name, string section, uint size)
		{
			return new BodyPartBasic (new MimeKit.ContentType ("application", "pdf"), section) {
				ContentDisposition = new MimeKit.ContentDisposition ("attachment") { FileName = name }, Octets = size
			};
		}

		static void AddReaderSection (List<ImapReplayCommand> commands, string section, string headers, string content, int count = 1, int uid = 1)
		{
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, count, 5));
			Add (commands, $"UID FETCH {uid} (BODY.PEEK[{section}.MIME])", $"* {uid} FETCH (UID {uid} BODY[{section}.MIME] {{{headers.Length}}}\r\n{headers})\r\n");
			Add (commands, $"UID FETCH {uid} (BODY.PEEK[{section}])", $"* {uid} FETCH (UID {uid} BODY[{section}] {{{content.Length}}}\r\n{content})\r\n");
		}

		[Test]
		public async Task TestReaderHtmlAndNestedAttachmentAsync ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var root = new BodyPartMultipart (new MimeKit.ContentType ("multipart", "mixed"), "");

			root.BodyParts.Add (new BodyPartText (new MimeKit.ContentType ("text", "html"), "1"));
			root.BodyParts.Add (PdfAttachment ("large.pdf", "2", 20 * 1024 * 1024));
			root.BodyParts.Add (new BodyPartMessage (new MimeKit.ContentType ("message", "rfc822"), "3") {
				Envelope = new Envelope (), Body = PdfAttachment ("inside.pdf", "3", 12)
			});

			var bytes = new byte[] { 37, 80, 68, 70, 0, 128, 255 };

			try {
				SeedDeferredInbox (directory, folder, 1, null);

				using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = Path.Combine (directory, "account.db"), Pooling = false }.ToString ())) {
					db.Open ();

					using var command = db.CreateCommand ();
					command.CommandText = "UPDATE entries SET payload=json_set(payload,'$.BodyStructure',$body) WHERE kind=1";
					command.Parameters.AddWithValue ("$body", root.ToString ());
					command.ExecuteNonQuery ();
				}

				for (int pass = 0; pass < 2; pass++) {
					using var account = new OfflineImapAccount (directory, "test", true);
					var message = account.GetSummaries (folder, 0, 1, SortOrder.Ascending).Single ();
					var choices = OfflineImapReader.ReaderParts.ListAttachments (message.Body).ToArray ();

					Assert.That (choices.Select (a => a.Part.PartSpecifier), Is.EqualTo (new[] { "2", "3", "3.1" }));
					Assert.That (choices.Last ().Name, Is.EqualTo ("inside.pdf"));
					Assert.That (await account.GetCachedBodyPartAsync (message.Key, choices[0].Part), Is.Null);

					if (pass == 1) {
						var offline = await OfflineImapReader.ReaderParts.ReadTextAsync (account, message, default);

						Assert.That (offline.Trim (), Is.EqualTo ("Read me"));
						Assert.That (await account.GetCachedBodyPartAsync (message.Key, choices[2].Part), Is.Null);
						Assert.That (account.Search (folder, SearchQuery.BodyContains ("read")).Matches.Single ().Key, Is.EqualTo (message.Key));
						Assert.That (account.Search (folder, SearchQuery.MessageContains ("READ")).Matches.Single ().Key, Is.EqualTo (message.Key));

						var blob = Directory.GetFiles (Path.Combine (directory, "messages"), "*.blob").Single ();

						using (File.Open (blob, FileMode.Open, FileAccess.Read, FileShare.None)) {
							Assert.That (account.Search (folder, SearchQuery.Not (SearchQuery.BodyContains ("absent"))).Unknown.Single ().Key, Is.EqualTo (message.Key));
							Assert.That (account.Search (folder, SearchQuery.MessageContains ("absent")).Unknown.Single ().Key, Is.EqualTo (message.Key));
						}
					}

					var commands = CreateCommands ();
					Add (commands, ListCommand, Inbox);
					Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 1, 5));

					if (pass == 0)
						AddReaderSection (commands, "1", "Content-Type: text/html\r\n\r\n", "<p>Read <b>me</b></p>");
					else
						AddReaderSection (commands, "3.1", "Content-Type: application/pdf\r\nContent-Transfer-Encoding: base64\r\n\r\n", Convert.ToBase64String (bytes));

					using var client = new ImapClient { TagPrefix = 'A' };

					await ConnectAsync (client, commands, true, false);

					using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
					var worker = account.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false }, stop.Token);

					try {
						if (pass == 0) {
							var rendered = await OfflineImapReader.ReaderParts.ReadTextAsync (account, message, stop.Token);

							Assert.That (rendered.Trim (), Is.EqualTo ("Read me"));
						} else {
							var target = Path.Combine (directory, "selected.pdf");

							await OfflineImapReader.ReaderParts.SaveAsync (account, message.Key, choices[2].Part, target, stop.Token);

							Assert.That (File.ReadAllBytes (target), Is.EqualTo (bytes));
						}

						Assert.That (await account.GetCachedBodyPartAsync (message.Key, choices[0].Part), Is.Null);
						Assert.Throws<FileNotFoundException> (() => account.OpenContent (message.Key));
					} finally {
						stop.Cancel ();

						if (worker.IsFaulted)
							await worker;

						Assert.CatchAsync<OperationCanceledException> (async () => await worker);
					}
				}
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[TestCase ("")]
		[TestCase ("<p>Read me</p>")]
		public async Task TestDemandBodyPartAsync (string html)
		{
			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));
			var folder = Guid.NewGuid ();
			var text = new BodyPartText (new MimeKit.ContentType ("text", "html"), "1");
			var attachment = new BodyPartBasic (new MimeKit.ContentType ("application", "octet-stream"), "2");
			const string headers = "Content-Type: text/html\r\n\r\n";
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 1, 5));
			Add (commands, "EXAMINE INBOX (CONDSTORE)", SelectResponse (10, 1, 5));
			Add (commands, "UID FETCH 1 (BODY.PEEK[1.MIME])", $"* 1 FETCH (UID 1 BODY[1.MIME] {{{headers.Length}}}\r\n{headers})\r\n");
			Add (commands, "UID FETCH 1 (BODY.PEEK[1])", $"* 1 FETCH (UID 1 BODY[1] {{{html.Length}}}\r\n{html})\r\n");

			try {
				SeedDeferredInbox (directory, folder, 1, null);

				using var account = new OfflineImapAccount (directory, "test", true);
				var key = account.GetSummaries (folder, 0, 1, SortOrder.Ascending).Single ().Key;
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, true, false);

				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				var worker = account.RunAsync (new OfflineImapSyncOptions (_ => Task.FromResult (client)) { UseIdle = false }, stop.Token);

				try {
					Assert.That (await account.GetCachedBodyPartAsync (key, text), Is.Null);

					var request = account.GetBodyPartAsync (key, text, stop.Token);

					await await Task.WhenAny (request, worker);
					using var entity = await request;

					Assert.That (((MimeKit.TextPart) entity).Text, Is.EqualTo (html));
				} finally {
					stop.Cancel ();

					if (!worker.IsFaulted)
						Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}

				account.Dispose ();

				using var reopened = new OfflineImapAccount (directory, "test", true);
				using var cached = await reopened.GetBodyPartAsync (key, text);

				Assert.That (((MimeKit.TextPart) cached).IsHtml, Is.True);
				Assert.That (((MimeKit.TextPart) cached).Text, Is.EqualTo (html));
				Assert.That (await reopened.GetCachedBodyPartAsync (key, attachment), Is.Null);
				Assert.ThrowsAsync<InvalidOperationException> (async () => await reopened.GetMessageAsync (key));
				Assert.That (reopened.TrimContent (0), Is.Zero);
				Assert.That (await reopened.GetCachedBodyPartAsync (key, text), Is.Null);
			} finally {
				Directory.Delete (directory, true);
			}
		}

		[Test]
		public async Task TestForegroundContentSelectionAsync ()
		{
			const string raw = "Subject: cached\r\n\r\nbody\r\n";
			var commands = CreateCommands ();

			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (11, 3, 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH 1 2 3\r\n");
			Add (commands, "UID FETCH 1:3 (UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE BODY.PEEK[HEADER.FIELDS (REFERENCES)])",
				Summary (1, 1, 0) + Summary (2, 2, 0) + Summary (3, 3, 0));
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (11, 3, 0));
			Add (commands, "UID FETCH 1 (BODY.PEEK[])", $"* 4 EXISTS\r\n* 1 FETCH (UID 1 BODY[] {{{raw.Length}}}\r\n{raw})\r\n");
			Add (commands, "EXAMINE INBOX", SelectResponse (11, 3, 0));
			Add (commands, "UID FETCH 3 (BODY.PEEK[])", $"* 3 FETCH (UID 3 BODY[] {{{raw.Length}}}\r\n{raw})\r\n");
			Add (commands, "EXAMINE INBOX", SelectResponse (11, 3, 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH 1 2 3\r\n");
			Add (commands, "UID FETCH 1:3 (UID FLAGS)", "");

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");
				using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));
				using var first = new CancellationTokenSource ();
				using var second = new CancellationTokenSource ();
				var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, false, false);
				await account.RefreshAsync (client);

				var keys = account.GetSnapshot ().Messages.OrderBy (m => m.Uid).Select (m => m.Key).ToArray ();

				foreach (var key in keys)
					Assert.Throws<FileNotFoundException> (() => account.OpenContent (key));

				var connected = new TaskCompletionSource<ImapClient> (TaskCreationOptions.RunContinuationsAsynchronously);
				var options = new OfflineImapSyncOptions (token => connected.Task) { UseIdle = false };
				var worker = account.RunAsync (options, stop.Token);
				var a = account.EnsureContentAsync (keys[0], first.Token);
				Task b = null, otherPane = null;
				Task<MimeKit.MimeMessage> c = null;

				client.Inbox.CountChanged += (sender, args) => {
					if (client.Inbox.Count != 4 || b != null)
						return;

					// A is in flight. One pane moves A -> B -> C; another still wants A.
					otherPane = account.EnsureContentAsync (keys[0], stop.Token);
					first.Cancel ();
					b = account.EnsureContentAsync (keys[1], second.Token);
					second.Cancel ();
					c = account.GetMessageAsync (keys[2], stop.Token);
				};

				try {
					connected.SetResult (client);

					long revision = account.Revision;

					while (revision < 3)
						revision = await account.WaitForChangeAsync (revision, stop.Token);

					Assert.CatchAsync<OperationCanceledException> (async () => await a);
					Assert.CatchAsync<OperationCanceledException> (async () => await b);

					await Task.WhenAll (otherPane, c);
					using var message = await c;

					Assert.That (message.Subject, Is.EqualTo ("cached"));
				} finally {
					stop.Cancel ();
					Assert.CatchAsync<OperationCanceledException> (async () => await worker);
				}

				using var cached = await account.GetMessageAsync (keys[2]);

				Assert.That (cached.TextBody, Is.EqualTo ("body\r\n").Or.EqualTo ("body\n"));

				var part = new BodyPartText (new MimeKit.ContentType ("text", "plain"), string.Empty);
				using var local = await account.GetBodyPartAsync (keys[2], part);

				Assert.That (((MimeKit.TextPart) local).Text, Is.EqualTo (cached.TextBody));
				Assert.That (Directory.GetFiles (Path.Combine (directory, "messages"), "*.part"), Is.Empty);

				using var reader = new StreamReader (account.OpenContent (keys[2]));

				Assert.That (reader.ReadToEnd (), Is.EqualTo (raw));
				Assert.ThrowsAsync<InvalidOperationException> (async () => await account.GetMessageAsync (keys[1]));
				Assert.ThrowsAsync<ArgumentException> (async () => await account.GetMessageAsync (Guid.Empty));
			} finally {
				Directory.Delete (directory, true);
			}
		}

		sealed class DownloadProgress : ITransferProgress
		{
			public long Bytes, Total;
			public void Report (long bytesTransferred) => Bytes = bytesTransferred;
			public void Report (long bytesTransferred, long totalSize) => (Bytes, Total) = (bytesTransferred, totalSize);
		}

		[Test]
		public async Task TestDownloadChecksValidityAndCachesContentAsync ()
		{
			const string raw = "Subject: cached\r\n\r\nbody\r\n";
			var commands = CreateCommands ();
			Add (commands, ListCommand, Inbox);
			Add (commands, "EXAMINE INBOX", SelectResponse (11, 1, 0));
			Add (commands, "UID SEARCH ALL", "* SEARCH 42\r\n");
			Add (commands, "UID FETCH 42 (UID FLAGS INTERNALDATE RFC822.SIZE ENVELOPE BODYSTRUCTURE BODY.PEEK[HEADER.FIELDS (REFERENCES)])", Summary (1, 42, 0));
			Add (commands, "EXAMINE INBOX", SelectResponse (12, 1, 0));
			Add (commands, "EXAMINE INBOX", SelectResponse (11, 1, 0));
			Add (commands, "UID FETCH 42 (BODY.PEEK[])", $"* 1 FETCH (UID 42 BODY[] {{{raw.Length}}}\r\n{raw})\r\n");

			var directory = Path.Combine (TestContext.CurrentContext.WorkDirectory, Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (directory, "test");
				using var client = new ImapClient { TagPrefix = 'A' };

				await ConnectAsync (client, commands, false, false);
				await account.RefreshAsync (client);

				var key = account.GetSnapshot ().Messages.Single ().Key;

				Assert.ThrowsAsync<InvalidOperationException> (async () => await account.DownloadMessageAsync (client, key));

				var transfer = new DownloadProgress ();
				await account.DownloadMessageAsync (client, key, CancellationToken.None, transfer);
				Assert.That ((transfer.Bytes, transfer.Total), Is.EqualTo (((long) raw.Length, (long) raw.Length)));
				await account.DownloadMessageAsync (client, key);

				using var reader = new StreamReader (account.OpenContent (key), Encoding.ASCII);

				Assert.That (reader.ReadToEnd (), Is.EqualTo (raw));
			} finally {
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}
	}
}
