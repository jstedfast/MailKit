//
// OfflineImapSyncOptions.cs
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
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

using MailKit.Search;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// Policies used by an application's background synchronization loop.
	/// </summary>
	/// <remarks>
	/// The application supplies authentication and chooses which message bodies the worker
	/// should download.
	/// </remarks>
	public sealed class OfflineImapSyncOptions
	{
		/// <summary>
		/// Create a new authenticated connection to the account, transferring ownership to the worker.
		/// </summary>
		/// <remarks>
		/// The factory must authenticate the same account each time it reconnects. The worker
		/// disposes the returned client.
		/// </remarks>
		/// <value>The factory that supplies an authenticated IMAP client to the worker.</value>
		public Func<CancellationToken, Task<ImapClient>> ConnectAsync { get; }

		/// <summary>
		/// Time between reconciliations.
		/// </summary>
		/// <remarks>
		/// Periodic reconciliation also discovers changes outside the watched folder.
		/// </remarks>
		/// <value>The interval between reconciliations. The default is two minutes.</value>
		public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes (2);

		/// <summary>
		/// Monitor the watched folder with IDLE when advertised.
		/// </summary>
		/// <remarks>
		/// When the server does not advertise IDLE, the worker uses periodic reconciliation
		/// instead.
		/// </remarks>
		/// <value><see langword="true"/> to use IDLE when available; otherwise, <see langword="false"/> to poll.</value>
		public bool UseIdle { get; set; } = true;

		/// <summary>
		/// Get or set the sort criteria for the watched folder's first page.
		/// </summary>
		/// <remarks>
		/// Set this before starting the worker to publish the first page before filling
		/// the watched folder and synchronizing other folders.
		/// </remarks>
		/// <value>The sort criteria, or <see langword="null"/> to skip the separate page fetch.</value>
		public IList<OrderBy>? FirstPageOrder { get; set; }

		/// <summary>
		/// Get or set the maximum number of summaries to fetch for the first page.
		/// </summary>
		/// <remarks>
		/// This applies when a first-page sort order is supplied.
		/// </remarks>
		/// <value>The page size. The default is 50 messages.</value>
		public int FirstPageSize { get; set; } = 50;

		/// <summary>
		/// Maximum time between reconnection attempts after a transport failure.
		/// </summary>
		/// <remarks>
		/// The reconnect delay grows after repeated transport failures but does not exceed this
		/// interval.
		/// </remarks>
		/// <value>The maximum delay between reconnection attempts. The default is five minutes.</value>
		public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes (5);

		/// <summary>
		/// Report a transport failure before attempting to reconnect.
		/// </summary>
		/// <remarks>
		/// Use this callback to report transport failures while the worker waits to reconnect.
		/// </remarks>
		/// <value>The receiver for transport errors, or <see langword="null"/> to omit error notifications.</value>
		public IProgress<Exception>? ConnectionErrors { get; set; }

		/// <summary>
		/// Initialize a worker policy for one remote account.
		/// </summary>
		/// <remarks>
		/// The connection factory is invoked by the worker when it needs a new session.
		/// </remarks>
		/// <param name="connectAsync">The factory that supplies a connected and authenticated client to the worker.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="connectAsync"/> is <see langword="null"/>.
		/// </exception>
		public OfflineImapSyncOptions (Func<CancellationToken, Task<ImapClient>> connectAsync)
		{
			ConnectAsync = connectAsync ?? throw new ArgumentNullException (nameof (connectAsync));
		}
	}
}
