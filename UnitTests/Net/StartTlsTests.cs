//
// StartTlsTests.cs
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
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.
//

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace UnitTests.Net {
	[TestFixture]
	public class StartTlsTests
	{
		static async Task ExchangeAsync (Stream stream, string reply, string expected, CancellationToken token)
		{
			await stream.WriteAsync (Encoding.ASCII.GetBytes (reply + "\r\n"), token);
			using var reader = new StreamReader (stream, Encoding.ASCII, false, 1024, true);
			Assert.That (await reader.ReadLineAsync (token), Is.EqualTo (expected));
		}

		static async Task ServeAsync (TcpListener listener, X509Certificate2 certificate, string protocol, bool success, CancellationToken token)
		{
			using var peer = await listener.AcceptTcpClientAsync (token);
			using var stream = peer.GetStream ();
			string ready, command, result;
			switch (protocol) {
			case "IMAP":
				await ExchangeAsync (stream, "* OK [CAPABILITY IMAP4rev1 STARTTLS] Ready", "A00000000 STARTTLS", token);
				ready = "A00000000 OK Begin TLS";
				command = "A00000001 CAPABILITY";
				result = success ? "* CAPABILITY IMAP4rev1 AUTH=PLAIN\r\nA00000001 OK Done" : "A00000001 NO Unavailable";
				break;
			case "POP3":
				await ExchangeAsync (stream, "+OK Ready <session@localhost>", "CAPA", token);
				await ExchangeAsync (stream, "+OK\r\nSTLS\r\nUSER\r\nSASL LOGIN\r\n.", "STLS", token);
				ready = "+OK Begin TLS";
				command = "CAPA";
				result = success ? "+OK\r\nSASL PLAIN\r\n." : "-ERR Unavailable";
				break;
			default:
				await ExchangeAsync (stream, "220 localhost ready", "EHLO localhost", token);
				await ExchangeAsync (stream, "250-localhost\r\n250-AUTH LOGIN\r\n250 STARTTLS", "STARTTLS", token);
				ready = "220 Begin TLS";
				command = "EHLO localhost";
				result = success ? "250-localhost\r\n250 AUTH PLAIN" : "550 Unavailable";
				break;
			}

			await stream.WriteAsync (Encoding.ASCII.GetBytes (ready + "\r\n"), token);
			using var tls = new SslStream (stream);
			await tls.AuthenticateAsServerAsync (new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
			using var reader = new StreamReader (tls, Encoding.ASCII, false, 1024, true);
			Assert.That (await reader.ReadLineAsync (token), Is.EqualTo (command));
			await tls.WriteAsync (Encoding.ASCII.GetBytes (result + "\r\n"), token);
		}

		[Test]
		public async Task TestPostTlsCapabilities ([Values ("IMAP", "POP3", "SMTP")] string protocol, [Values] bool doAsync, [Values] bool success)
		{
			using var rsa = RSA.Create (2048);
			var request = new CertificateRequest ("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			using var generated = request.CreateSelfSigned (DateTimeOffset.UtcNow.AddMinutes (-1), DateTimeOffset.UtcNow.AddDays (1));
			using var certificate = X509CertificateLoader.LoadPkcs12 (generated.Export (X509ContentType.Pfx), null);
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			var server = ServeAsync (listener, certificate, protocol, success, stop.Token);
			using MailService client = protocol switch {
				"IMAP" => new ImapClient { TagPrefix = 'A' },
				"POP3" => new Pop3Client (),
				_ => new SmtpClient { LocalDomain = "localhost" }
			};
			client.ServerCertificateValidationCallback = (_, cert, _, _) => certificate.Equals (cert);
			int port = ((IPEndPoint) listener.LocalEndpoint).Port;
			try {
				if (doAsync)
					await client.ConnectAsync ("127.0.0.1", port, SecureSocketOptions.StartTls, stop.Token);
				else
					client.Connect ("127.0.0.1", port, SecureSocketOptions.StartTls, stop.Token);
				if (client is Pop3Client pop3) {
					// STLS does not issue a second greeting; CAPA does not supply an APOP challenge.
					Assert.That (pop3.Capabilities.Contains (Pop3Capability.Apop), Is.True);
				} else {
					Assert.That (success, Is.True);
				}
				Assert.That (client.AuthenticationMechanisms, Is.EquivalentTo (success ? new[] { "PLAIN" } : Array.Empty<string> ()));
			} catch (Exception ex) when (!success && ex is ImapProtocolException or SmtpCommandException) {
				if (ex is SmtpCommandException smtp)
					Assert.That (smtp.Command, Is.EqualTo (SmtpCommand.Ehlo));
				Assert.That (client.IsConnected, Is.False);
			} finally {
				await server;
			}
		}
	}
}
