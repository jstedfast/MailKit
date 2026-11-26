//
// OfflineImapSearchTests.cs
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

using MailKit;
using MailKit.Net.Imap.Offline;
using MailKit.Search;

namespace UnitTests.Net.Imap.Offline {
	[TestFixture]
	public class OfflineImapSearchTests
	{
		[Test]
		public void TestTopLevelHeaders ()
		{
			const string raw = "Subject: example\r\nContent-Type: multipart/mixed; boundary=outer\r\n\r\n" +
				"--outer\r\nContent-Type: text/plain\r\nContent-Description: nested only\r\n\r\nbody\r\n--outer--\r\n";
			var root = Path.Combine (TestContext.CurrentContext.WorkDirectory, "offline-search-" + Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (root, "test");
				var folder = account.QueueCreateFolder (Guid.Empty, "Drafts").ResultKey;
				using var content = new MemoryStream (System.Text.Encoding.ASCII.GetBytes (raw));

				account.QueueAppend (folder, content);

				Assert.That (account.Search (folder, SearchQuery.HeaderContains ("Subject", "example")).Matches, Has.Count.EqualTo (1));
				Assert.That (account.Search (folder, SearchQuery.HeaderContains ("content-type", "MULTIPART/MIXED")).Matches, Has.Count.EqualTo (1));
				Assert.That (account.Search (folder, SearchQuery.MessageContains ("multipart/mixed")).Matches, Has.Count.EqualTo (1));
				Assert.That (account.Search (folder, SearchQuery.HeaderContains ("Content-Description", "nested only")).Matches, Is.Empty);
			} finally {
				Directory.Delete (root, true);
			}
		}

		[Test]
		public async Task TestPendingContentAndCacheOnlySearch ()
		{
			var root = Path.Combine (TestContext.CurrentContext.WorkDirectory, "offline-search-" + Guid.NewGuid ().ToString ("N"));

			try {
				using var account = new OfflineImapAccount (root, "test");
				var folder = account.QueueCreateFolder (Guid.Empty, "Drafts").ResultKey;
				var revision = account.Revision;
				var changed = account.WaitForChangeAsync (revision);
				var data = System.Text.Encoding.ASCII.GetBytes ("Subject: offline\r\nContent-Type: text/plain\r\n\r\nneedle");
				using var content = new MemoryStream (data);
				var draft = account.QueueAppend (folder, content).ResultKey;

				Assert.That (await changed, Is.GreaterThan (revision));

				content.Position = 0;
				account.QueueAppend (folder, content);

				Assert.That (Directory.GetFiles (Path.Combine (root, "messages"), "*.blob"), Has.Length.EqualTo (1));
				Assert.That (account.TrimContent (0), Is.GreaterThan (0), "Pending append data must not be evicted");

				using var cached = account.OpenContent (draft);
				using var copy = new MemoryStream ();

				cached.CopyTo (copy);

				Assert.That (copy.ToArray (), Is.EqualTo (data));
				Assert.That (account.Search (folder, SearchQuery.BodyContains ("NEEDLE")).Matches, Has.Count.EqualTo (2));
				Assert.That (account.Search (folder, SearchQuery.Not (SearchQuery.GMailRawSearch ("unknown"))).Unknown, Has.Count.EqualTo (2));
				Assert.That (account.Search (folder, SearchQuery.Seen.And (SearchQuery.GMailRawSearch ("unknown"))).Unknown, Is.Empty);
			} finally {
				Directory.Delete (root, true);
			}
		}
	}
}
