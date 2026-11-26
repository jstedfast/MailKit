//
// Program.cs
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

static class Program
{
	const string Message = "From: user@example.org\r\nTo: me@example.org\r\nDate: Fri, 1 Jan 2021 00:00:00 +0000\r\nMessage-Id: <test@example.org>\r\nSubject: offline\r\n\r\nbody\r\n";

	static void Check (bool ok, string description)
	{
		if (!ok)
			throw new InvalidOperationException (description);
	}

	// Server state is independent of the consumer's SQLite database and survives reconnect.
	sealed class Mailboxes
	{
		public readonly Dictionary<uint, string> Inbox = new (), Archive = new ();
		public int Appends, Moves, Stores;
		public bool Flagged;
	}

	sealed class Wire (Mailboxes server) : Stream
	{
		const string Folders = "* LIST () \"/\" INBOX\r\n* LIST () \"/\" Archive\r\n";
		readonly StringBuilder request = new ();
		byte[] response = Encoding.ASCII.GetBytes ("* PREAUTH [CAPABILITY IMAP4rev1 LITERAL+ MOVE UIDPLUS] ready\r\n");
		int offset;
		string selected = "";
		bool eof;

		public long Written { get; private set; }

		string Exchange (string text)
		{
			Check (text.EndsWith ("\r\n", StringComparison.Ordinal), "Incomplete command: " + text);
			int space = text.IndexOf (' ');
			string tag = text[..space], command = text[(space + 1)..^2];
			string ok = tag + " OK done\r\n";
			switch (command) {
			case "LIST \"\" \"\"": return "* LIST (\\Noselect) \"/\" \"\"\r\n" + ok;
			case "LIST \"\" \"INBOX\"": return "* LIST () \"/\" INBOX\r\n" + ok;
			case "LIST \"\" \"*\"": return Folders + ok;
			case "LSUB \"\" \"*\"": return ok;
			case "STATUS INBOX (UIDVALIDITY)": return "* STATUS INBOX (UIDVALIDITY 10)\r\n" + ok;
			case "STATUS Archive (UIDVALIDITY)": return "* STATUS Archive (UIDVALIDITY 20)\r\n" + ok;
			case "EXAMINE INBOX": case "EXAMINE Archive": case "SELECT INBOX": case "SELECT Archive":
				selected = command.Split (' ')[1];
				bool inbox = selected == "INBOX";
				string access = command.StartsWith ("EXAMINE", StringComparison.Ordinal) ? "READ-ONLY" : "READ-WRITE";
				return $"* {(inbox ? server.Inbox.Count : server.Archive.Count)} EXISTS\r\n* FLAGS (\\Flagged)\r\n" +
					$"* OK [UIDVALIDITY {(inbox ? 10 : 20)}] valid\r\n* OK [PERMANENTFLAGS (\\Flagged)] flags\r\n{tag} OK [{access}] selected\r\n";
			case "UID SEARCH ALL" when server.Inbox.Count + server.Archive.Count == 0:
				return "* SEARCH\r\n" + ok;
			case "UID FETCH 17 (UID FLAGS)" when selected == "INBOX" && server.Inbox.ContainsKey (17):
				return "* 1 FETCH (UID 17 FLAGS ())\r\n" + ok;
			case "UID MOVE 17 Archive" when selected == "INBOX":
				server.Archive.Add (37, server.Inbox[17]);
				server.Inbox.Remove (17);
				server.Moves++;
				eof = true; // Apply MOVE, then close without COPYUID or tagged OK.
				return "";
			case "UID STORE 37 +FLAGS.SILENT (\\Flagged)" when selected == "Archive" && server.Archive.ContainsKey (37):
				server.Flagged = true;
				server.Stores++;
				return ok;
			default:
				if (command == $"APPEND INBOX {{{Message.Length}+}}\r\n{Message}") {
					server.Inbox.Add (17, Message);
					server.Appends++;
					return tag + " OK [APPENDUID 10 17] appended\r\n";
				}
				throw new InvalidOperationException ("Unexpected IMAP command: " + command);
			}
		}

		public override int Read (byte[] buffer, int start, int count)
		{
			if (offset == response.Length && !eof) {
				response = Encoding.ASCII.GetBytes (Exchange (request.ToString ()));
				request.Clear ();
				offset = 0;
			}
			int n = Math.Min (response.Length - offset, count);
			Array.Copy (response, offset, buffer, start, n);
			offset += n;
			return n;
		}

		public override void Write (byte[] buffer, int start, int count)
		{
			Written += count;
			request.Append (Encoding.ASCII.GetString (buffer, start, count));
		}

		public override void Flush () { }
		public override bool CanRead => true;
		public override bool CanWrite => true;
		public override bool CanSeek => false;
		public override long Length => throw new NotSupportedException ();
		public override long Position { get => throw new NotSupportedException (); set => throw new NotSupportedException (); }
		public override long Seek (long offset, SeekOrigin origin) => throw new NotSupportedException ();
		public override void SetLength (long value) => throw new NotSupportedException ();
	}

	static Task Connect (ImapClient client, Wire wire) =>
		client.ConnectAsync (wire, "localhost", 143, SecureSocketOptions.None);

	static async Task Queue (string path)
	{
		using var account = new OfflineImapAccount (path, "smoke");
		using (var client = new ImapClient ()) {
			await Connect (client, new Wire (new Mailboxes ()));
			await account.RefreshAsync (client);
		}
		var folders = account.GetSnapshot ().Folders;
		using var body = new MemoryStream (Encoding.ASCII.GetBytes (Message));
		var append = account.QueueAppend (folders.Single (f => f.FullName == "INBOX").Key, body);
		var move = account.QueueCopy (append.ResultKey, folders.Single (f => f.FullName == "Archive").Key, move: true);
		account.QueueAddFlags (move.ResultKey, MessageFlags.Flagged);
		Console.WriteLine ("Queued APPEND, MOVE and destination flag offline; exiting process.");
	}

	static async Task Recover (string path)
	{
		var server = new Mailboxes ();
		Guid moveKey, resultKey, archiveKey;
		using (var account = new OfflineImapAccount (path, "smoke")) {
			var state = account.GetSnapshot ();
			var ops = state.Operations;
			Check (ops.Select (op => op.Kind).SequenceEqual ([OfflineImapOperationKind.Append, OfflineImapOperationKind.Move,
				OfflineImapOperationKind.AddFlags]) && ops.All (op => op.Status == OfflineImapOperationStatus.Pending), "Restart lost pending journal");
			moveKey = ops[1].Key;
			resultKey = ops[1].ResultKey;
			archiveKey = state.Folders.Single (f => f.FullName == "Archive").Key;
			var projected = state.Messages.Single ();
			Check (projected.Key == resultKey && projected.FolderKey == archiveKey && projected.Uid == 0 &&
				projected.Flags == MessageFlags.Flagged, "Wrong optimistic destination after restart");
			using var client = new ImapClient ();
			await Connect (client, new Wire (server));
			await account.DiscoverFoldersAsync (client);
			await account.ReplayAsync (client);
			Check (!client.IsConnected && server.Moves == 1, "Did not disconnect after applying MOVE: " + account.GetSnapshot ().Operations.FirstOrDefault ()?.Error);
		}

		using (var account = new OfflineImapAccount (path, "smoke")) {
			using var client = new ImapClient ();
			var wire = new Wire (server);
			await Connect (client, wire);
			await account.DiscoverFoldersAsync (client);
			var ops = account.GetSnapshot ().Operations;
			Check (ops.Count == 2 && ops[0].Key == moveKey && ops[0].Status == OfflineImapOperationStatus.Uncertain &&
				ops[1].MessageKey == resultKey && ops[1].Status == OfflineImapOperationStatus.Pending, "Lost uncertain MOVE or its dependent edit");
			long before = wire.Written;
			await account.ReplayAsync (client);
			Check (wire.Written == before, "Automatic replay wrote to the server before resolution");
			var verified = server.Archive.Single ();
			Check (server.Inbox.Count == 0 && verified.Value == Message && !server.Flagged, "Cannot confirm server move");
			account.ResolveOperation (moveKey, OfflineImapResolution.ConfirmApplied, new UniqueId (20, verified.Key));
			Console.WriteLine ("Reopened: MOVE uncertain, replay sent 0 bytes; confirmed applied to Archive 20:37.");
			await account.ReplayAsync (client);
			before = wire.Written;
			await account.ReplayAsync (client);
			Check (wire.Written == before, "Repeated replay sent more commands");
		}

		using var reopened = new OfflineImapAccount (path, "smoke");
		var final = reopened.GetSnapshot ();
		var filed = final.Messages.Single ();
		Check (final.Operations.Count == 0 && filed.Key == resultKey && filed.FolderKey == archiveKey &&
			filed.Uid == 37 && filed.Flags == MessageFlags.Flagged, "Cache or journal incorrect after recovery");
		Check (server.Inbox.Count == 0 && server.Archive.Single ().Value == Message && server.Flagged &&
			server.Appends == 1 && server.Moves == 1 && server.Stores == 1, "Duplicate or lost remote mutation");
		Console.WriteLine ("PASS: APPEND=1 MOVE=1 destination STORE=1; INBOX empty, one flagged Archive message, journal empty.");
	}

	static Task Main (string[] args) => args[0] switch {
		"queue" => Queue (args[1]),
		"recover" => Recover (args[1]),
		_ => throw new ArgumentException ("Expected queue or recover")
	};
}
