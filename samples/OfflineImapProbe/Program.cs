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
using MailKit.Search;
using MailKit.Security;
using MimeKit;

static class Program
{
	const string Usage = """
		OfflineImapProbe --disposable <host> <user> <oauth|password> [--fallback]
		OfflineImapProbe --help
		Dedicated disposable test account only. Implicit TLS on port 993.
		Exchange: use oauth and enter an IMAP access token at the hidden prompt.
		--fallback disables MOVE; expect a blocked move, not a copy/delete workaround.
		No automatic cleanup. Inspect and manually remove only this run's folders and cache.
		""";

	sealed class ProbeFailure (string reason) : Exception (reason);

	static void Require (bool condition, string reason)
	{
		if (!condition)
			throw new ProbeFailure (reason);
	}

	static string ReadSecret (bool oauth)
	{
		Require (!Console.IsInputRedirected, "An interactive terminal is required.");
		Console.Write (oauth ? "IMAP OAuth access token (hidden): " : "IMAP password (hidden): ");
		var buffer = new StringBuilder ();
		for (;;) {
			var key = Console.ReadKey (intercept: true);
			if (key.Key == ConsoleKey.Enter)
				break;
			if (key.Key == ConsoleKey.Backspace && buffer.Length > 0)
				buffer.Length--;
			else if (!char.IsControl (key.KeyChar))
				buffer.Append (key.KeyChar);
		}
		Console.WriteLine ();
		Require (buffer.Length > 0, "Empty credential; stopped before connecting.");
		return buffer.ToString ();
	}

	static async Task ConnectAsync (ImapClient client, string host, string user, string secret, bool oauth, bool fallback)
	{
		await client.ConnectAsync (host, 993, SecureSocketOptions.SslOnConnect);
		if (oauth)
			await client.AuthenticateAsync (new SaslMechanismOAuth2 (user, secret));
		else
			await client.AuthenticateAsync (user, secret);

		if (fallback)
			client.Capabilities.Disable (ImapCapability.Move);
		Require (client.Capabilities.Contains (ImapCapability.UidPlus), "Unsupported: UIDPLUS is required for a verifiable append UID.");
		Require (fallback || client.Capabilities.Contains (ImapCapability.Move), "Unsupported: server lacks MOVE. Use --fallback to verify safe refusal.");
	}

	static async Task<IMailFolder> CreateEmptyAsync (IMailFolder root, string name)
	{
		string path = root.FullName.Length == 0 ? name : root.FullName + root.DirectorySeparator + name;
		Console.WriteLine ($"Creating probe folder: {path}");
		var folder = await root.CreateAsync (name, true);
		if (folder == null || folder.FullName != path)
			throw new ProbeFailure ("Server did not return the requested folder.");
		await folder.OpenAsync (FolderAccess.ReadOnly);
		Require (folder.Count == 0, "Probe folder was not empty; stopping.");
		return folder;
	}

	static Guid[] Queue (OfflineImapAccount account, Guid source, Guid destination, string marker)
	{
		using var content = new MemoryStream ();
		using var message = new MimeMessage {
			MessageId = marker, Subject = "Offline IMAP probe", Body = new TextPart ("plain") { Text = marker }
		};
		message.From.Add (new MailboxAddress ("Probe", "probe@example.invalid"));
		message.To.Add (message.From[0]);
		message.WriteTo (content);
		content.Position = 0;
		var append = account.QueueAppend (source, content);
		var move = account.QueueCopy (append.ResultKey, destination, move: true);
		var flag = account.QueueAddFlags (move.ResultKey, MessageFlags.Flagged);
		return [append.Key, move.Key, flag.Key];
	}

	static void VerifyJournal (OfflineImapAccount account, Guid[] keys, bool fallback)
	{
		var journal = account.GetSnapshot ().Operations;
		if (fallback) {
			Require (journal.Count == 2 && journal[0].Key == keys[1] && journal[0].Status == OfflineImapOperationStatus.Conflict &&
				journal[0].Error == $"Safe replay requires {ImapCapability.Move}." &&
				journal[1].Key == keys[2] && journal[1].Status == OfflineImapOperationStatus.Pending,
				"Expected only a missing-MOVE conflict followed by the pending flag.");
		} else {
			Require (journal.Count == 0, "Replay did not drain the journal.");
		}
	}

	static async Task VerifyFolderAsync (IMailFolder folder, string marker, bool present, bool flagged)
	{
		await folder.OpenAsync (FolderAccess.ReadOnly);
		var uids = await folder.SearchAsync (SearchQuery.All); // Include even \Deleted duplicates.
		Require (uids.Count == (present ? 1 : 0), "Unexpected server message count in a probe folder.");
		if (present) {
			var summaries = await folder.FetchAsync (uids, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags);
			var row = summaries.SingleOrDefault (s => s.UniqueId == uids[0]);
			Require (row?.Envelope?.MessageId == marker, "Server Message-Id did not match this run.");
			Require (row!.Flags.HasValue && (row.Flags.Value & (MessageFlags.Flagged | MessageFlags.Deleted)) ==
				(flagged ? MessageFlags.Flagged : MessageFlags.None), "Unexpected server flags.");
		}
	}

	static async Task RunAsync (string host, string user, bool oauth, bool fallback)
	{
		string secret = ReadSecret (oauth);
		string prefix = "OfflineImapProbe-" + Guid.NewGuid ().ToString ("N");
		string marker = prefix + "@example.invalid";
		string cache = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "OfflineImapProbe", prefix);
		string accountId = $"{user}@{host}:993";
		string sourcePath, destinationPath;
		Guid[] keys;

		Require (!Path.Exists (cache), "Refusing to reuse a cache.");
		Console.WriteLine ($"Marker: {marker}\nCache: {cache}\nManual cleanup only; retain these paths even on failure.");
		using (var account = new OfflineImapAccount (cache, accountId)) {
			Guid sourceKey, destinationKey;
			using (var client = new ImapClient ()) {
				await ConnectAsync (client, host, user, secret, oauth, fallback);
				var root = client.GetFolder (client.PersonalNamespaces[0]);
				var children = await root.GetSubfoldersAsync (subscribedOnly: false);
				Require (!children.Any (f => f.Name.StartsWith (prefix, StringComparison.OrdinalIgnoreCase)), "Probe name collision; no folders created.");
				sourcePath = (await CreateEmptyAsync (root, prefix + "-source")).FullName;
				destinationPath = (await CreateEmptyAsync (root, prefix + "-destination")).FullName;
				await account.DiscoverFoldersAsync (client);
				var folders = account.GetSnapshot ().Folders;
				sourceKey = folders.Single (f => f.FullName == sourcePath).Key;
				destinationKey = folders.Single (f => f.FullName == destinationPath).Key;
				await account.RefreshFolderAsync (client, sourceKey);
				await account.RefreshFolderAsync (client, destinationKey);
				await client.DisconnectAsync (true);
			}
			Console.WriteLine ("Disconnected. Queuing append, move and flag on the move result.");
			keys = Queue (account, sourceKey, destinationKey, marker);
		}

		// Reopen again after the first replay to catch a non-durable acknowledgment
		// (or conflict) that might otherwise cause a duplicate on the next login.
		for (int pass = 1; pass <= 2; pass++) {
			Console.WriteLine ($"Reopen/reconnect {pass}: checking journal, then both folders on the server.");
			using var account = new OfflineImapAccount (cache, accountId);
			if (pass == 1) {
				var journal = account.GetSnapshot ().Operations;
				Require (journal.Select (op => op.Key).SequenceEqual (keys) && journal.All (op => op.Status == OfflineImapOperationStatus.Pending),
					"Pending journal did not survive reopen.");
			} else {
				VerifyJournal (account, keys, fallback);
			}
			using var client = new ImapClient ();
			await ConnectAsync (client, host, user, secret, oauth, fallback);
			var source = await client.GetFolderAsync (sourcePath);
			var destination = await client.GetFolderAsync (destinationPath);
			await account.ReplayAsync (client);
			VerifyJournal (account, keys, fallback);
			await VerifyFolderAsync (source, marker, fallback, false);
			await VerifyFolderAsync (destination, marker, !fallback, true);
			await client.DisconnectAsync (true);
		}
		Console.WriteLine (fallback ? "PASS: MOVE refused safely; one unflagged source, destination empty." :
			"PASS: source empty; exactly one flagged destination marker after both replays.");
	}

	static async Task<int> Main (string[] args)
	{
		if (args is ["--help"]) {
			Console.WriteLine (Usage);
			return 0;
		}
		if (args.Length is < 4 or > 5 || args[0] != "--disposable" ||
			args[1].StartsWith ('-') || Uri.CheckHostName (args[1]) == UriHostNameType.Unknown ||
			string.IsNullOrWhiteSpace (args[2]) || args[2].StartsWith ('-') || args[2].Any (char.IsControl) ||
			args[3] is not ("oauth" or "password") || (args.Length == 5 && args[4] != "--fallback")) {
			Console.Error.WriteLine (Usage);
			return 2;
		}
		try {
			await RunAsync (args[1], args[2], args[3] == "oauth", args.Length == 5);
			return 0;
		} catch (ProbeFailure ex) {
			Console.Error.WriteLine (ex.Message);
		} catch (Exception ex) {
			// Server responses and authentication errors are not safe diagnostics.
			Console.Error.WriteLine ($"Probe stopped ({ex.GetType ().Name}); server details withheld.");
		}
		return 1;
	}
}
