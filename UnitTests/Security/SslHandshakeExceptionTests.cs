//
// SslHandshakeExceptionTests.cs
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

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using AuthenticationException = System.Security.Authentication.AuthenticationException;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace UnitTests.Security {
	[TestFixture]
	public class SslHandshakeExceptionTests
	{
		const string HelpLink = "https://github.com/jstedfast/MailKit/blob/master/FAQ.md#ssl-handshake-exception";

		[Test]
		public void TestHelpLink ()
		{
			SslCertificateValidationInfo info = null;

			Assert.That (new SslHandshakeException ("message", new IOException ("I/O Error.")).HelpLink, Is.EqualTo (HelpLink), "(string, Exception)");
			Assert.That (new SslHandshakeException ("message").HelpLink, Is.EqualTo (HelpLink), "(string)");
			Assert.That (new SslHandshakeException ().HelpLink, Is.EqualTo (HelpLink), "()");

			var ex = SslHandshakeException.Create (ref info, new AggregateException ("Aggregate errors.", new IOException (), new IOException ()), false, "IMAP", "localhost", 993, 993, 143);
			Assert.That (ex.HelpLink, Is.EqualTo (HelpLink), "Create");
		}

		static async Task ServeAsync (TcpListener listener, X509Certificate2 certificate, CancellationToken token)
		{
			using var peer = await listener.AcceptTcpClientAsync (token);
			using var stream = peer.GetStream ();
			if (certificate == null) {
				await stream.WriteAsync (Encoding.ASCII.GetBytes ("This is a plaintext service.\r\n"), token);
				return;
			}

			using var tls = new SslStream (stream);
			try {
				await tls.AuthenticateAsServerAsync (new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
			} catch (AuthenticationException) {
				// Some TLS backends report the client's certificate rejection on the server as well.
			} catch (IOException) {
				// Others report that the client closed the connection.
			}
		}

		static X509Certificate2 CreateServerCertificate ()
		{
			using var rsa = RSA.Create (2048);
			var request = new CertificateRequest ("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			var san = new SubjectAlternativeNameBuilder ();
			san.AddIpAddress (IPAddress.Loopback);
			request.CertificateExtensions.Add (san.Build ());
			using var generated = request.CreateSelfSigned (DateTimeOffset.UtcNow.AddDays (-1), DateTimeOffset.UtcNow.AddDays (1));
			return X509CertificateLoader.LoadPkcs12 (generated.Export (X509ContentType.Pfx), null);
		}

		[Test]
		public async Task TestSslHandshakeExceptions ([Values ("IMAP", "POP3", "SMTP")] string protocol,
			[Values] bool doAsync, [Values] bool useSocket, [Values] bool useTls)
		{
			using var certificate = useTls ? CreateServerCertificate () : null;
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			listener.Start ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			var server = ServeAsync (listener, certificate, stop.Token);
			var endpoint = (IPEndPoint) listener.LocalEndpoint;
			var host = endpoint.Address.ToString ();
			using MailService client = protocol switch {
				"IMAP" => new ImapClient (),
				"POP3" => new Pop3Client (),
				_ => new SmtpClient ()
			};
			using var socket = useSocket ? new Socket (AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) : null;
			try {
				if (useSocket)
					await socket.ConnectAsync (endpoint, stop.Token);

				SslHandshakeException ex;
				if (doAsync) {
					ex = Assert.ThrowsAsync<SslHandshakeException> (() => useSocket
						? client.ConnectAsync (socket, host, endpoint.Port, SecureSocketOptions.SslOnConnect, stop.Token)
						: client.ConnectAsync (host, endpoint.Port, true, stop.Token));
				} else if (useSocket) {
					ex = Assert.Throws<SslHandshakeException> (() => client.Connect (socket, host, endpoint.Port, SecureSocketOptions.SslOnConnect, stop.Token));
				} else {
					ex = Assert.Throws<SslHandshakeException> (() => client.Connect (host, endpoint.Port, true, stop.Token));
				}

				using var leaf = ex.ServerCertificate;
				Assert.That (leaf, Is.EqualTo (certificate));
				Assert.That (ex.RootCertificateAuthority, Is.Null);
				Assert.That (client.IsConnected, Is.False);
			} finally {
				await server;
			}
		}

		[TestCase ("expired")]
		[TestCase ("wrong-host")]
		[TestCase ("untrusted-root")]
		public void TestCertificateValidationFailure (string reason)
		{
			var now = DateTimeOffset.UtcNow;
			using var rootKey = RSA.Create (2048);
			var ca = new CertificateRequest ("CN=Test Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			ca.CertificateExtensions.Add (new X509BasicConstraintsExtension (true, false, 0, true));
			using var root = ca.CreateSelfSigned (now.AddDays (-7), now.AddDays (7));
			using var key = RSA.Create (2048);
			var request = new CertificateRequest ("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			using var certificate = request.Create (root, now.AddDays (-2), now.AddDays (reason == "expired" ? -1 : 1), new byte[] { 1 });
			using var chain = new X509Chain ();
			chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
			chain.ChainPolicy.DisableCertificateDownloads = true;
			chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
			chain.ChainPolicy.ExtraStore.Add (root);
			if (reason != "untrusted-root")
				chain.ChainPolicy.CustomTrustStore.Add (root);

			Assert.That (chain.Build (certificate), Is.EqualTo (reason == "wrong-host"));
			var errors = reason == "wrong-host" ? SslPolicyErrors.RemoteCertificateNameMismatch : SslPolicyErrors.RemoteCertificateChainErrors;
			var info = new SslCertificateValidationInfo ("example.test", certificate, chain, errors);
			var ex = SslHandshakeException.Create (ref info, new AuthenticationException (), false, "IMAP", "example.test", 993, 993, 143);
			using var actualLeaf = ex.ServerCertificate;
			using var actualRoot = ex.RootCertificateAuthority;
			Assert.That (actualLeaf, Is.EqualTo (certificate));
			Assert.That (actualRoot, Is.EqualTo (root));
			if (reason == "wrong-host")
				Assert.That (ex.Message, Does.Contain ("(example.test)").And.Contain ("(localhost)"));
			else {
				var flag = reason == "expired" ? X509ChainStatusFlags.NotTimeValid : X509ChainStatusFlags.UntrustedRoot;
				var status = chain.ChainStatus.Single (s => s.Status == flag);
				Assert.That (ex.Message, Does.Contain (status.StatusInformation));
			}
		}

		[Test, Explicit ("Requires badssl.com and online revocation checking.")]
		public void TestRevokedCertificateValidationFailure ([Values] bool doAsync)
		{
			const string host = "revoked.badssl.com";
			using var client = new ImapClient { CheckCertificateRevocation = true };
			bool revoked = false;
			client.ServerCertificateValidationCallback = (_, _, chain, errors) => {
				revoked = chain?.ChainStatus.Any (s => s.Status.HasFlag (X509ChainStatusFlags.Revoked)) == true;
				return errors == SslPolicyErrors.None;
			};
			var ex = doAsync
				? Assert.ThrowsAsync<SslHandshakeException> (() => client.ConnectAsync (host, 443, SecureSocketOptions.SslOnConnect))
				: Assert.Throws<SslHandshakeException> (() => client.Connect (host, 443, SecureSocketOptions.SslOnConnect));
			using var leaf = (X509Certificate2) ex.ServerCertificate;
			using var root = ex.RootCertificateAuthority;
			Assert.That (revoked, Is.True);
			Assert.That (leaf, Is.Not.Null);
			Assert.That (leaf.GetNameInfo (X509NameType.SimpleName, false), Is.EqualTo (host));
		}
	}
}
