//
// NetworkStream.cs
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
using System.Threading;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace MailKit.Net
{
	class NetworkStream : Stream
	{
		SocketAsyncEventArgs? send;
		SocketAsyncEventArgs? recv;
		bool ownsSocket;
		bool connected;

		public NetworkStream (Socket socket, bool ownsSocket)
		{
			send = new SocketAsyncEventArgs ();
			send.Completed += AsyncOperationCompleted;
			send.AcceptSocket = socket;

			recv = new SocketAsyncEventArgs ();
			recv.Completed += AsyncOperationCompleted;
			recv.AcceptSocket = socket;

			this.ownsSocket = ownsSocket;
			connected = socket.Connected;
			Socket = socket;
		}

		public Socket Socket {
			get; private set;
		}

		public bool DataAvailable {
			get { return connected && Socket.Available > 0; }
		}

		public override bool CanRead {
			get { return connected; }
		}

		public override bool CanWrite {
			get { return connected; }
		}

		public override bool CanSeek {
			get { return false; }
		}

		public override bool CanTimeout {
			get { return connected; }
		}

		public override long Length {
			get { throw new NotSupportedException (); }
		}

		public override long Position {
			get { throw new NotSupportedException (); }
			set { throw new NotSupportedException (); }
		}

		public override int ReadTimeout {
			get {
				int timeout = Socket.ReceiveTimeout;

				return timeout == 0 ? Timeout.Infinite : timeout;
			}
			set {
				if (value <= 0 && value != Timeout.Infinite)
					throw new ArgumentOutOfRangeException (nameof (value));

				Socket.ReceiveTimeout = value;
			}
		}

		public override int WriteTimeout {
			get {
				int timeout = Socket.SendTimeout;

				return timeout == 0 ? Timeout.Infinite : timeout;
			}
			set {
				if (value <= 0 && value != Timeout.Infinite)
					throw new ArgumentOutOfRangeException (nameof (value));

				Socket.SendTimeout = value;
			}
		}

		static void AsyncOperationCompleted (object? sender, SocketAsyncEventArgs args)
		{
			var tcs = (TaskCompletionSource<bool>) args.UserToken!;

			if (args.SocketError == SocketError.Success) {
				tcs.TrySetResult (true);
				return;
			}

			tcs.TrySetException (new SocketException ((int) args.SocketError));
		}

		void Cleanup ()
		{
			// A forced disconnect can also send the blocked reader through cleanup.
			// SocketAsyncEventArgs defers disposal during I/O; leave its completion handler attached.
			Interlocked.Exchange (ref send, null)?.Dispose ();
			Interlocked.Exchange (ref recv, null)?.Dispose ();
		}

		void Disconnect ()
		{
			try {
				Socket.Disconnect (false);
				Socket.Dispose ();
			} catch {
				return;
			} finally {
				connected = false;
				Cleanup ();
			}
		}

		public override int Read (byte[] buffer, int offset, int count)
		{
			try {
				return Socket.Receive (buffer, offset, count, SocketFlags.None);
			} catch (SocketException ex) {
				throw new IOException (ex.Message, ex);
			}
		}

		public override async Task<int> ReadAsync (byte[] buffer, int offset, int count, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var args = Volatile.Read (ref recv) ?? throw new ObjectDisposedException (nameof (NetworkStream));
			var tcs = new TaskCompletionSource<bool> ();

			// Capture the ReadTimeout so even if we get an exception and disconnect the socket, we still have it.
			int readTimeout = ReadTimeout;

			using (var timeout = new CancellationTokenSource (readTimeout)) {
				using (var linked = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken, timeout.Token)) {
					using (var registration = linked.Token.Register (() => tcs.TrySetCanceled (), false)) {
						args.SetBuffer (buffer, offset, count);
						args.UserToken = tcs;

						if (!Socket.ReceiveAsync (args))
							AsyncOperationCompleted (null, args);

						try {
							await tcs.Task.ConfigureAwait (false);
							return args.BytesTransferred;
						} catch (OperationCanceledException ex) {
							Disconnect ();
							if (timeout.IsCancellationRequested)
								throw new TimeoutException ($"Operation timed out after {readTimeout} milliseconds", ex);
							throw;
						} catch (Exception ex) {
							Disconnect ();
							if (ex is SocketException)
								throw new IOException (ex.Message, ex);
							throw;
						}
					}
				}
			}
		}

		public override void Write (byte[] buffer, int offset, int count)
		{
			try {
				Socket.Send (buffer, offset, count, SocketFlags.None);
			} catch (SocketException ex) {
				throw new IOException (ex.Message, ex);
			}
		}

		public override async Task WriteAsync (byte[] buffer, int offset, int count, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var args = Volatile.Read (ref send) ?? throw new ObjectDisposedException (nameof (NetworkStream));
			var tcs = new TaskCompletionSource<bool> ();

			// Capture the WriteTimeout so even if we get an exception and disconnect the socket, we still have it.
			int writeTimeout = WriteTimeout;

			using (var timeout = new CancellationTokenSource (writeTimeout)) {
				using (var linked = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken, timeout.Token)) {
					using (var registration = linked.Token.Register (() => tcs.TrySetCanceled (), false)) {
						args.SetBuffer (buffer, offset, count);
						args.UserToken = tcs;

						if (!Socket.SendAsync (args))
							AsyncOperationCompleted (null, args);

						try {
							await tcs.Task.ConfigureAwait (false);
						} catch (OperationCanceledException ex) {
							Disconnect ();
							if (timeout.IsCancellationRequested)
								throw new TimeoutException ($"Operation timed out after {writeTimeout} milliseconds", ex);
							throw;
						} catch (Exception ex) {
							Disconnect ();
							if (ex is SocketException)
								throw new IOException (ex.Message, ex);
							throw;
						}
					}
				}
			}
		}

		public override void Flush ()
		{
		}

		public override Task FlushAsync (CancellationToken cancellationToken)
		{
			return Task.CompletedTask;
		}

		public override long Seek (long offset, SeekOrigin origin)
		{
			throw new NotSupportedException ();
		}

		public override void SetLength (long value)
		{
			throw new NotSupportedException ();
		}

		public static NetworkStream? Get (Stream stream)
		{
#if NET8_0_OR_GREATER
			if (stream is CompressedStream compressed)
				stream = compressed.InnerStream;
#endif

			if (stream is ExtendedSslStream ssl)
				stream = ssl.InnerStream;

			return stream as NetworkStream;
		}

		public void Poll (SelectMode mode, CancellationToken cancellationToken)
		{
			if (!cancellationToken.CanBeCanceled)
				return;

			do {
				cancellationToken.ThrowIfCancellationRequested ();
				// wait 1/4 second and then re-check for cancellation
			} while (!Socket.Poll (250000, mode));

			cancellationToken.ThrowIfCancellationRequested ();
		}

		protected override void Dispose (bool disposing)
		{
			if (disposing) {
				if (ownsSocket && connected) {
					ownsSocket = false;
					Disconnect ();
				} else {
					Cleanup ();
				}
			}

			base.Dispose (disposing);
		}
	}
}
