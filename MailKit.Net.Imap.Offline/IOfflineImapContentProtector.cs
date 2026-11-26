//
// IOfflineImapContentProtector.cs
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

using System.IO;

namespace MailKit.Net.Imap.Offline {
	/// <summary>
	/// Optional application-owned protection of message files. Use the same keys on reopen.
	/// This hook does not encrypt the separate mailbox metadata and journal.
	/// </summary>
	/// <remarks>
	/// Protection applies only to cached MIME content. The metadata store must provide its own
	/// protection if required.
	/// </remarks>
	public interface IOfflineImapContentProtector
	{
		/// <summary>
		/// Protect the input into the output without closing either stream.
		/// </summary>
		/// <remarks>
		/// Leave both streams open so the caller can finish publishing the protected file.
		/// </remarks>
		/// <param name="input">The readable source stream.</param>
		/// <param name="output">The writable destination for the protected content.</param>
		void Protect (Stream input, Stream output);

		/// <summary>
		/// Return a readable plaintext stream which takes ownership of the supplied file stream.
		/// </summary>
		/// <remarks>
		/// Disposing the returned stream must also dispose the underlying input stream.
		/// </remarks>
		/// <param name="input">The readable source stream.</param>
		/// <returns>A readable plaintext stream that owns the input stream.</returns>
		Stream OpenRead (Stream input);
	}
}
