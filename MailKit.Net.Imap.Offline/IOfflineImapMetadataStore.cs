//
// IOfflineImapMetadataStore.cs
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

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// Persists the server baseline and ordered operation journal for a single account.
	/// Implementations must isolate accounts and atomically replace the previous state on Save.
	/// </summary>
	/// <remarks>
	/// Each store belongs to one account. A failed save must leave the previous checkpoint and
	/// journal intact.
	/// </remarks>
	public interface IOfflineImapMetadataStore : IDisposable
	{
		/// <summary>
		/// Read the last committed state, or an empty state for a new account.
		/// </summary>
		/// <remarks>
		/// Return an empty state for a new account. Otherwise include pending operations in their
		/// original replay order.
		/// </remarks>
		/// <returns>The last committed account state, or an empty state for a new account.</returns>
		OfflineImapState Load ();

		/// <summary>
		/// Durably commit the state before returning. Do not retain or modify it.
		/// </summary>
		/// <remarks>
		/// Commit the server checkpoint and pending operations together so neither can advance
		/// independently after a restart.
		/// </remarks>
		/// <param name="state">The server baseline and ordered journal to commit atomically.</param>
		void Save (OfflineImapState state);
	}
}
