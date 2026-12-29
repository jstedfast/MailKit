//
// AsyncSmtpClient.cs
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
using System.Net;
using System.Text;
using System.Threading;
using System.Diagnostics;
using System.Net.Sockets;
using System.Net.Security;
using System.Globalization;
using System.Threading.Tasks;
using System.Collections.Generic;

using MimeKit;
using MimeKit.IO;

using MailKit.Security;

namespace MailKit.Net.Smtp
{
	public partial class SmtpClient
	{
		async Task QueueCommandAsync (SmtpCommand type, string command, CancellationToken cancellationToken)
		{
			await Stream!.QueueCommandAsync (command, cancellationToken).ConfigureAwait (false);
			queued.Add (type);
		}

		async Task<QueueResults> FlushCommandQueueAsync (SendState state, CancellationToken cancellationToken)
		{
			try {
				// Note: Queued commands are buffered by the stream
				await Stream!.FlushAsync (cancellationToken).ConfigureAwait (false);
			} catch {
				queued.Clear ();
				throw;
			}

			var responses = new List<SmtpResponse> (queued.Count);
			Exception? rex = null;

			// Note: We need to read all responses from the server before we can process
			// them in case any of them have any errors so that we can RSET the state.
			try {
				for (int i = 0; i < queued.Count; i++) {
					var response = await Stream.ReadResponseAsync (queued[i], cancellationToken).ConfigureAwait (false);
					responses.Add (response);
				}
			} catch (Exception ex) {
				// Note: Most likely this exception is due to an unexpected disconnect.
				// Usually, before an SMTP server disconnects the client, it will send an
				// error code response that will be more useful to the user than an error
				// stating that the server has unexpected disconnected. Save this exception
				// in case the server didn't give us a response with an error code.
				rex = ex;
			}

			return ParseCommandQueueResponses (state, responses, rex);
		}

		async Task<SmtpResponse> SendCommandInternalAsync (SmtpCommand command, string commandText, CancellationToken cancellationToken)
		{
			try {
				return await Stream!.SendCommandAsync (command, commandText, cancellationToken).ConfigureAwait (false);
			} catch {
				Disconnect (uri!.Host, uri.Port, GetSecureSocketOptions (uri), false);
				throw;
			}
		}

		/// <summary>
		/// Asynchronously send a custom command to the SMTP server.
		/// </summary>
		/// <remarks>
		/// <para>Asynchronously sends a custom command to the SMTP server.</para>
		/// <note type="note">The command string should not include the terminating <c>\r\n</c> sequence.</note>
		/// </remarks>
		/// <returns>The command response.</returns>
		/// <param name="command">The command.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="command"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="SmtpClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="SmtpClient"/> is not connected.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation has been canceled.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="SmtpProtocolException">
		/// An SMTP protocol exception occurred.
		/// </exception>
		protected Task<SmtpResponse> SendCommandAsync (string command, CancellationToken cancellationToken = default)
		{
			if (command == null)
				throw new ArgumentNullException (nameof (command));

			CheckDisposed ();

			if (!IsConnected)
				throw new ServiceNotConnectedException ("The SmtpClient must be connected before you can send commands.");

			if (!command.EndsWith ("\r\n", StringComparison.Ordinal))
				command += "\r\n";

			return SendCommandInternalAsync (SmtpCommand.Custom, command, cancellationToken);
		}

		Task<SmtpResponse> SendEhloAsync (bool connecting, SmtpCommand command, CancellationToken cancellationToken)
		{
			var commandText = CreateEhloCommand (command == SmtpCommand.Ehlo ? "EHLO" : "HELO");

			if (connecting)
				return Stream!.SendCommandAsync (command, commandText, cancellationToken);

			return SendCommandInternalAsync (command, commandText, cancellationToken);
		}

		async Task EhloAsync (EhloState state, CancellationToken cancellationToken)
		{
			ResetCapabilities ();

			var response = await SendEhloAsync (state != EhloState.Auth, SmtpCommand.Ehlo, cancellationToken).ConfigureAwait (false);

			if (ProcessEhloResponse (state, response))
				return;

			response = await SendEhloAsync (true, SmtpCommand.Helo, cancellationToken).ConfigureAwait (false);

			if (response.StatusCode != SmtpStatusCode.Ok)
				throw new SmtpCommandException (SmtpErrorCode.UnexpectedStatusCode, SmtpCommand.Helo, response);
		}

		/// <summary>
		/// Asynchronously authenticate using the specified SASL mechanism.
		/// </summary>
		/// <remarks>
		/// <para>Authenticates using the specified SASL mechanism.</para>
		/// <para>For a list of available SASL authentication mechanisms supported by the server,
		/// check the <see cref="AuthenticationMechanisms"/> property after the service has been
		/// connected.</para>
		/// </remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="mechanism">The SASL mechanism.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="mechanism"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="SmtpClient"/> is not connected.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The <see cref="SmtpClient"/> is already authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The SMTP server does not support authentication.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="MailKit.Security.AuthenticationException">
		/// Authentication using the supplied credentials has failed.
		/// </exception>
		/// <exception cref="MailKit.Security.SaslException">
		/// A SASL authentication error occurred.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="SmtpCommandException">
		/// The SMTP command failed.
		/// </exception>
		/// <exception cref="SmtpProtocolException">
		/// An SMTP protocol error occurred.
		/// </exception>
		public override async Task AuthenticateAsync (SaslMechanism mechanism, CancellationToken cancellationToken = default)
		{
			ValidateArguments (mechanism);

			cancellationToken.ThrowIfCancellationRequested ();

			using var operation = StartNetworkOperation (NetworkOperationKind.Authenticate);

			try {
				SaslException? saslException = null;
				SmtpResponse response;
				string challenge;
				string command;

				// send an initial challenge if the mechanism supports it
				if (mechanism.SupportsInitialResponse) {
					challenge = await mechanism.ChallengeAsync (null, cancellationToken).ConfigureAwait (false);
					command = string.Format ("AUTH {0} {1}\r\n", mechanism.MechanismName, challenge);
				} else {
					command = string.Format ("AUTH {0}\r\n", mechanism.MechanismName);
				}

				detector.IsAuthenticating = true;

				try {
					response = await SendCommandInternalAsync (SmtpCommand.Auth, command, cancellationToken).ConfigureAwait (false);

					if (response.StatusCode == SmtpStatusCode.AuthenticationMechanismTooWeak)
						throw new AuthenticationException (response.ResponseText);

					try {
						while (response.StatusCode == SmtpStatusCode.AuthenticationChallenge) {
							challenge = await mechanism.ChallengeAsync (response.ResponseText, cancellationToken).ConfigureAwait (false);
							response = await SendCommandInternalAsync (SmtpCommand.Auth, challenge + "\r\n", cancellationToken).ConfigureAwait (false);
						}

						saslException = null;
					} catch (OperationCanceledException) when (IsConnected) {
						Disconnect (uri.Host, uri.Port, GetSecureSocketOptions (uri), false);
						throw;
					} catch (SaslException ex) {
						// reset the authentication state
						response = await SendCommandInternalAsync (SmtpCommand.Auth, "\r\n", cancellationToken).ConfigureAwait (false);
						saslException = ex;
					}
				} finally {
					detector.IsAuthenticating = false;
				}

				if (response.StatusCode == SmtpStatusCode.AuthenticationSuccessful) {
					mechanism.CheckAuthentication (saslException);

					if (mechanism.NegotiatedSecurityLayer)
						await EhloAsync (EhloState.Auth, cancellationToken).ConfigureAwait (false);
					authenticated = true;
					OnAuthenticated (response.ResponseText);
					return;
				}

				var message = string.Format (CultureInfo.InvariantCulture, "{0}: {1}", (int) response.StatusCode, response.ResponseText);

				if (saslException != null)
					throw new AuthenticationException (message, saslException);

				throw new AuthenticationException (message);
			} catch (Exception ex) {
				operation.SetError (ex);
				throw;
			}
		}

		/// <summary>
		/// Asynchronously authenticate using the supplied credentials.
		/// </summary>
		/// <remarks>
		/// <para>Asynchronously authenticates using the supplied credentials.</para>
		/// <para>If the SMTP server supports authentication, then the SASL mechanisms
		/// that both the client and server support (not including any OAUTH mechanisms)
		/// are tried in order of greatest security to weakest security. Once a SASL
		/// authentication mechanism is found that both client and server support, the
		/// credentials are used to authenticate.</para>
		/// <para>If, on the other hand, authentication is not supported by the SMTP
		/// server, then this method will throw <see cref="System.NotSupportedException"/>.
		/// The <see cref="Capabilities"/> property can be checked for the
		/// <see cref="SmtpCapability.Authentication"/> flag to make sure the
		/// SMTP server supports authentication before calling this method.</para>
		/// <note type="tip"> To prevent the usage of certain authentication mechanisms,
		/// simply remove them from the <see cref="AuthenticationMechanisms"/> hash set
		/// before calling this method.</note>
		/// </remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="encoding">The text encoding to use for the user's credentials.</param>
		/// <param name="credentials">The user's credentials.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="encoding"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="credentials"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="SmtpClient"/> is not connected.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The <see cref="SmtpClient"/> is already authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The SMTP server does not support authentication.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="MailKit.Security.AuthenticationException">
		/// Authentication using the supplied credentials has failed.
		/// </exception>
		/// <exception cref="MailKit.Security.SaslException">
		/// A SASL authentication error occurred.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="SmtpCommandException">
		/// The SMTP command failed.
		/// </exception>
		/// <exception cref="SmtpProtocolException">
		/// An SMTP protocol error occurred.
		/// </exception>
		public override async Task AuthenticateAsync (Encoding encoding, ICredentials credentials, CancellationToken cancellationToken = default)
		{
			ValidateArguments (encoding, credentials);

			using var operation = StartNetworkOperation (NetworkOperationKind.Authenticate);

			try {
				var saslUri = new Uri ($"smtp://{uri.Host}");
				AuthenticationException? authException = null;
				SaslException? saslException;
				SmtpResponse response;
				SaslMechanism? sasl;
				bool tried = false;
				string challenge;
				string command;

				foreach (var authmech in SaslMechanism.Rank (AuthenticationMechanisms)) {
					var cred = credentials.GetCredential (uri, authmech);

					if (cred == null || !SaslMechanism.TryCreate (authmech, encoding, cred, out sasl))
						continue;

					sasl.ChannelBindingContext = Stream.Stream as IChannelBindingContext;
					sasl.Uri = saslUri;

					tried = true;

					cancellationToken.ThrowIfCancellationRequested ();

					// send an initial challenge if the mechanism supports it
					if (sasl.SupportsInitialResponse) {
						challenge = await sasl.ChallengeAsync (null, cancellationToken).ConfigureAwait (false);
						command = string.Format ("AUTH {0} {1}\r\n", authmech, challenge);
					} else {
						command = string.Format ("AUTH {0}\r\n", authmech);
					}

					detector.IsAuthenticating = true;
					saslException = null;

					try {
						response = await SendCommandInternalAsync (SmtpCommand.Auth, command, cancellationToken).ConfigureAwait (false);

						if (response.StatusCode == SmtpStatusCode.AuthenticationMechanismTooWeak)
							continue;

						try {
							while (!sasl.IsAuthenticated) {
								if (response.StatusCode != SmtpStatusCode.AuthenticationChallenge)
									break;

								challenge = await sasl.ChallengeAsync (response.ResponseText, cancellationToken).ConfigureAwait (false);
								response = await SendCommandInternalAsync (SmtpCommand.Auth, challenge + "\r\n", cancellationToken).ConfigureAwait (false);
							}

							saslException = null;
						} catch (OperationCanceledException) when (IsConnected) {
							Disconnect (uri.Host, uri.Port, GetSecureSocketOptions (uri), false);
							throw;
						} catch (SaslException ex) {
							// reset the authentication state
							response = await SendCommandInternalAsync (SmtpCommand.Auth, "\r\n", cancellationToken).ConfigureAwait (false);
							saslException = ex;
						}
					} finally {
						detector.IsAuthenticating = false;
					}

					if (response.StatusCode == SmtpStatusCode.AuthenticationSuccessful) {
						sasl.CheckAuthentication (saslException);

						if (sasl.NegotiatedSecurityLayer)
							await EhloAsync (EhloState.Auth, cancellationToken).ConfigureAwait (false);
						authenticated = true;
						OnAuthenticated (response.ResponseText);
						return;
					}

					var message = string.Format (CultureInfo.InvariantCulture, "{0}: {1}", (int) response.StatusCode, response.ResponseText);
					Exception inner;

					if (saslException != null)
						inner = new SmtpCommandException (SmtpErrorCode.UnexpectedStatusCode, SmtpCommand.Auth, response, saslException);
					else
						inner = new SmtpCommandException (SmtpErrorCode.UnexpectedStatusCode, SmtpCommand.Auth, response);

					authException = new AuthenticationException (message, inner);
				}

				if (tried)
					throw authException ?? new AuthenticationException ();

				throw new NotSupportedException ("No compatible authentication mechanisms found.");
			} catch (Exception ex) {
				operation.SetError (ex);
				throw;
			}
		}

		async Task SslHandshakeAsync (SslStream ssl, string host, CancellationToken cancellationToken)
		{
#if NET5_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
			await ssl.AuthenticateAsClientAsync (GetSslClientAuthenticationOptions (host, ValidateRemoteCertificate), cancellationToken).ConfigureAwait (false);
#else
			await ssl.AuthenticateAsClientAsync (host, ClientCertificates, SslProtocols, CheckCertificateRevocation).ConfigureAwait (false);
#endif
		}

		async Task PostConnectAsync (Stream stream, string host, int port, SecureSocketOptions options, bool starttls, CancellationToken cancellationToken)
		{
			clientConnectedTimestamp = Stopwatch.GetTimestamp ();

			try {
				ProtocolLogger.LogConnect (uri!);
			} catch {
				stream.Dispose ();
				secure = false;
				throw;
			}

			Stream = new SmtpStream (stream, ProtocolLogger);

			try {
				// read the greeting
				var response = await Stream.ReadResponseAsync (SmtpCommand.Connect, cancellationToken).ConfigureAwait (false);

				if (response.StatusCode != SmtpStatusCode.ServiceReady)
					throw new SmtpCommandException (SmtpErrorCode.UnexpectedStatusCode, SmtpCommand.Connect, response);

				// Send EHLO and get a list of supported extensions
				await EhloAsync (EhloState.Connecting, cancellationToken).ConfigureAwait (false);

				if (options == SecureSocketOptions.StartTls && !capabilities.Contains (SmtpCapability.StartTLS))
					throw new NotSupportedException ("The SMTP server does not support the STARTTLS extension.");

				if (starttls && capabilities.Contains (SmtpCapability.StartTLS)) {
					response = await Stream.SendCommandAsync (SmtpCommand.StartTls, "STARTTLS\r\n", cancellationToken).ConfigureAwait (false);
					if (response.StatusCode != SmtpStatusCode.ServiceReady)
						throw new SmtpCommandException (SmtpErrorCode.UnexpectedStatusCode, SmtpCommand.StartTls, response);

					try {
						var tls = new ExtendedSslStream (stream, false, ValidateRemoteCertificate);
						Stream.SetStream (tls);

						await SslHandshakeAsync (tls, host, cancellationToken).ConfigureAwait (false);
					} catch (Exception ex) {
						throw SslHandshakeException.Create (ref sslValidationInfo, ex, true, "SMTP", host, port, 465, 25, 587);
					}

					secure = true;

					// Send EHLO again and get the new list of supported extensions
					await EhloAsync (EhloState.StartTls, cancellationToken).ConfigureAwait (false);
				}

				connected = true;
			} catch (Exception ex) {
				RecordClientDisconnected (ex);
				Stream.Dispose ();
				secure = false;
				Stream = null;
				throw;
			}

			OnConnected (host, port, options);
		}

		/// <summary>
		/// Asynchronously establish a connection to the specified SMTP or SMTP/S server.
		/// </summary>
		/// <remarks>
		/// <para>Establishes a connection to the specified SMTP or SMTP/S server.</para>
		/// <para>If the <paramref name="port"/> has a value of <c>0</c>, then the
		/// <paramref name="options"/> parameter is used to determine the default port to
		/// connect to. The default port used with <see cref="SecureSocketOptions.SslOnConnect"/>
		/// is <c>465</c>. All other values will use a default port of <c>25</c>.</para>
		/// <para>If the <paramref name="options"/> has a value of
		/// <see cref="SecureSocketOptions.Auto"/>, then the <paramref name="port"/> is used
		/// to determine the default security options. If the <paramref name="port"/> has a value
		/// of <c>465</c>, then the default options used will be
		/// <see cref="SecureSocketOptions.SslOnConnect"/>. All other values will use
		/// <see cref="SecureSocketOptions.StartTlsWhenAvailable"/>.</para>
		/// <para>Once a connection is established, properties such as
		/// <see cref="AuthenticationMechanisms"/> and <see cref="Capabilities"/> will be
		/// populated.</para>
		/// <note type="note">The connection established by any of the
		/// <a href="Overload_MailKit_Net_Smtp_SmtpClient_ConnectAsync.htm">Connect</a>
		/// methods may be re-used if an application wishes to send multiple messages
		/// to the same SMTP server. Since connecting and authenticating can be expensive
		/// operations, re-using a connection can significantly improve performance when
		/// sending a large number of messages to the same SMTP server over a short
		/// period of time.</note>
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\SmtpExamples.cs" region="SendMessage"/>
		/// </example>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="host">The host name to connect to.</param>
		/// <param name="port">The port to connect to. If the specified port is <c>0</c>, then the default port will be used.</param>
		/// <param name="options">The secure socket options to when connecting.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="host"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="port"/> is not between <c>0</c> and <c>65535</c>.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// The <paramref name="host"/> is a zero-length string.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="SmtpClient"/> has been disposed.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The <see cref="SmtpClient"/> is already connected.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <paramref name="options"/> was set to
		/// <see cref="MailKit.Security.SecureSocketOptions.StartTls"/>
		/// and the SMTP server does not support the STARTTLS extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="System.Net.Sockets.SocketException">
		/// A socket error occurred trying to connect to the remote host.
		/// </exception>
		/// <exception cref="SslHandshakeException">
		/// An error occurred during the SSL/TLS negotiations.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="SmtpCommandException">
		/// An SMTP command failed.
		/// </exception>
		/// <exception cref="SmtpProtocolException">
		/// An SMTP protocol error occurred.
		/// </exception>
		public override async Task ConnectAsync (string host, int port = 0, SecureSocketOptions options = SecureSocketOptions.Auto, CancellationToken cancellationToken = default)
		{
			ValidateArguments (host, port);

			capabilities.Clear ();
			AuthenticationMechanisms.Clear ();
			MaxSize = 0;

			ComputeDefaultValues (host, ref port, ref options, out uri, out var starttls);

			using var operation = StartNetworkOperation (NetworkOperationKind.Connect);

			try {
				var stream = await ConnectNetworkAsync (host, port, cancellationToken).ConfigureAwait (false);
				stream.WriteTimeout = timeout;
				stream.ReadTimeout = timeout;

				if (options == SecureSocketOptions.SslOnConnect) {
					var ssl = new ExtendedSslStream (stream, false, ValidateRemoteCertificate);

					try {
						await SslHandshakeAsync (ssl, host, cancellationToken).ConfigureAwait (false);
					} catch (Exception ex) {
						ssl.Dispose ();

						throw SslHandshakeException.Create (ref sslValidationInfo, ex, false, "SMTP", host, port, 465, 25, 587);
					}

					secure = true;
					stream = ssl;
				} else {
					secure = false;
				}

				await PostConnectAsync (stream, host, port, options, starttls, cancellationToken).ConfigureAwait (false);
			} catch (Exception ex) {
				operation.SetError (ex);
				throw;
			}
		}

		/// <summary>
		/// Asynchronously establish a connection to the specified SMTP or SMTP/S server using the provided socket.
		/// </summary>
		/// <remarks>
		/// <para>Establishes a connection to the specified SMTP or SMTP/S server using the provided socket.</para>
		/// <para>If the <paramref name="options"/> has a value of
		/// <see cref="SecureSocketOptions.Auto"/>, then the <paramref name="port"/> is used
		/// to determine the default security options. If the <paramref name="port"/> has a value
		/// of <c>465</c>, then the default options used will be
		/// <see cref="SecureSocketOptions.SslOnConnect"/>. All other values will use
		/// <see cref="SecureSocketOptions.StartTlsWhenAvailable"/>.</para>
		/// <para>Once a connection is established, properties such as
		/// <see cref="AuthenticationMechanisms"/> and <see cref="Capabilities"/> will be
		/// populated.</para>
		/// <note type="info">With the exception of using the <paramref name="port"/> to determine the
		/// default <see cref="SecureSocketOptions"/> to use when the <paramref name="options"/> value
		/// is <see cref="SecureSocketOptions.Auto"/>, the <paramref name="host"/> and
		/// <paramref name="port"/> parameters are only used for logging purposes.</note>
		/// </remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="socket">The socket to use for the connection.</param>
		/// <param name="host">The host name to connect to.</param>
		/// <param name="port">The port to connect to. If the specified port is <c>0</c>, then the default port will be used.</param>
		/// <param name="options">The secure socket options to when connecting.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="socket"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="host"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="port"/> is not between <c>0</c> and <c>65535</c>.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="socket"/> is not connected.</para>
		/// <para>-or-</para>
		/// <para>The <paramref name="host"/> is a zero-length string.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="SmtpClient"/> has been disposed.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The <see cref="SmtpClient"/> is already connected.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <paramref name="options"/> was set to
		/// <see cref="MailKit.Security.SecureSocketOptions.StartTls"/>
		/// and the SMTP server does not support the STARTTLS extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="SslHandshakeException">
		/// An error occurred during the SSL/TLS negotiations.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="SmtpCommandException">
		/// An SMTP command failed.
		/// </exception>
		/// <exception cref="SmtpProtocolException">
		/// An SMTP protocol error occurred.
		/// </exception>
		public override Task ConnectAsync (Socket socket, string host, int port = 0, SecureSocketOptions options = SecureSocketOptions.Auto, CancellationToken cancellationToken = default)
		{
			ValidateArguments (socket, host, port);

			return ConnectAsync (new NetworkStream (socket, true), host, port, options, cancellationToken);
		}

		/// <summary>
		/// Asynchronously establish a connection to the specified SMTP or SMTP/S server using the provided socket.
		/// </summary>
		/// <remarks>
		/// <para>Establishes a connection to the specified SMTP or SMTP/S server using the provided socket.</para>
		/// <para>If the <paramref name="options"/> has a value of
		/// <see cref="SecureSocketOptions.Auto"/>, then the <paramref name="port"/> is used
		/// to determine the default security options. If the <paramref name="port"/> has a value
		/// of <c>465</c>, then the default options used will be
		/// <see cref="SecureSocketOptions.SslOnConnect"/>. All other values will use
		/// <see cref="SecureSocketOptions.StartTlsWhenAvailable"/>.</para>
		/// <para>Once a connection is established, properties such as
		/// <see cref="AuthenticationMechanisms"/> and <see cref="Capabilities"/> will be
		/// populated.</para>
		/// <note type="info">With the exception of using the <paramref name="port"/> to determine the
		/// default <see cref="SecureSocketOptions"/> to use when the <paramref name="options"/> value
		/// is <see cref="SecureSocketOptions.Auto"/>, the <paramref name="host"/> and
		/// <paramref name="port"/> parameters are only used for logging purposes.</note>
		/// </remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="stream">The stream to use for the connection.</param>
		/// <param name="host">The host name to connect to.</param>
		/// <param name="port">The port to connect to. If the specified port is <c>0</c>, then the default port will be used.</param>
		/// <param name="options">The secure socket options to when connecting.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="stream"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="host"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="port"/> is not between <c>0</c> and <c>65535</c>.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// The <paramref name="host"/> is a zero-length string.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="SmtpClient"/> has been disposed.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The <see cref="SmtpClient"/> is already connected.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <paramref name="options"/> was set to
		/// <see cref="MailKit.Security.SecureSocketOptions.StartTls"/>
		/// and the SMTP server does not support the STARTTLS extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="SslHandshakeException">
		/// An error occurred during the SSL/TLS negotiations.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="SmtpCommandException">
		/// An SMTP command failed.
		/// </exception>
		/// <exception cref="SmtpProtocolException">
		/// An SMTP protocol error occurred.
		/// </exception>
		public override async Task ConnectAsync (Stream stream, string host, int port = 0, SecureSocketOptions options = SecureSocketOptions.Auto, CancellationToken cancellationToken = default)
		{
			ValidateArguments (stream, host, port);

			capabilities.Clear ();
			AuthenticationMechanisms.Clear ();
			MaxSize = 0;

			ComputeDefaultValues (host, ref port, ref options, out uri, out var starttls);

			using var operation = StartNetworkOperation (NetworkOperationKind.Connect);

			try {
				Stream network;

				if (options == SecureSocketOptions.SslOnConnect) {
					var ssl = new ExtendedSslStream (stream, false, ValidateRemoteCertificate);

					try {
						await SslHandshakeAsync (ssl, host, cancellationToken).ConfigureAwait (false);
					} catch (Exception ex) {
						ssl.Dispose ();

						throw SslHandshakeException.Create (ref sslValidationInfo, ex, false, "SMTP", host, port, 465, 25, 587);
					}

					network = ssl;
					secure = true;
				} else {
					network = stream;
					secure = false;
				}

				if (network.CanTimeout) {
					network.WriteTimeout = timeout;
					network.ReadTimeout = timeout;
				}

				await PostConnectAsync (network, host, port, options, starttls, cancellationToken).ConfigureAwait (false);
			} catch (Exception ex) {
				operation.SetError (ex);
				throw;
			}
		}

		/// <summary>
		/// Asynchronously disconnect the service.
		/// </summary>
		/// <remarks>
		/// If <paramref name="quit"/> is <see langword="true" />, a <c>QUIT</c> command will be issued in order to disconnect cleanly.
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\SmtpExamples.cs" region="SendMessage"/>
		/// </example>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="quit">If set to <see langword="true" />, a <c>QUIT</c> command will be issued in order to disconnect cleanly.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="SmtpClient"/> has been disposed.
		/// </exception>
		public override async Task DisconnectAsync (bool quit, CancellationToken cancellationToken = default)
		{
			CheckDisposed ();

			if (!IsConnected)
				return;

			if (quit) {
				try {
					await Stream.SendCommandAsync (SmtpCommand.Quit, "QUIT\r\n", cancellationToken).ConfigureAwait (false);
				} catch (OperationCanceledException) {
				} catch (SmtpProtocolException) {
				} catch (SmtpCommandException) {
				} catch (IOException) {
				}
			}

			Disconnect (uri.Host, uri.Port, GetSecureSocketOptions (uri), true);
		}

		/// <summary>
		/// Asynchronously ping the SMTP server to keep the connection alive.
		/// </summary>
		/// <remarks>Mail servers, if left idle for too long, will automatically drop the connection.</remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="SmtpClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="SmtpClient"/> is not connected.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="SmtpCommandException">
		/// The SMTP command failed.
		/// </exception>
		/// <exception cref="SmtpProtocolException">
		/// An SMTP protocol error occurred.
		/// </exception>
		public override async Task NoOpAsync (CancellationToken cancellationToken = default)
		{
			CheckDisposed ();

			if (!IsConnected)
				throw new ServiceNotConnectedException ("The SmtpClient is not connected.");

			var response = await SendCommandInternalAsync (SmtpCommand.Noop, "NOOP\r\n", cancellationToken).ConfigureAwait (false);

			if (response.StatusCode != SmtpStatusCode.Ok)
				throw new SmtpCommandException (SmtpErrorCode.UnexpectedStatusCode, SmtpCommand.Noop, response);
		}

		/// <summary>
		/// Asynchronously get the size of the message.
		/// </summary>
		/// <remarks>
		/// <para>Asynchronously calculates the size of the message in bytes.</para>
		/// <para>This method is called by <a href="Overload_MailKit_MailTransport_SendAsync.htm">SendAsync</a>
		/// methods in the following conditions:</para>
		/// <list type="bullet">
		/// <item>The SMTP server supports the <c>SIZE=</c> parameter in the <c>MAIL FROM</c> command.</item>
		/// <item>The <see cref="ISendRequest.TransferProgress"/> is non-null.</item>
		/// <item>The SMTP server supports the <c>CHUNKING</c> extension.</item>
		/// </list>
		/// </remarks>
		/// <returns>The size of the message, in bytes.</returns>
		/// <param name="options">The formatting options.</param>
		/// <param name="message">The message.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		protected virtual async Task<long> GetSizeAsync (FormatOptions options, MimeMessage message, CancellationToken cancellationToken)
		{
			using (var measure = new MeasuringStream ()) {
				await message.WriteToAsync (options, measure, cancellationToken).ConfigureAwait (false);

				return measure.Length;
			}
		}

		async Task MailFromAsync (FormatOptions options, SendState state, SmtpExtensions extensions, long size, bool pipeline, CancellationToken cancellationToken)
		{
			var command = CreateMailFromCommand (options, state, extensions, size);

			if (pipeline) {
				await QueueCommandAsync (SmtpCommand.MailFrom, command, cancellationToken).ConfigureAwait (false);
				return;
			}

			var response = await Stream!.SendCommandAsync (SmtpCommand.MailFrom, command, cancellationToken).ConfigureAwait (false);

			ParseMailFromResponse (state, response);
		}

		async Task<bool> RcptToAsync (FormatOptions options, SendState state, MailboxAddress mailbox, bool pipeline, CancellationToken cancellationToken)
		{
			var command = CreateRcptToCommand (options, state, mailbox);

			if (pipeline) {
				await QueueCommandAsync (SmtpCommand.RcptTo, command, cancellationToken).ConfigureAwait (false);
				return false;
			}

			var response = await Stream!.SendCommandAsync (SmtpCommand.RcptTo, command, cancellationToken).ConfigureAwait (false);

			return ParseRcptToResponse (state, mailbox, response);
		}

		async Task<SendResult> BdatAsync (FormatOptions options, SendState state, long size, CancellationToken cancellationToken)
		{
			var command = string.Format (CultureInfo.InvariantCulture, "BDAT {0} LAST\r\n", size);

			await Stream!.QueueCommandAsync (command, cancellationToken).ConfigureAwait (false);

			if (state.Request.TransferProgress is ITransferProgress progress) {
				var ctx = new SendContext (progress, size);

				using (var stream = new ProgressStream (Stream, ctx.Update)) {
					await state.Message.WriteToAsync (options, stream, cancellationToken).ConfigureAwait (false);
					await stream.FlushAsync (cancellationToken).ConfigureAwait (false);
				}
			} else {
				await state.Message.WriteToAsync (options, Stream, cancellationToken).ConfigureAwait (false);
				await Stream.FlushAsync (cancellationToken).ConfigureAwait (false);
			}

			var response = await Stream.ReadResponseAsync (SmtpCommand.Bdat, cancellationToken).ConfigureAwait (false);

			return ParseBdatResponse (state, response);
		}

		async Task<SendResult> MessageDataAsync (FormatOptions options, SendState state, long size, CancellationToken cancellationToken)
		{
			if (state.Request.TransferProgress is ITransferProgress progress) {
				var ctx = new SendContext (progress, size);

				using (var stream = new ProgressStream (Stream!, ctx.Update)) {
					using (var filtered = new FilteredStream (stream)) {
						filtered.Add (new SmtpDataFilter ());

						await state.Message.WriteToAsync (options, filtered, cancellationToken).ConfigureAwait (false);
						await filtered.FlushAsync (cancellationToken).ConfigureAwait (false);
					}
				}
			} else {
				using (var filtered = new FilteredStream (Stream!)) {
					filtered.Add (new SmtpDataFilter ());

					await state.Message.WriteToAsync (options, filtered, cancellationToken).ConfigureAwait (false);
					await filtered.FlushAsync (cancellationToken).ConfigureAwait (false);
				}
			}

			await Stream!.WriteAsync (EndData, 0, EndData.Length, cancellationToken).ConfigureAwait (false);
			await Stream.FlushAsync (cancellationToken).ConfigureAwait (false);

			var response = await Stream.ReadResponseAsync (SmtpCommand.MessageData, cancellationToken).ConfigureAwait (false);

			return ParseMessageDataResponse (state, response);
		}

		async Task ResetAsync (CancellationToken cancellationToken)
		{
			SmtpResponse response;

			try {
				response = await SendCommandInternalAsync (SmtpCommand.Rset, "RSET\r\n", cancellationToken).ConfigureAwait (false);
			} catch {
				// Swallow RSET exceptions so that we do not obscure the exception that caused the need for the RSET command in the first place.
				return;
			}

			if (response.StatusCode != SmtpStatusCode.Ok)
				Disconnect (uri!.Host, uri.Port, GetSecureSocketOptions (uri), false);
		}

		async Task<SendResult> SendAsync (FormatOptions options, SendState state, CancellationToken cancellationToken)
		{
			var format = Prepare (options, state, out var extensions);
			var pipeline = capabilities.Contains (SmtpCapability.Pipelining);
			var bdat = UseBdatCommand (extensions);
			long size;

			if (bdat || Capabilities.Contains (SmtpCapability.Size) || state.Request.TransferProgress != null) {
				size = await GetSizeAsync (format, state.Message, cancellationToken).ConfigureAwait (false);
			} else {
				size = -1;
			}

			using var operation = StartNetworkOperation (NetworkOperationKind.Send);

			try {
				// Note: if PIPELINING is supported, MailFrom() and RcptTo() will
				// queue their commands instead of sending them immediately.
				await MailFromAsync (format, state, extensions, size, pipeline, cancellationToken).ConfigureAwait (false);

				int recipientsAccepted = 0;
				for (int i = 0; i < state.Recipients.Count; i++) {
					if (await RcptToAsync (format, state, state.Recipients[i], pipeline, cancellationToken).ConfigureAwait (false))
						recipientsAccepted++;
				}

				if (queued.Count > 0) {
					// Note: if PIPELINING is supported, this will flush all outstanding
					// MAIL FROM and RCPT TO commands to the server and then process
					// all of their responses.
					var results = await FlushCommandQueueAsync (state, cancellationToken).ConfigureAwait (false);

					recipientsAccepted = results.RecipientsAccepted;

					if (results.FirstException != null)
						throw results.FirstException;
				}

				if (recipientsAccepted == 0) {
					state.OnNoRecipientsAccepted ();
					throw new SmtpCommandException (SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.TransactionFailed, "No recipients were accepted.") { Command = SmtpCommand.RcptTo };
				}

				if (bdat) {
					state.Request.OnStarted (this);

					return await BdatAsync (format, state, size, cancellationToken).ConfigureAwait (false);
				}

				var dataResponse = await Stream.SendCommandAsync (SmtpCommand.Data, "DATA\r\n", cancellationToken).ConfigureAwait (false);

				ParseDataResponse (dataResponse);

				state.Request.OnStarted (this);

				return await MessageDataAsync (format, state, size, cancellationToken).ConfigureAwait (false);
			} catch (ServiceNotAuthenticatedException ex) {
				operation.SetError (ex);

				// do not disconnect
				await ResetAsync (cancellationToken).ConfigureAwait (false);
				throw;
			} catch (SmtpCommandException ex) {
				operation.SetError (ex);

				// do not disconnect
				await ResetAsync (cancellationToken).ConfigureAwait (false);
				throw;
			} catch (Exception ex) {
				operation.SetError (ex);

				Disconnect (uri!.Host, uri.Port, GetSecureSocketOptions (uri), false);
				throw;
			}
		}

		/// <summary>
		/// Asynchronously send a message.
		/// </summary>
		/// <remarks>
		/// <para>Asynchronously sends the message specified by the request.</para>
		/// <para>If the <see cref="ISendRequest.Sender"/> is <see langword="null" />, the sender
		/// address is determined by checking the following message headers (in order of precedence):
		/// Resent-Sender, Resent-From, Sender, and From.</para>
		/// <para>If the <see cref="ISendRequest.Recipients"/> is <see langword="null" />, the
		/// recipients are collected from the Resent-To, Resent-Cc, and Resent-Bcc headers if either
		/// the Resent-Sender or Resent-From addresses are present, otherwise the To, Cc, and Bcc
		/// headers are used.</para>
		/// <para>If the request implements <see cref="ISmtpSendRequest"/>, it may also be used to
		/// request delivery status notifications and to handle the server's response to each
		/// <c>MAIL FROM</c> and <c>RCPT TO</c> command.</para>
		/// </remarks>
		/// <returns>The result of sending the message as an <see cref="SmtpSendResult"/>.</returns>
		/// <param name="options">The formatting options.</param>
		/// <param name="request">The send request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="SmtpClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="SmtpClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// Authentication is required before sending a message.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// <para>A sender has not been specified.</para>
		/// <para>-or-</para>
		/// <para>No recipients have been specified.</para>
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// Internationalized formatting was requested but is not supported by the server.
		/// </exception>
		/// <exception cref="SmtpUtf8AddressException">
		/// The message is being sent using the SMTPUTF8 extension and the sender or one of the recipients
		/// is not a valid SMTPUTF8 address.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation has been canceled.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="SmtpCommandException">
		/// The SMTP command failed.
		/// </exception>
		/// <exception cref="SmtpProtocolException">
		/// An SMTP protocol exception occurred.
		/// </exception>
		public override Task<SendResult> SendAsync (FormatOptions options, ISendRequest request, CancellationToken cancellationToken = default)
		{
			var state = CreateSendState (options, request);

			return SendAsync (options, state, cancellationToken);
		}

		/// <summary>
		/// Asynchronously expand a mailing address alias.
		/// </summary>
		/// <remarks>
		/// Expands a mailing address alias.
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\SmtpExamples.cs" region="ExpandAlias"/>
		/// </example>
		/// <returns>The expanded list of mailbox addresses.</returns>
		/// <param name="alias">The mailing address alias.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="alias"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="alias"/> is an empty string.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="SmtpClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="SmtpClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// Authentication is required before expanding an alias.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation has been canceled.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="SmtpCommandException">
		/// The SMTP command failed.
		/// </exception>
		/// <exception cref="SmtpProtocolException">
		/// An SMTP protocol exception occurred.
		/// </exception>
		public async Task<InternetAddressList> ExpandAsync (string alias, CancellationToken cancellationToken = default)
		{
			var response = await SendCommandInternalAsync (SmtpCommand.Expn, CreateExpandCommand (alias), cancellationToken).ConfigureAwait (false);

			return ParseExpandResponse (response);
		}

		/// <summary>
		/// Asynchronously verify the existence of a mailbox address.
		/// </summary>
		/// <remarks>
		/// Verifies the existence a mailbox address with the SMTP server, returning the expanded
		/// mailbox address if it exists.
		/// </remarks>
		/// <example>
		/// <code language="c#" source="Examples\SmtpExamples.cs" region="VerifyAddress"/>
		/// </example>
		/// <returns>The expanded mailbox address.</returns>
		/// <param name="address">The mailbox address.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="address"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="address"/> is an empty string.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="SmtpClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="SmtpClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// Authentication is required before verifying the existence of an address.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation has been canceled.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="SmtpCommandException">
		/// The SMTP command failed.
		/// </exception>
		/// <exception cref="SmtpProtocolException">
		/// An SMTP protocol exception occurred.
		/// </exception>
		public async Task<MailboxAddress> VerifyAsync (string address, CancellationToken cancellationToken = default)
		{
			var response = await SendCommandInternalAsync (SmtpCommand.Vrfy, CreateVerifyCommand (address), cancellationToken).ConfigureAwait (false);

			return ParseVerifyResponse (response);
		}
	}
}
