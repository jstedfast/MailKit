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

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Imap.Offline;
using MailKit.Search;
using MailKit.Security;

namespace OfflineImapReader;

static class Program
{
	internal const int FirstPageSize = 50;
	const string Usage = "OfflineImapReader [--offline] <host> <username> [TLS port (default 993)]";

	internal static string Plain (string value) =>
		string.Concat (value.Select (c => char.IsControl (c) || char.GetUnicodeCategory (c) == UnicodeCategory.Format ? ' ' : c));

	static string ReadPassword ()
	{
		if (Console.IsInputRedirected)
			throw new InvalidOperationException ("Use an interactive terminal for the password prompt.");

		Console.Write ("IMAP password (or app password): ");
		var password = new StringBuilder ();
		while (true) {
			var key = Console.ReadKey (true);
			if (key.Key == ConsoleKey.Enter)
				break;
			if (key.Key == ConsoleKey.Backspace && password.Length > 0)
				password.Length--;
			else if (!char.IsControl (key.KeyChar))
				password.Append (key.KeyChar);
		}
		Console.WriteLine ();
		return password.ToString ();
	}

	static async Task<ImapClient> ConnectAsync (string host, int port, string user, string password, CancellationToken token)
	{
		var client = new ImapClient ();
		try {
			await client.ConnectAsync (host, port, SecureSocketOptions.SslOnConnect, token);
			await client.AuthenticateAsync (user, password, token);
			return client;
		} catch {
			client.Dispose ();
			throw;
		}
	}

	static async Task<int> Main (string[] args)
	{
		bool offline = args.FirstOrDefault () == "--offline";
		if (offline)
			args = args.Skip (1).ToArray ();
		int port = 993;
		if (args.Length < 2 || args.Length > 3 || (args.Length == 3 && (!int.TryParse (args[2], out port) || port < 1 || port > 65535))) {
			Console.WriteLine (Usage);
			return args.SequenceEqual (new[] { "--help" }) ? 0 : 2;
		}

		string host = args[0], user = args[1];
		var identity = $"{host.ToLowerInvariant ()}\0{port}\0{user}";
		var digest = Convert.ToHexString (SHA256.HashData (Encoding.UTF8.GetBytes (identity)));
		var cache = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "OfflineImapReader", digest);
		using var stop = new CancellationTokenSource ();
		ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel (); };
		Console.CancelKeyPress += cancel;
		try {
			var startup = Stopwatch.StartNew ();
			using var account = new OfflineImapAccount (cache, digest, deferMessageLoad: true, OfflineImapSummaryPolicy.Reader);
			long openMs = startup.ElapsedMilliseconds;
			if (account.HasJournalEntries)
				throw new InvalidOperationException ("This cache has journaled edits. The read-only reader will not replay them.");

			var reader = new Reader (account, startup, openMs, startup.ElapsedMilliseconds - openMs);
			Task? worker = null;
			if (!offline) {
				startup.Stop ();
				var password = ReadPassword ();
				startup.Start ();
				var options = new OfflineImapSyncOptions (token => ConnectAsync (host, port, user, password, token)) {
					FirstPageOrder = new[] { OrderBy.ReverseIndex }, FirstPageSize = FirstPageSize,
					ConnectionErrors = new Progress<Exception> (ex => reader.Status = "Reconnecting: " + ex.Message)
				};
				worker = account.RunAsync (options, stop.Token);
			}
			try {
				await reader.RunAsync (worker, stop.Token);
			} finally {
				reader.LogStartupTiming (offline);
				stop.Cancel ();
				if (worker != null) {
					try {
						await worker;
					} catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
				}
			}
			return 0;
		} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			return 0;
		} catch (Exception ex) {
			Console.Error.WriteLine (Plain (ex.Message));
			return 1;
		} finally {
			Console.CancelKeyPress -= cancel;
		}
	}
}

sealed class Reader (OfflineImapAccount account, Stopwatch startup, long openMs, long journalMs)
{
	enum Screen { Folders, Index, Results, Body, Attachments }

	Screen screen = Screen.Index;
	OfflineImapFolder[] folders = [];
	OfflineImapMessageSummary[] messages = [];
	Guid? folderKey;
	OfflineImapSearchIndex? results;
	Task<OfflineImapSearchIndex>? scanning;
	CancellationTokenSource? searchStop;
	System.Collections.Concurrent.ConcurrentQueue<(OfflineImapSearchIndex? Baseline, int Examined, IReadOnlyList<Guid> Hits, int Unknown)> updates = new ();
	bool completing;
	volatile bool pauseRequested;
	readonly List<Guid> partialHits = [];
	IReadOnlyList<Guid> Hits => results?.Matches ?? partialHits;
	readonly Dictionary<Guid, string> resultTitles = [];
	int examined, undecided;
	int resultRow;
	bool online;
	int folderRow, row, line;
	string[] body = [];
	(BodyPart Part, string Name)[] attachments = [];
	int attachmentRow;
	Guid openedKey;
	string subject = "";
	long? firstRowMs, firstPageMs;
	long folderMs, indexMs, drawMs;
	public volatile string Status = "";

	static int Width => Console.IsOutputRedirected ? 80 : Math.Max (20, Console.WindowWidth - 1);
	static int Rows => Console.IsOutputRedirected ? 18 : Math.Max (1, Console.WindowHeight - 5);
	static int PageSize => Math.Max (Program.FirstPageSize, Rows);

	public void LogStartupTiming (bool offline)
	{
		string first = firstRowMs.HasValue ? $"{firstRowMs} ms" : "not reached";
		string page = firstPageMs.HasValue ? $"{firstPageMs} ms" : "not reached";
		Console.Error.WriteLine ($"Inbox startup ({(offline ? "offline" : "online")}): first row: {first}; {Program.FirstPageSize} navigable messages: {page}.");
		if (offline && firstRowMs.HasValue)
			Console.Error.WriteLine ($"Offline startup (ms): open={openMs} journal={journalMs} folders={folderMs} index={indexMs} draw={drawMs}");
	}

	void LoadIndex ()
	{
		var key = messages.ElementAtOrDefault (row)?.Key;
		messages = folderKey.HasValue ? ReadPage (key, key.HasValue ? -row : 0) : [];
		row = Math.Max (0, Array.FindIndex (messages, m => m.Key == key));
	}

	OfflineImapMessageSummary[] ReadPage (Guid? anchor, int offset)
	{
		return account.GetSummaries (folderKey!.Value, offset, PageSize,
			SortOrder.Descending, anchor).ToArray ();
	}

	void MoveIndex (int delta, bool online)
	{
		if (messages.Length == 0)
			return;

		int target = row + delta;
		var previous = messages;
		if (target >= 0 && target < messages.Length) {
			row = target;
		} else if (target < 0) {
			var first = messages[0];
			messages = ReadPage (first.Key, 1 - PageSize);
			row = Math.Max (0, Array.FindIndex (messages, m => m.Key == first.Key) - 1);
		} else {
			var next = ReadPage (messages[messages.Length - 1].Key, 1);
			if (next.Length == 0) {
				row = messages.Length - 1;
			} else {
				row = Math.Min (target - messages.Length, next.Length - 1);
				messages = next;
			}
		}

		if (online && messages != previous && folderKey.HasValue)
			account.RequestSummaryPage (folderKey.Value, messages.Where (m => m.UniqueId.IsValid && m.UniqueId.Validity != 0).Select (m => m.UniqueId).ToArray ());
	}

	void Refresh ()
	{
		var start = startup.ElapsedMilliseconds;
		var highlighted = folders.ElementAtOrDefault (folderRow)?.Key;
		folders = account.GetFolders ().Where (f => (f.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0)
			.OrderBy (f => f.FullName, StringComparer.OrdinalIgnoreCase).ToArray ();
		if (!folders.Any (f => f.Key == folderKey)) {
			if (searchStop != null) {
				searchStop.Cancel ();
				screen = Screen.Index;
			}
			results = null;
			folderKey = (folders.FirstOrDefault (f => f.FullName.Equals ("INBOX", StringComparison.OrdinalIgnoreCase)) ?? folders.FirstOrDefault ())?.Key;
		}
		folderRow = Math.Max (0, Array.FindIndex (folders, f => f.Key == (highlighted ?? folderKey)));
		var loaded = startup.ElapsedMilliseconds;
		if (screen == Screen.Index || screen == Screen.Folders)
			LoadIndex ();
		if (!firstRowMs.HasValue) {
			folderMs = loaded - start;
			indexMs = startup.ElapsedMilliseconds - loaded;
		}
	}

	static void Write (string value)
	{
		var text = Program.Plain (value);
		Console.WriteLine (text[..Math.Min (text.Length, Width)]);
	}

	void Draw ()
	{
		var startDraw = startup.ElapsedMilliseconds;
		if (!Console.IsOutputRedirected)
			Console.Clear ();
		var folder = folders.FirstOrDefault (f => f.Key == folderKey);
		Write ("MailKit | " + (screen is Screen.Body or Screen.Attachments ? subject : screen == Screen.Folders ? "Folders" : folder?.FullName ?? "Message index"));
		var completionKeys = completing ? "p pause   " : online && results?.UnknownCount > 0 ? "c complete/resume   " : "";
		Write (screen == Screen.Attachments ? "j/k select   s save selected attachment   q back" : screen == Screen.Body ? $"j/k scroll   Space page   a attachments ({attachments.Length})   q back" : screen == Screen.Results ? $"j/k move   Enter open   {completionKeys}q back" : "j/k move   Enter open   / search   f folders   q back/quit");
		if (screen == Screen.Results)
			Write ($"Search: {Hits.Count} matches, {undecided} undecided; {examined} examined{(scanning != null ? " (working)" : "")}");
		int position = screen == Screen.Body ? line : screen == Screen.Attachments ? attachmentRow : screen == Screen.Results ? resultRow : screen == Screen.Index ? row : folderRow;
		int start = screen == Screen.Body ? line : position / Rows * Rows;
		int count = screen == Screen.Body ? body.Length : screen == Screen.Attachments ? attachments.Length : screen == Screen.Results ? Hits.Count : screen == Screen.Index ? messages.Length : folders.Length;
		for (int i = start; i < Math.Min (count, start + Rows); i++) {
			var marker = i == position ? "> " : "  ";
			if (screen == Screen.Body)
				Write (body[i]);
			else if (screen == Screen.Attachments)
				Write ($"{marker}{attachments[i].Part.PartSpecifier}: {attachments[i].Name}");
			else if (screen == Screen.Folders)
				Write (marker + folders[i].FullName);
			else if (screen == Screen.Results) {
				var key = Hits[i];
				if (!resultTitles.TryGetValue (key, out var title)) {
					if (resultTitles.Count >= 2 * PageSize)
						resultTitles.Clear ();
					var item = account.GetCachedMembership (key);
					title = item?.Envelope != null && Envelope.TryParse (item.Envelope, out var env) ? env?.Subject : null;
					resultTitles[key] = title ??= "(no subject)";
				}
				Write (marker + title);
			}
			else {
				var m = messages[i];
				var from = Program.Plain (m.Envelope?.From?.ToString () ?? "");
				var preview = string.IsNullOrEmpty (m.PreviewText) ? "" : "  " + m.PreviewText;
				Write ($"{marker}{(m.Flags.GetValueOrDefault ().HasFlag (MessageFlags.Seen) ? " " : "*")} {m.InternalDate:MMM dd}  {from[..Math.Min (22, from.Length)],-22}  {m.Envelope?.Subject ?? "(no subject)"}{preview}");
			}
		}
		if (count == 0 && screen != Screen.Results)
			Write ("Nothing cached here yet.");
		Write (Status);
		if (startup.IsRunning && screen == Screen.Index && count > 0 && string.Equals (folder?.FullName, "INBOX", StringComparison.OrdinalIgnoreCase)) {
			var elapsed = startup.ElapsedMilliseconds;
			if (!firstRowMs.HasValue)
				drawMs = elapsed - startDraw;
			firstRowMs ??= elapsed;
			if (count >= Program.FirstPageSize) {
				firstPageMs = elapsed;
				startup.Stop ();
			}
		}
	}

	async Task OpenAsync (OfflineImapMessageSummary message, CancellationToken token)
	{
		openedKey = message.Key;
		subject = message.Envelope?.Subject ?? "(no subject)";
		attachments = message.Body == null ? [] : ReaderParts.ListAttachments (message.Body).ToArray ();
		attachmentRow = line = 0;
		screen = Screen.Body;
		try {
			var text = await ReaderParts.ReadTextAsync (account, message, token);
			int width = Width;
			var lines = new List<string> ();
			foreach (var part in text.ReplaceLineEndings ("\n").Split ('\n')) {
				var clean = Program.Plain (part);
				if (clean.Length == 0)
					lines.Add ("");
				for (int i = 0; i < clean.Length; i += width)
					lines.Add (clean.Substring (i, Math.Min (width, clean.Length - i)));
			}
			body = lines.ToArray ();
		} catch (Exception ex) when (ex is InvalidOperationException or MessageNotFoundException or IOException or InvalidDataException) {
			body = [ex.Message];
		}
	}

	async Task SaveAttachmentAsync (CancellationToken token)
	{
		Console.Write ("Save to path (blank to cancel): ");
		var path = await Console.In.ReadLineAsync (token);
		if (string.IsNullOrWhiteSpace (path))
			return;
		try {
			await ReaderParts.SaveAsync (account, openedKey, attachments[attachmentRow].Part, path, token);
			Status = "Saved: " + path;
		} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or MessageNotFoundException or InvalidDataException) {
			Status = ex.Message;
		}
	}

	public async Task RunAsync (Task? worker, CancellationToken token)
	{
		try {
			await RunScreensAsync (worker, token);
		} finally {
			await CloseSearchAsync ();
		}
	}

	async Task CloseSearchAsync ()
	{
		searchStop?.Cancel ();
		await FinishSearchAsync ();
		searchStop?.Dispose ();
		searchStop = null;
		results = null;
		partialHits.Clear ();
		updates = new ();
		resultTitles.Clear ();
		examined = undecided = resultRow = 0;
	}

	void RestoreSearchSelection (Guid selected)
	{
		if (resultRow < Hits.Count && Hits[resultRow] == selected)
			return;
		resultRow = selected == Guid.Empty ? 0 : Hits.TakeWhile (k => k != selected).Count ();
		if (resultRow == Hits.Count)
			resultRow = 0;
	}

	void StartCompletion (OfflineImapSearchIndex index)
	{
		var queue = updates;
		bool first = true;
		completing = true;
		pauseRequested = false;
		Status = "Completing search on server.";
		scanning = account.CompleteSearchAsync (index, (baseline, hits, remaining) => {
			queue.Enqueue ((first ? baseline : null, baseline.Examined, hits, remaining));
			first = false;
			return !pauseRequested;
		}, searchStop!.Token);
	}

	async Task FinishSearchAsync ()
	{
		if (scanning == null)
			return;
		try {
			var selected = Hits.Count > resultRow ? Hits[resultRow] : Guid.Empty;
			results = await scanning;
			examined = results.Examined;
			undecided = results.UnknownCount;
			if (completing)
				Status = pauseRequested && undecided > 0 ? "Search paused. Press c to resume." : "Server search finished.";
			RestoreSearchSelection (selected);
			partialHits.Clear ();
			updates.Clear ();
			resultTitles.Clear ();
		} catch (OperationCanceledException) when (searchStop!.IsCancellationRequested) {
		} catch (Exception ex) when (ex is IOException or InvalidOperationException or ImapCommandException or NotSupportedException or KeyNotFoundException or FormatException) {
			if (completing) {
				results = null;
				partialHits.Clear ();
				updates.Clear ();
				examined = undecided = resultRow = 0;
			}
			Status = ex.Message;
		} finally {
			completing = false;
			scanning = null;
		}
	}

	async Task RunScreensAsync (Task? worker, CancellationToken token)
	{
		online = worker != null;
		Status = worker == null ? "Offline | cached mail only" : "Read-only | synchronizing";
		long revision = -1;
		string? shown = null;
		bool redraw = true;
		Task<int>? input = null;
		while (!token.IsCancellationRequested) {
			if (worker?.IsCompleted == true)
				await worker;
			long current = account.Revision;
			if (current != revision) {
				Refresh ();
				if (searchStop?.IsCancellationRequested == true)
					await CloseSearchAsync ();
				revision = current;
				redraw = true;
			}
			while (updates.TryDequeue (out var update)) {
				if (update.Baseline != null) {
					var selected = Hits.Count > resultRow ? Hits[resultRow] : Guid.Empty;
					results = null;
					partialHits.Clear ();
					partialHits.AddRange (update.Baseline.Matches);
					RestoreSearchSelection (selected);
				}
				examined = update.Examined;
				undecided = update.Unknown;
				partialHits.AddRange (update.Hits);
				redraw = true;
			}
			if (scanning?.IsCompleted == true) {
				await FinishSearchAsync ();
				redraw = true;
			}
			if (redraw || shown != Status) {
				shown = Status;
				Draw ();
				redraw = false;
			}
			if (Console.IsInputRedirected)
				input ??= Task.Run (Console.Read, token);
			if (input != null ? !input.IsCompleted : !Console.KeyAvailable) {
				await Task.Delay (100, token);
				continue;
			}
			int key = input != null ? await input : Console.ReadKey (true).KeyChar;
			input = null;
			if (key == -1)
				break;
			redraw = true;
			switch (key) {
			case '/' when screen == Screen.Index && folderKey.HasValue:
				Console.Write ("Search subject or text (blank to cancel): ");
				var text = await Console.In.ReadLineAsync (token);
				if (!string.IsNullOrWhiteSpace (text)) {
					var query = SearchQuery.SubjectContains (text).Or (SearchQuery.MessageContains (text));
					var folder = folderKey.Value;
					searchStop = CancellationTokenSource.CreateLinkedTokenSource (token);
					var stop = searchStop.Token;
					scanning = Task.Run (() => account.SearchIndex (folder, query, (n, keys, u) => updates.Enqueue ((null, n, keys, u)), stop), stop);
					resultRow = 0;
					screen = Screen.Results;
				}
				break;
			case 'c' when screen == Screen.Results && online && scanning == null && results?.UnknownCount > 0:
				StartCompletion (results);
				break;
			case 'p' when screen == Screen.Results && completing:
				pauseRequested = true;
				Status = "Pausing after the current SEARCH batch.";
				break;
			case 'q': case 27:
				if (screen == Screen.Attachments) {
					screen = Screen.Body;
					break;
				}
				if (screen == Screen.Index)
					return;
				if (screen == Screen.Body && searchStop != null) {
					screen = Screen.Results;
					break;
				}
				await CloseSearchAsync ();
				screen = Screen.Index;
				LoadIndex ();
				break;
			case 'f':
				startup.Stop ();
				await CloseSearchAsync ();
				screen = Screen.Folders;
				break;
			case 'a' when screen == Screen.Body:
				screen = Screen.Attachments;
				break;
			case 's' when screen == Screen.Attachments && attachments.Length > 0:
				await SaveAttachmentAsync (token);
				break;
			case 'j': case 'k': case ' ':
				int delta = key == 'k' ? -1 : key == ' ' ? Rows : 1;
				if (screen == Screen.Body)
					line = Math.Clamp (line + delta, 0, Math.Max (0, body.Length - Rows));
				else if (screen == Screen.Attachments)
					attachmentRow = Math.Clamp (attachmentRow + delta, 0, Math.Max (0, attachments.Length - 1));
				else if (screen == Screen.Folders)
					folderRow = Math.Clamp (folderRow + delta, 0, Math.Max (0, folders.Length - 1));
				else if (screen == Screen.Results)
					resultRow = Math.Clamp (resultRow + delta, 0, Math.Max (0, Hits.Count - 1));
				else
					MoveIndex (delta, worker != null);
				break;
			case '\r': case 'o':
				if (screen == Screen.Folders && folders.Length > 0) {
					folderKey = folders[folderRow].Key;
					account.SetWatchedFolder (folderKey);
					screen = Screen.Index;
					LoadIndex ();
				} else if (screen == Screen.Index && messages.Length > 0) {
					startup.Stop ();
					Write ("Opening message...");
					await OpenAsync (messages[row], token);
				} else if (screen == Screen.Results && Hits.Count > 0) {
					var selected = Hits[resultRow];
					var page = ReadPage (selected, 0);
					if (page.Length > 0 && page[0].Key == selected)
						await OpenAsync (page[0], token);
					else
						Status = "That message is no longer in this folder.";
				}
				break;
			}
		}
	}
}
