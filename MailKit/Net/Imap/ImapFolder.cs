//
// ImapFolder.cs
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
using System.Text;
using System.Threading;
using System.Globalization;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

using MimeKit;

using MailKit.Search;

#if NET5_0_OR_GREATER
using IReadOnlySetOfStrings = System.Collections.Generic.IReadOnlySet<string>;
#else
using IReadOnlySetOfStrings = System.Collections.Generic.ISet<string>;
#endif

namespace MailKit.Net.Imap {
	/// <summary>
	/// An IMAP folder.
	/// </summary>
	/// <remarks>
	/// An IMAP folder.
	/// </remarks>
	/// <example>
	/// <code language="c#" source="Examples\ImapExamples.cs" region="DownloadMessagesByUniqueId"/>
	/// </example>
	/// <example>
	/// <code language="c#" source="Examples\ImapBodyPartExamples.cs" region="GetBodyPartsByUniqueId"/>
	/// </example>
	public partial class ImapFolder : MailFolder, IImapFolder
	{
		bool supportsModSeq;
		int queuedExpunges;

		/// <summary>
		/// Initializes a new instance of the <see cref="MailKit.Net.Imap.ImapFolder"/> class.
		/// </summary>
		/// <remarks>
		/// <para>Creates a new <see cref="ImapFolder"/>.</para>
		/// <para>If you subclass <see cref="ImapFolder"/>, you will also need to subclass
		/// <see cref="ImapClient"/> and override the
		/// <see cref="ImapClient.CreateImapFolder(ImapFolderConstructorArgs)"/>
		/// method in order to return a new instance of your ImapFolder subclass.</para>
		/// </remarks>
		/// <param name="args">The constructor arguments.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="args"/> is <see langword="null" />.
		/// </exception>
		public ImapFolder (ImapFolderConstructorArgs args)
			: base (args?.FullName ?? string.Empty, args?.DirectorySeparator ?? '.', args?.Attributes ?? FolderAttributes.None)
		{
			if (args == null)
				throw new ArgumentNullException (nameof (args));

			EncodedName = args.EncodedName;
			Engine = args.Engine;
		}

		/// <summary>
		/// Get the IMAP command engine.
		/// </summary>
		/// <remarks>
		/// Gets the IMAP command engine.
		/// </remarks>
		/// <value>The engine.</value>
		internal ImapEngine Engine {
			get; private set;
		}

		/// <summary>
		/// Get the encoded name of the folder.
		/// </summary>
		/// <remarks>
		/// Gets the encoded name of the folder.
		/// </remarks>
		/// <value>The encoded name.</value>
		internal string EncodedName {
			get; set;
		}

		/// <summary>
		/// Gets an object that can be used to synchronize access to the IMAP server.
		/// </summary>
		/// <remarks>
		/// <para>Gets an object that can be used to synchronize access to the IMAP server.</para>
		/// <para>When using the non-Async methods from multiple threads, it is important to lock the
		/// <see cref="SyncRoot"/> object for thread safety when using the synchronous methods.</para>
		/// </remarks>
		/// <value>The lock object.</value>
		public override object SyncRoot {
			get { return Engine; }
		}

		/// <summary>
		/// Get the threading algorithms supported by the folder.
		/// </summary>
		/// <remarks>
		/// Get the threading algorithms supported by the folder.
		/// </remarks>
		/// <value>The supported threading algorithms.</value>
		public override HashSet<ThreadingAlgorithm> ThreadingAlgorithms {
			get { return Engine.ThreadingAlgorithms; }
		}

		/// <summary>
		/// Determine whether or not an <see cref="ImapFolder"/> supports a feature.
		/// </summary>
		/// <remarks>
		/// Determines whether or not an <see cref="ImapFolder"/> supports a feature.
		/// </remarks>
		/// <param name="feature">The desired feature.</param>
		/// <returns><see langword="true" /> if the feature is supported; otherwise, <see langword="false" />.</returns>
		public override bool Supports (FolderFeature feature)
		{
			switch (feature) {
			case FolderFeature.AccessRights: return Engine.Capabilities.Contains (ImapCapability.Acl);
			case FolderFeature.Annotations: return AnnotationAccess != AnnotationAccess.None;
			case FolderFeature.Metadata: return Engine.Capabilities.Contains (ImapCapability.Metadata);
			case FolderFeature.ModSequences: return supportsModSeq;
			case FolderFeature.QuickResync: return Engine.QResyncEnabled;
			case FolderFeature.Quotas: return Engine.Capabilities.Contains (ImapCapability.Quota);
			case FolderFeature.Sorting: return Engine.Capabilities.Contains (ImapCapability.Sort);
			case FolderFeature.Threading: return Engine.Capabilities.Contains (ImapCapability.Thread);
			case FolderFeature.UTF8: return Engine.UTF8Enabled;
			default: return false;
			}
		}

		void CheckState (bool open, bool rw)
		{
			if (Engine.IsDisposed)
				throw new ObjectDisposedException (nameof (ImapClient));

			if (!Engine.IsConnected)
				throw new ServiceNotConnectedException ("The ImapClient is not connected.");

			if (Engine.State < ImapEngineState.Authenticated)
				throw new ServiceNotAuthenticatedException ("The ImapClient is not authenticated.");

			if (open) {
				var access = rw ? FolderAccess.ReadWrite : FolderAccess.ReadOnly;

				if (!IsOpen || Access < access)
					throw new FolderNotOpenException (FullName, access);
			}
		}

		void CheckAllowIndexes ()
		{
			// Indexes ("Message Sequence Numbers" or MSNs in the RFCs) and * are not stable while MessageNew/MessageExpunge is registered for SELECTED and therefore should not be used
			// https://tools.ietf.org/html/rfc5465#section-5.2
			if (Engine.NotifySelectedNewExpunge)
				throw new InvalidOperationException ("Indexes and '*' cannot be used while MessageNew/MessageExpunge is registered with NOTIFY for SELECTED.");
		}

		void CheckValidDestination (IMailFolder destination)
		{
			if (destination == null)
				throw new ArgumentNullException (nameof (destination));

			if (destination is not ImapFolder target || (target.Engine != Engine))
				throw new ArgumentException ("The destination folder does not belong to this ImapClient.", nameof (destination));
		}

		internal void Reset ()
		{
			// basic state
			((HashSet<string>) PermanentKeywords).Clear ();
			((HashSet<string>) AcceptedKeywords).Clear ();
			PermanentFlags = MessageFlags.None;
			AcceptedFlags = MessageFlags.None;
			Access = FolderAccess.None;

			// annotate state
			AnnotationAccess = AnnotationAccess.None;
			AnnotationScopes = AnnotationScope.None;
			MaxAnnotationSize = 0;

			// condstore state
			supportsModSeq = false;
			HighestModSeq = 0;
		}

		/// <summary>
		/// Notifies the folder that a parent folder has been renamed.
		/// </summary>
		/// <remarks>
		/// Updates the <see cref="MailFolder.FullName"/> property.
		/// </remarks>
		protected override void OnParentFolderRenamed ()
		{
			var oldEncodedName = EncodedName;

			FullName = ParentFolder!.FullName + DirectorySeparator + Name;
			EncodedName = Engine.EncodeMailboxName (FullName);
			Engine.FolderCache.Remove (oldEncodedName);
			Engine.FolderCache[EncodedName] = this;
			Reset ();

			if (Engine.Selected == this) {
				Engine.State = ImapEngineState.Authenticated;
				Engine.Selected = null;
				OnClosed ();
			}
		}

		void ProcessResponseCodes (ImapCommand ic, IMailFolder? folder, bool throwNotFound = true)
		{
			bool tryCreate = false;

			foreach (var code in ic.RespCodes) {
				switch (code.Type) {
				case ImapResponseCodeType.PermanentFlags:
					var permanent = (PermanentFlagsResponseCode) code;
					PermanentKeywords = permanent.KeywordSet;
					PermanentFlags = permanent.Flags;
					break;
				case ImapResponseCodeType.ReadOnly:
					if (code.IsTagged)
						Access = FolderAccess.ReadOnly;
					break;
				case ImapResponseCodeType.ReadWrite:
					if (code.IsTagged)
						Access = FolderAccess.ReadWrite;
					break;
				case ImapResponseCodeType.TryCreate:
					tryCreate = true;
					break;
				case ImapResponseCodeType.UidNext:
					UidNext = ((UidNextResponseCode) code).Uid;
					break;
				case ImapResponseCodeType.UidValidity:
					var uidValidity = ((UidValidityResponseCode) code).UidValidity;
					if (IsOpen)
						UpdateUidValidity (uidValidity);
					else
						UidValidity = uidValidity;
					break;
				case ImapResponseCodeType.Unseen:
					FirstUnread = ((UnseenResponseCode) code).Index;
					break;
				case ImapResponseCodeType.HighestModSeq:
					var highestModSeq = ((HighestModSeqResponseCode) code).HighestModSeq;
					supportsModSeq = true;
					if (IsOpen)
						UpdateHighestModSeq (highestModSeq);
					else
						HighestModSeq = highestModSeq;
					break;
				case ImapResponseCodeType.NoModSeq:
					supportsModSeq = false;
					HighestModSeq = 0;
					break;
				case ImapResponseCodeType.MailboxId:
					// Note: an untagged MAILBOX resp-code is returned on SELECT/EXAMINE while
					// a *tagged* MAILBOXID resp-code is returned on CREATE.
					if (!code.IsTagged)
						Id = ((MailboxIdResponseCode) code).MailboxId;
					break;
				case ImapResponseCodeType.Annotations:
					var annotations = (AnnotationsResponseCode) code;
					AnnotationAccess = annotations.Access;
					AnnotationScopes = annotations.Scopes;
					MaxAnnotationSize = annotations.MaxSize;
					break;
				}
			}

			if (tryCreate && throwNotFound && folder != null)
				throw new FolderNotFoundException (folder.FullName);
		}

		#region IMailFolder implementation

		/// <summary>
		/// Gets a value indicating whether the folder is currently open.
		/// </summary>
		/// <remarks>
		/// Gets a value indicating whether the folder is currently open.
		/// </remarks>
		/// <value><see langword="true" /> if the folder is currently open; otherwise, <see langword="false" />.</value>
		public override bool IsOpen {
			get { return Engine.Selected == this; }
		}

		static string SelectOrExamine (FolderAccess access)
		{
			return access == FolderAccess.ReadOnly ? "EXAMINE" : "SELECT";
		}

		static Task UntaggedQResyncFetchHandler (ImapEngine engine, ImapCommand ic, int index, bool doAsync)
		{
			var folder = ic.Folder!;

			if (doAsync)
				return folder.OnUntaggedFetchResponseAsync (engine, index, ic.CancellationToken);

			folder.OnUntaggedFetchResponse (engine, index, ic.CancellationToken);

			return Task.CompletedTask;
		}

		ImapCommand QueueOpenCommand (FolderAccess access, uint uidValidity, ulong highestModSeq, IList<UniqueId> uids, CancellationToken cancellationToken)
		{
			if (access != FolderAccess.ReadOnly && access != FolderAccess.ReadWrite)
				throw new ArgumentOutOfRangeException (nameof (access));

			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			CheckState (false, false);

			if (!Engine.Capabilities.Contains (ImapCapability.QuickResync))
				throw new NotSupportedException ("The IMAP server does not support the QRESYNC extension.");

			if (!Supports (FolderFeature.QuickResync))
				throw new InvalidOperationException ("The QRESYNC extension has not been enabled.");

			string qresync;

			if (Engine.Capabilities.Contains (ImapCapability.Annotate) && Engine.QuirksMode != ImapQuirksMode.iCloud)
				qresync = string.Format (CultureInfo.InvariantCulture, "(ANNOTATE QRESYNC ({0} {1}", uidValidity, highestModSeq);
			else
				qresync = string.Format (CultureInfo.InvariantCulture, "(QRESYNC ({0} {1}", uidValidity, highestModSeq);

			if (uids.Count > 0) {
				var set = UniqueIdSet.ToString (uids);
				qresync += " " + set;
			}

			qresync += "))";

			var command = string.Format ("{0} %F {1}\r\n", SelectOrExamine (access), qresync);
			var ic = new ImapCommand (Engine, cancellationToken, this, command, this);
			ic.RegisterUntaggedHandler ("FETCH", UntaggedQResyncFetchHandler);

			Engine.QueueCommand (ic);

			return ic;
		}

		void ProcessOpenResponse (ImapCommand ic, FolderAccess access)
		{
			// A failed SELECT or EXAMINE leaves no mailbox selected (RFC 3501, 6.3.1).
			if (ic.Response != ImapCommandResponse.Ok)
				Engine.Selected?.Close ();

			ProcessResponseCodes (ic, this);

			ic.ThrowIfNotOk (access == FolderAccess.ReadOnly ? "EXAMINE" : "SELECT");
		}

		FolderAccess Open ()
		{
			if (Engine.Selected != null && Engine.Selected != this) {
				var folder = Engine.Selected;

				folder.Reset ();

				folder.OnClosed ();
			}

			Engine.State = ImapEngineState.Selected;
			Engine.Selected = this;

			OnOpened ();

			return Access;
		}

		FolderAccess Open (ImapCommand ic, FolderAccess access)
		{
			Reset ();

			if (access == FolderAccess.ReadWrite) {
				// Note: if the server does not respond with a PERMANENTFLAGS response,
				// then we need to assume all flags are permanent.
				PermanentFlags = SettableFlags | MessageFlags.UserDefined;
			} else {
				PermanentFlags = MessageFlags.None;
			}

			try {
				Engine.Run (ic);

				ProcessOpenResponse (ic, access);
			} catch {
				PermanentFlags = MessageFlags.None;
				throw;
			}

			return Open ();
		}

		async Task<FolderAccess> OpenAsync (ImapCommand ic, FolderAccess access)
		{
			Reset ();

			if (access == FolderAccess.ReadWrite) {
				// Note: if the server does not respond with a PERMANENTFLAGS response,
				// then we need to assume all flags are permanent.
				PermanentFlags = SettableFlags | MessageFlags.UserDefined;
			} else {
				PermanentFlags = MessageFlags.None;
			}

			try {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				ProcessOpenResponse (ic, access);
			} catch {
				PermanentFlags = MessageFlags.None;
				throw;
			}

			return Open ();
		}

		/// <summary>
		/// Open the folder using the requested folder access.
		/// </summary>
		/// <remarks>
		/// <para>This variant of the <see cref="Open(FolderAccess,System.Threading.CancellationToken)"/>
		/// method is meant for quick resynchronization of the folder. Before calling this method,
		/// the <see cref="ImapClient.Enable(ImapFeatures,CancellationToken)"/> method MUST be called.</para>
		/// <para>You should also make sure to add listeners to the <see cref="MailFolder.MessagesVanished"/> and
		/// <see cref="MailFolder.MessageFlagsChanged"/> events to get notifications of changes since
		/// the last time the folder was opened.</para>
		/// </remarks>
		/// <returns>The <see cref="FolderAccess"/> state of the folder.</returns>
		/// <param name="access">The requested folder access.</param>
		/// <param name="uidValidity">The last known <see cref="MailFolder.UidValidity"/> value.</param>
		/// <param name="highestModSeq">The last known <see cref="MailFolder.HighestModSeq"/> value.</param>
		/// <param name="uids">The last known list of unique message identifiers.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="access"/> is not a valid value.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The QRESYNC feature has not been enabled.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the QRESYNC extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override FolderAccess Open (FolderAccess access, uint uidValidity, ulong highestModSeq, IList<UniqueId> uids, CancellationToken cancellationToken = default)
		{
			var ic = QueueOpenCommand (access, uidValidity, highestModSeq, uids, cancellationToken);

			return Open (ic, access);
		}

		/// <summary>
		/// Asynchronously open the folder using the requested folder access.
		/// </summary>
		/// <remarks>
		/// <para>This variant of the <see cref="Open(FolderAccess,System.Threading.CancellationToken)"/>
		/// method is meant for quick resynchronization of the folder. Before calling this method,
		/// the <see cref="ImapClient.Enable(ImapFeatures,CancellationToken)"/> method MUST be called.</para>
		/// <para>You should also make sure to add listeners to the <see cref="MailFolder.MessagesVanished"/> and
		/// <see cref="MailFolder.MessageFlagsChanged"/> events to get notifications of changes since
		/// the last time the folder was opened.</para>
		/// </remarks>
		/// <returns>The <see cref="FolderAccess"/> state of the folder.</returns>
		/// <param name="access">The requested folder access.</param>
		/// <param name="uidValidity">The last known <see cref="MailFolder.UidValidity"/> value.</param>
		/// <param name="highestModSeq">The last known <see cref="MailFolder.HighestModSeq"/> value.</param>
		/// <param name="uids">The last known list of unique message identifiers.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="access"/> is not a valid value.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The QRESYNC feature has not been enabled.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the QRESYNC extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<FolderAccess> OpenAsync (FolderAccess access, uint uidValidity, ulong highestModSeq, IList<UniqueId> uids, CancellationToken cancellationToken = default)
		{
			var ic = QueueOpenCommand (access, uidValidity, highestModSeq, uids, cancellationToken);

			return OpenAsync (ic, access);
		}

		ImapCommand QueueOpenCommand (FolderAccess access, CancellationToken cancellationToken)
		{
			if (access != FolderAccess.ReadOnly && access != FolderAccess.ReadWrite)
				throw new ArgumentOutOfRangeException (nameof (access));

			CheckState (false, false);

			var @params = string.Empty;

			if (Engine.Capabilities.Contains (ImapCapability.CondStore))
				@params += "CONDSTORE";
			if (Engine.Capabilities.Contains (ImapCapability.Annotate) && Engine.QuirksMode != ImapQuirksMode.iCloud)
				@params += " ANNOTATE";

			if (@params.Length > 0)
				@params = " (" + @params.TrimStart () + ")";

			var command = string.Format ("{0} %F{1}\r\n", SelectOrExamine (access), @params);
			var ic = new ImapCommand (Engine, cancellationToken, this, command, this);

			Engine.QueueCommand (ic);

			return ic;
		}

		/// <summary>
		/// Open the folder using the requested folder access.
		/// </summary>
		/// <remarks>
		/// Opens the folder using the requested folder access.
		/// </remarks>
		/// <returns>The <see cref="FolderAccess"/> state of the folder.</returns>
		/// <param name="access">The requested folder access.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="access"/> is not a valid value.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override FolderAccess Open (FolderAccess access, CancellationToken cancellationToken = default)
		{
			var ic = QueueOpenCommand (access, cancellationToken);

			return Open (ic, access);
		}

		/// <summary>
		/// Asynchronously open the folder using the requested folder access.
		/// </summary>
		/// <remarks>
		/// Opens the folder using the requested folder access.
		/// </remarks>
		/// <returns>The <see cref="FolderAccess"/> state of the folder.</returns>
		/// <param name="access">The requested folder access.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="access"/> is not a valid value.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<FolderAccess> OpenAsync (FolderAccess access, CancellationToken cancellationToken = default)
		{
			var ic = QueueOpenCommand (access, cancellationToken);

			return OpenAsync (ic, access);
		}

		ImapCommand? QueueCloseCommand (bool expunge, CancellationToken cancellationToken)
		{
			CheckState (true, expunge);

			ImapCommand? ic;

			if (expunge) {
				ic = Engine.QueueCommand (cancellationToken, this, "CLOSE\r\n");
			} else if (Engine.Capabilities.Contains (ImapCapability.Unselect)) {
				ic = Engine.QueueCommand (cancellationToken, this, "UNSELECT\r\n");
			} else {
				ic = null;
			}

			return ic;
		}

		void ProcessCloseResponse (ImapCommand ic, bool expunge)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk (expunge ? "CLOSE" : "UNSELECT");
		}

		void Close ()
		{
			Reset ();

			if (Engine.Selected == this) {
				Engine.State = ImapEngineState.Authenticated;
				Engine.Selected = null;
				OnClosed ();
			}
		}

		/// <summary>
		/// Close the folder, optionally expunging the messages marked for deletion.
		/// </summary>
		/// <remarks>
		/// Closes the folder, optionally expunging the messages marked for deletion.
		/// </remarks>
		/// <param name="expunge">If set to <see langword="true" />, expunge.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void Close (bool expunge = false, CancellationToken cancellationToken = default)
		{
			var ic = QueueCloseCommand (expunge, cancellationToken);

			if (ic != null) {
				Engine.Run (ic);

				ProcessCloseResponse (ic, expunge);
			}

			Close ();
		}

		/// <summary>
		/// Asynchronously close the folder, optionally expunging the messages marked for deletion.
		/// </summary>
		/// <remarks>
		/// Closes the folder, optionally expunging the messages marked for deletion.
		/// </remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="expunge">If set to <see langword="true" />, expunge.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task CloseAsync (bool expunge = false, CancellationToken cancellationToken = default)
		{
			var ic = QueueCloseCommand (expunge, cancellationToken);

			if (ic != null) {
				await Engine.RunAsync (ic).ConfigureAwait (false);

				ProcessCloseResponse (ic, expunge);
			}

			Close ();
		}

		ImapCommand QueueGetCreatedFolderCommand (string encodedName, CancellationToken cancellationToken)
		{
			var ic = new ImapCommand (Engine, cancellationToken, null, "LIST \"\" %S\r\n", encodedName);
			ic.RegisterUntaggedHandler ("LIST", ImapUtils.UntaggedListHandler);
			ic.UserData = new List<ImapFolder> ();

			Engine.QueueCommand (ic);

			return ic;
		}

		IMailFolder? ProcessGetCreatedFolderResponse (ImapCommand ic, string encodedName, string? id, bool specialUse)
		{
			var list = (List<ImapFolder>) ic.UserData!;
			ImapFolder? folder;

			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("LIST");

			if ((folder = ImapEngine.GetFolder (list, encodedName)) != null) {
				folder.ParentFolder = this;
				folder.Id = id;

				if (specialUse)
					Engine.AssignSpecialFolder (folder);

				Engine.OnFolderCreated (folder);
			}

			return folder;
		}

		ImapCommand QueueCreateCommand (string name, bool isMessageFolder, CancellationToken cancellationToken, out string encodedName)
		{
			if (name == null)
				throw new ArgumentNullException (nameof (name));

			if (!ImapEngine.IsValidMailboxName (name, DirectorySeparator))
				throw new ArgumentException ("The name is not a legal folder name.", nameof (name));

			CheckState (false, false);

			if (!string.IsNullOrEmpty (FullName) && DirectorySeparator == '\0')
				throw new InvalidOperationException ("Cannot create child folders.");

			var fullName = !string.IsNullOrEmpty (FullName) ? FullName + DirectorySeparator + name : name;
			encodedName = Engine.EncodeMailboxName (fullName);
			var createName = encodedName;

			if (!isMessageFolder && Engine.QuirksMode != ImapQuirksMode.GMail)
				createName += DirectorySeparator;

			return Engine.QueueCommand (cancellationToken, null, "CREATE %S\r\n", createName);
		}

		MailboxIdResponseCode? ProcessCreateResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			if (ic.Response != ImapCommandResponse.Ok && ic.GetResponseCode (ImapResponseCodeType.AlreadyExists) == null)
				throw ImapCommandException.Create ("CREATE", ic);

			return ic.GetResponseCode (ImapResponseCodeType.MailboxId) as MailboxIdResponseCode;
		}

		IMailFolder? Create (ImapCommand ic, string encodedName, bool specialUse, CancellationToken cancellationToken)
		{
			Engine.Run (ic);

			var mailboxIdResponseCode = ProcessCreateResponse (ic);
			var id = mailboxIdResponseCode?.MailboxId;

			ic = QueueGetCreatedFolderCommand (encodedName, cancellationToken);

			Engine.Run (ic);

			return ProcessGetCreatedFolderResponse (ic, encodedName, id, specialUse);
		}

		async Task<IMailFolder?> CreateAsync (ImapCommand ic, string encodedName, bool specialUse, CancellationToken cancellationToken)
		{
			await Engine.RunAsync (ic).ConfigureAwait (false);

			var mailboxIdResponseCode = ProcessCreateResponse (ic);
			var id = mailboxIdResponseCode?.MailboxId;

			ic = QueueGetCreatedFolderCommand (encodedName, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			return ProcessGetCreatedFolderResponse (ic, encodedName, id, specialUse);
		}

		/// <summary>
		/// Create a new subfolder with the given name.
		/// </summary>
		/// <remarks>
		/// Creates a new subfolder with the given name.
		/// </remarks>
		/// <returns>The created folder.</returns>
		/// <param name="name">The name of the folder to create.</param>
		/// <param name="isMessageFolder"><see langword="true" /> if the folder will be used to contain messages; otherwise, <see langword="false" />.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="name"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="name"/> is empty or invalid.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The <see cref="MailFolder.DirectorySeparator"/> is nil, and thus child folders cannot be created.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override IMailFolder? Create (string name, bool isMessageFolder, CancellationToken cancellationToken = default)
		{
			var ic = QueueCreateCommand (name, isMessageFolder, cancellationToken, out var encodedName);

			return Create (ic, encodedName, false, cancellationToken);
		}

		/// <summary>
		/// Asynchronously create a new subfolder with the given name.
		/// </summary>
		/// <remarks>
		/// Creates a new subfolder with the given name.
		/// </remarks>
		/// <returns>The created folder.</returns>
		/// <param name="name">The name of the folder to create.</param>
		/// <param name="isMessageFolder"><see langword="true" /> if the folder will be used to contain messages; otherwise, <see langword="false" />.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="name"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="name"/> is empty or invalid.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The <see cref="MailFolder.DirectorySeparator"/> is nil, and thus child folders cannot be created.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<IMailFolder?> CreateAsync (string name, bool isMessageFolder, CancellationToken cancellationToken = default)
		{
			var ic = QueueCreateCommand (name, isMessageFolder, cancellationToken, out var encodedName);

			return CreateAsync (ic, encodedName, false, cancellationToken);
		}

		ImapCommand QueueCreateCommand (string name, IEnumerable<SpecialFolder> specialUses, CancellationToken cancellationToken, out string encodedName)
		{
			if (name == null)
				throw new ArgumentNullException (nameof (name));

			if (!ImapEngine.IsValidMailboxName (name, DirectorySeparator))
				throw new ArgumentException ("The name is not a legal folder name.", nameof (name));

			if (specialUses == null)
				throw new ArgumentNullException (nameof (specialUses));

			CheckState (false, false);

			if (!string.IsNullOrEmpty (FullName) && DirectorySeparator == '\0')
				throw new InvalidOperationException ("Cannot create child folders.");

			if (!Engine.Capabilities.Contains (ImapCapability.CreateSpecialUse))
				throw new NotSupportedException ("The IMAP server does not support the CREATE-SPECIAL-USE extension.");

			var uses = new StringBuilder ();
			uint used = 0;

			foreach (var use in specialUses) {
				var bit = (uint) (1 << ((int) use));

				if ((used & bit) != 0)
					continue;

				used |= bit;

				if (uses.Length > 0)
					uses.Append (' ');

				switch (use) {
				case SpecialFolder.All:       uses.Append ("\\All"); break;
				case SpecialFolder.Archive:   uses.Append ("\\Archive"); break;
				case SpecialFolder.Drafts:    uses.Append ("\\Drafts"); break;
				case SpecialFolder.Flagged:   uses.Append ("\\Flagged"); break;
				case SpecialFolder.Important: uses.Append ("\\Important"); break;
				case SpecialFolder.Junk:      uses.Append ("\\Junk"); break;
				case SpecialFolder.Sent:      uses.Append ("\\Sent"); break;
				case SpecialFolder.Trash:     uses.Append ("\\Trash"); break;
				default: if (uses.Length > 0) uses.Length--; break;
				}
			}

			var fullName = !string.IsNullOrEmpty (FullName) ? FullName + DirectorySeparator + name : name;
			encodedName = Engine.EncodeMailboxName (fullName);
			string command;

			if (uses.Length > 0)
				command = string.Format ("CREATE %S (USE ({0}))\r\n", uses);
			else
				command = "CREATE %S\r\n";

			return Engine.QueueCommand (cancellationToken, null, command, encodedName);
		}

		/// <summary>
		/// Create a new subfolder with the given name.
		/// </summary>
		/// <remarks>
		/// Creates a new subfolder with the given name.
		/// </remarks>
		/// <returns>The created folder.</returns>
		/// <param name="name">The name of the folder to create.</param>
		/// <param name="specialUses">A list of special uses for the folder being created.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="name"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="specialUses"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="name"/> is empty or invalid.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The <see cref="MailFolder.DirectorySeparator"/> is nil, and thus child folders cannot be created.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the CREATE-SPECIAL-USE extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override IMailFolder? Create (string name, IEnumerable<SpecialFolder> specialUses, CancellationToken cancellationToken = default)
		{
			var ic = QueueCreateCommand (name, specialUses, cancellationToken, out var encodedName);

			return Create (ic, encodedName, true, cancellationToken);
		}

		/// <summary>
		/// Asynchronously create a new subfolder with the given name.
		/// </summary>
		/// <remarks>
		/// Creates a new subfolder with the given name.
		/// </remarks>
		/// <returns>The created folder.</returns>
		/// <param name="name">The name of the folder to create.</param>
		/// <param name="specialUses">A list of special uses for the folder being created.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="name"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="specialUses"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="name"/> is empty or invalid.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The <see cref="MailFolder.DirectorySeparator"/> is nil, and thus child folders cannot be created.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the CREATE-SPECIAL-USE extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task<IMailFolder?> CreateAsync (string name, IEnumerable<SpecialFolder> specialUses, CancellationToken cancellationToken = default)
		{
			var ic = QueueCreateCommand (name, specialUses, cancellationToken, out var encodedName);

			return CreateAsync (ic, encodedName, true, cancellationToken);
		}

		ImapCommand QueueRenameCommand (IMailFolder parent, string name, CancellationToken cancellationToken, out string encodedName)
		{
			if (parent == null)
				throw new ArgumentNullException (nameof (parent));

			if (object.ReferenceEquals (parent, this))
				throw new ArgumentException ("Cannot rename a folder using itself as the new parent folder.", nameof (parent));

			if (parent is not ImapFolder || ((ImapFolder) parent).Engine != Engine)
				throw new ArgumentException ("The parent folder does not belong to this ImapClient.", nameof (parent));

			if (name == null)
				throw new ArgumentNullException (nameof (name));

			if (!ImapEngine.IsValidMailboxName (name, DirectorySeparator))
				throw new ArgumentException ("The name is not a legal folder name.", nameof (name));

			if (IsNamespace || (Attributes & FolderAttributes.Inbox) != 0)
				throw new InvalidOperationException ("Cannot rename this folder.");

			CheckState (false, false);

			string newFullName;

			if (!string.IsNullOrEmpty (parent.FullName))
				newFullName = parent.FullName + parent.DirectorySeparator + name;
			else
				newFullName = name;

			encodedName = Engine.EncodeMailboxName (newFullName);

			return Engine.QueueCommand (cancellationToken, null, "RENAME %F %S\r\n", this, encodedName);
		}

		void ProcessRenameResponse (ImapCommand ic, IMailFolder parent, string name, string encodedName)
		{
			var oldFullName = FullName;

			ProcessResponseCodes (ic, this);

			ic.ThrowIfNotOk ("RENAME");

			Engine.FolderCache.Remove (EncodedName);
			Engine.FolderCache[encodedName] = this;

			ParentFolder = parent;

			FullName = Engine.DecodeMailboxName (encodedName);
			EncodedName = encodedName;
			Name = name;

			Reset ();

			if (Engine.Selected == this) {
				Engine.State = ImapEngineState.Authenticated;
				Engine.Selected = null;
				OnClosed ();
			}

			OnRenamed (oldFullName, FullName);
		}

		/// <summary>
		/// Rename the folder to exist with a new name under a new parent folder.
		/// </summary>
		/// <remarks>
		/// Renames the folder to exist with a new name under a new parent folder.
		/// </remarks>
		/// <param name="parent">The new parent folder.</param>
		/// <param name="name">The new name of the folder.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="parent"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="name"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="parent"/> does not belong to the <see cref="ImapClient"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="name"/> is not a legal folder name.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The folder cannot be renamed (it is either a namespace or the Inbox).
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void Rename (IMailFolder parent, string name, CancellationToken cancellationToken = default)
		{
			var ic = QueueRenameCommand (parent, name, cancellationToken, out var encodedName);

			Engine.Run (ic);

			ProcessRenameResponse (ic, parent, name, encodedName);
		}

		/// <summary>
		/// Asynchronously rename the folder to exist with a new name under a new parent folder.
		/// </summary>
		/// <remarks>
		/// Renames the folder to exist with a new name under a new parent folder.
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="parent">The new parent folder.</param>
		/// <param name="name">The new name of the folder.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="parent"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="name"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="parent"/> does not belong to the <see cref="ImapClient"/>.</para>
		/// <para>-or-</para>
		/// <para><paramref name="name"/> is not a legal folder name.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The folder cannot be renamed (it is either a namespace or the Inbox).
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task RenameAsync (IMailFolder parent, string name, CancellationToken cancellationToken = default)
		{
			var ic = QueueRenameCommand (parent, name, cancellationToken, out var encodedName);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessRenameResponse (ic, parent, name, encodedName);
		}

		ImapCommand QueueDeleteCommand (CancellationToken cancellationToken)
		{
			if (IsNamespace || (Attributes & FolderAttributes.Inbox) != 0)
				throw new InvalidOperationException ("Cannot delete this folder.");

			CheckState (false, false);

			return Engine.QueueCommand (cancellationToken, null, "DELETE %F\r\n", this);
		}

		void ProcessDeleteResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, this);

			ic.ThrowIfNotOk ("DELETE");

			Reset ();

			if (Engine.Selected == this) {
				Engine.State = ImapEngineState.Authenticated;
				Engine.Selected = null;
				OnClosed ();
			}

			Attributes |= FolderAttributes.NonExistent;
			OnDeleted ();
		}

		/// <summary>
		/// Delete the folder on the IMAP server.
		/// </summary>
		/// <remarks>
		/// <para>Deletes the folder on the IMAP server.</para>
		/// <note type="note">This method will not delete any child folders.</note>
		/// </remarks>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The folder cannot be deleted (it is either a namespace or the Inbox).
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void Delete (CancellationToken cancellationToken = default)
		{
			var ic = QueueDeleteCommand (cancellationToken);

			Engine.Run (ic);

			ProcessDeleteResponse (ic);
		}

		/// <summary>
		/// Asynchronously delete the folder on the IMAP server.
		/// </summary>
		/// <remarks>
		/// <para>Deletes the folder on the IMAP server.</para>
		/// <note type="note">This method will not delete any child folders.</note>
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// The folder cannot be deleted (it is either a namespace or the Inbox).
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task DeleteAsync (CancellationToken cancellationToken = default)
		{
			var ic = QueueDeleteCommand (cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessDeleteResponse (ic);
		}

		ImapCommand QueueSubscribeCommand (CancellationToken cancellationToken)
		{
			CheckState (false, false);

			return Engine.QueueCommand (cancellationToken, null, "SUBSCRIBE %F\r\n", this);
		}

		void ProcessSubscribeResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("SUBSCRIBE");

			if ((Attributes & FolderAttributes.Subscribed) == 0) {
				Attributes |= FolderAttributes.Subscribed;

				OnSubscribed ();
			}
		}

		/// <summary>
		/// Subscribe the folder.
		/// </summary>
		/// <remarks>
		/// Subscribes the folder.
		/// </remarks>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void Subscribe (CancellationToken cancellationToken = default)
		{
			var ic = QueueSubscribeCommand (cancellationToken);

			Engine.Run (ic);

			ProcessSubscribeResponse (ic);
		}

		/// <summary>
		/// Asynchronously subscribe the folder.
		/// </summary>
		/// <remarks>
		/// Subscribes the folder.
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task SubscribeAsync (CancellationToken cancellationToken = default)
		{
			var ic = QueueSubscribeCommand (cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessSubscribeResponse (ic);
		}

		ImapCommand QueueUnsubscribeCommand (CancellationToken cancellationToken)
		{
			CheckState (false, false);

			return Engine.QueueCommand (cancellationToken, null, "UNSUBSCRIBE %F\r\n", this);
		}

		void ProcessUnsubscribeResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("UNSUBSCRIBE");

			if ((Attributes & FolderAttributes.Subscribed) != 0) {
				Attributes &= ~FolderAttributes.Subscribed;

				OnUnsubscribed ();
			}
		}

		/// <summary>
		/// Unsubscribe the folder.
		/// </summary>
		/// <remarks>
		/// Unsubscribes the folder.
		/// </remarks>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void Unsubscribe (CancellationToken cancellationToken = default)
		{
			var ic = QueueUnsubscribeCommand (cancellationToken);

			Engine.Run (ic);

			ProcessUnsubscribeResponse (ic);
		}

		/// <summary>
		/// Asynchronously unsubscribe the folder.
		/// </summary>
		/// <remarks>
		/// Unsubscribes the folder.
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task UnsubscribeAsync (CancellationToken cancellationToken = default)
		{
			var ic = QueueUnsubscribeCommand (cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessUnsubscribeResponse (ic);
		}

		bool TryQueueGetSubfoldersCommand (StatusItems items, bool subscribedOnly, CancellationToken cancellationToken, [NotNullWhen (true)] out ImapCommand? ic, [NotNullWhen (true)] out List<ImapFolder>? list, out bool status)
		{
			CheckState (false, false);

			// Any folder with a nil directory separator cannot have children.
			if (DirectorySeparator == '\0') {
				status = false;
				list = null;
				ic = null;
				return false;
			}

			// Note: folder names can contain wildcards (including '*' and '%'), so replace '*' with '%'
			// in order to reduce the list of folders returned by our LIST command.
			var pattern = new StringBuilder (EncodedName.Length + 2);
			pattern.Append (EncodedName);
			for (int i = 0; i < pattern.Length; i++) {
				if (pattern[i] == '*')
					pattern[i] = '%';
			}
			if (pattern.Length > 0)
				pattern.Append (DirectorySeparator);
			pattern.Append ('%');

			status = items != StatusItems.None;
			list = new List<ImapFolder> ();

			var command = new StringBuilder ();
			var returnsSubscribed = false;
			var lsub = subscribedOnly;

			if (subscribedOnly) {
				if (Engine.Capabilities.Contains (ImapCapability.ListExtended)) {
					command.Append ("LIST (SUBSCRIBED)");
					returnsSubscribed = true;
					lsub = false;
				} else {
					command.Append ("LSUB");
				}
			} else {
				command.Append ("LIST");
			}

			command.Append (" \"\" %S");

			if (!lsub) {
				if (items != StatusItems.None && Engine.Capabilities.Contains (ImapCapability.ListStatus)) {
					command.Append (" RETURN (");

					if (Engine.Capabilities.Contains (ImapCapability.ListExtended)) {
						if (!subscribedOnly) {
							command.Append ("SUBSCRIBED ");
							returnsSubscribed = true;
						}
						command.Append ("CHILDREN ");
					}

					command.Append ("STATUS (");
					command.Append (Engine.GetStatusQuery (items));
					command.Append ("))");
					status = false;
				} else if (Engine.Capabilities.Contains (ImapCapability.ListExtended)) {
					command.Append (" RETURN (");
					if (!subscribedOnly) {
						command.Append ("SUBSCRIBED ");
						returnsSubscribed = true;
					}
					command.Append ("CHILDREN");
					command.Append (')');
				}
			}

			command.Append ("\r\n");

			ic = new ImapCommand (Engine, cancellationToken, null, command.ToString (), pattern.ToString ());
			ic.RegisterUntaggedHandler (lsub ? "LSUB" : "LIST", ImapUtils.UntaggedListHandler);
			ic.ListReturnsSubscribed = returnsSubscribed;
			ic.UserData = list;
			ic.Lsub = lsub;

			Engine.QueueCommand (ic);

			return true;
		}

		IList<IMailFolder> ProcessGetSubfoldersResponse (ImapCommand ic, List<ImapFolder> list, out bool unparented)
		{
			// Note: Due to the fact that folders can contain wildcards in them, we'll need to
			// filter out any folders that are not children of this folder.
			var prefix = FullName.Length > 0 ? FullName + DirectorySeparator : string.Empty;
			prefix = ImapUtils.CanonicalizeMailboxName (prefix, DirectorySeparator);
			var children = new List<IMailFolder> ();
			unparented = false;

			foreach (var folder in list) {
				var canonicalFullName = ImapUtils.CanonicalizeMailboxName (folder.FullName, folder.DirectorySeparator);
				var canonicalName = ImapUtils.IsInbox (folder.FullName) ? "INBOX" : folder.Name;

				if (!canonicalFullName.StartsWith (prefix, StringComparison.Ordinal)) {
					unparented |= folder.ParentFolder == null;
					continue;
				}

				if (string.Compare (canonicalFullName, prefix.Length, canonicalName, 0, canonicalName.Length, StringComparison.Ordinal) != 0) {
					unparented |= folder.ParentFolder == null;
					continue;
				}

				folder.ParentFolder = this;
				children.Add (folder);
			}

			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk (ic.Lsub ? "LSUB" : "LIST");

			return children;
		}

		/// <summary>
		/// Get the subfolders.
		/// </summary>
		/// <remarks>
		/// Gets the subfolders.
		/// </remarks>
		/// <returns>The subfolders.</returns>
		/// <param name="items">The status items to pre-populate.</param>
		/// <param name="subscribedOnly">If set to <see langword="true" />, only subscribed folders will be listed.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override IList<IMailFolder> GetSubfolders (StatusItems items, bool subscribedOnly = false, CancellationToken cancellationToken = default)
		{
			if (!TryQueueGetSubfoldersCommand (items, subscribedOnly, cancellationToken, out var ic, out var list, out var status))
				return Array.Empty<IMailFolder> ();

			Engine.Run (ic);

			var children = ProcessGetSubfoldersResponse (ic, list, out var unparented);

			// Note: if any folders returned in the LIST command are unparented, have the ImapEngine look up their
			// parent folders now so that they are not left in an inconsistent state.
			if (unparented)
				Engine.LookupParentFolders (list, cancellationToken);

			if (status) {
				for (int i = 0; i < children.Count; i++) {
					if (children[i].Exists)
						((ImapFolder) children[i]).Status (items, false, cancellationToken);
				}
			}

			return children;
		}

		/// <summary>
		/// Asynchronously get the subfolders.
		/// </summary>
		/// <remarks>
		/// Gets the subfolders.
		/// </remarks>
		/// <returns>The subfolders.</returns>
		/// <param name="items">The status items to pre-populate.</param>
		/// <param name="subscribedOnly">If set to <see langword="true" />, only subscribed folders will be listed.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<IList<IMailFolder>> GetSubfoldersAsync (StatusItems items, bool subscribedOnly = false, CancellationToken cancellationToken = default)
		{
			if (!TryQueueGetSubfoldersCommand (items, subscribedOnly, cancellationToken, out var ic, out var list, out var status))
				return Array.Empty<IMailFolder> ();

			await Engine.RunAsync (ic).ConfigureAwait (false);

			var children = ProcessGetSubfoldersResponse (ic, list, out var unparented);

			// Note: if any folders returned in the LIST command are unparented, have the ImapEngine look up their
			// parent folders now so that they are not left in an inconsistent state.
			if (unparented)
				await Engine.LookupParentFoldersAsync (list, cancellationToken).ConfigureAwait (false);

			if (status) {
				for (int i = 0; i < children.Count; i++) {
					if (children[i].Exists)
						await ((ImapFolder) children[i]).StatusAsync (items, false, cancellationToken).ConfigureAwait (false);
				}
			}

			return children;
		}

		bool TryQueueGetSubfolderCommand (string name, CancellationToken cancellationToken, [NotNullWhen (true)] out ImapCommand? ic, [NotNullWhen (true)] out List<ImapFolder>? list, [NotNullWhen (true)] out string? fullName, [NotNullWhen (true)] out string? encodedName, out ImapFolder? folder)
		{
			if (name == null)
				throw new ArgumentNullException (nameof (name));

			if (!ImapEngine.IsValidMailboxName (name, DirectorySeparator))
				throw new ArgumentException ("The name of the subfolder is invalid.", nameof (name));

			CheckState (false, false);

			// Any folder with a nil directory separator cannot have children.
			if (DirectorySeparator == '\0') {
				encodedName = null;
				fullName = null;
				folder = null;
				list = null;
				ic = null;
				return false;
			}

			fullName = FullName.Length > 0 ? FullName + DirectorySeparator + name : name;
			encodedName = Engine.EncodeMailboxName (fullName);

			if (Engine.TryGetCachedFolder (encodedName, out folder)) {
				list = null;
				ic = null;
				return false;
			}

			// Note: folder names can contain wildcards (including '*' and '%'), so replace '*' with '%'
			// in order to reduce the list of folders returned by our LIST command.
			var pattern = encodedName.Replace ('*', '%');

			ic = new ImapCommand (Engine, cancellationToken, null, "LIST \"\" %S\r\n", pattern);
			ic.RegisterUntaggedHandler ("LIST", ImapUtils.UntaggedListHandler);
			ic.UserData = list = new List<ImapFolder> ();

			Engine.QueueCommand (ic);

			return true;
		}

		ImapFolder? ProcessGetSubfolderResponse (ImapCommand ic, List<ImapFolder> list, string encodedName)
		{
			ImapFolder? folder;

			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("LIST");

			if ((folder = ImapEngine.GetFolder (list, encodedName)) != null)
				folder.ParentFolder = this;

			return folder;
		}

		/// <summary>
		/// Get the specified subfolder.
		/// </summary>
		/// <remarks>
		/// Gets the specified subfolder.
		/// </remarks>
		/// <returns>The subfolder.</returns>
		/// <param name="name">The name of the subfolder.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="name"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="name"/> is either an empty string or contains the <see cref="MailFolder.DirectorySeparator"/>.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The requested folder could not be found.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override IMailFolder GetSubfolder (string name, CancellationToken cancellationToken = default)
		{
			if (!TryQueueGetSubfolderCommand (name, cancellationToken, out var ic, out var list, out var fullName, out var encodedName, out var folder))
				return folder ?? throw new FolderNotFoundException (name);

			Engine.Run (ic);

			folder = ProcessGetSubfolderResponse (ic, list, encodedName);

			if (list.Count > 1 || folder == null) {
				// Note: if any folders returned in the LIST command are unparented, have the ImapEngine look up their
				// parent folders now so that they are not left in an inconsistent state.
				Engine.LookupParentFolders (list, cancellationToken);
			}

			if (folder == null)
				throw new FolderNotFoundException (fullName);

			return folder;
		}

		/// <summary>
		/// Asynchronously get the specified subfolder.
		/// </summary>
		/// <remarks>
		/// Gets the specified subfolder.
		/// </remarks>
		/// <returns>The subfolder.</returns>
		/// <param name="name">The name of the subfolder.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="name"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <paramref name="name"/> is either an empty string or contains the <see cref="MailFolder.DirectorySeparator"/>.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The requested folder could not be found.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<IMailFolder> GetSubfolderAsync (string name, CancellationToken cancellationToken = default)
		{
			if (!TryQueueGetSubfolderCommand (name, cancellationToken, out var ic, out var list, out var fullName, out var encodedName, out var folder))
				return folder ?? throw new FolderNotFoundException (name);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			folder = ProcessGetSubfolderResponse (ic, list, encodedName);

			if (list.Count > 1 || folder == null) {
				// Note: if any folders returned in the LIST command are unparented, have the ImapEngine look up their
				// parent folders now so that they are not left in an inconsistent state.
				await Engine.LookupParentFoldersAsync (list, cancellationToken).ConfigureAwait (false);
			}

			if (folder == null)
				throw new FolderNotFoundException (fullName);

			return folder;
		}

		// rfc9051 removed the CHECK command and instructs clients to use NOOP instead.
		string CheckCommandName => Engine.ProtocolVersion == ImapProtocolVersion.IMAP4rev2 ? "NOOP" : "CHECK";

		ImapCommand QueueCheckCommand (CancellationToken cancellationToken)
		{
			CheckState (true, false);

			return Engine.QueueCommand (cancellationToken, this, CheckCommandName + "\r\n");
		}

		void ProcessCheckResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk (CheckCommandName);
		}

		/// <summary>
		/// Force the server to sync its in-memory state with its disk state.
		/// </summary>
		/// <remarks>
		/// <para>The <c>CHECK</c> command forces the IMAP server to sync its
		/// in-memory state with its disk state.</para>
		/// <para>For more information about the <c>CHECK</c> command, see
		/// <a href="https://tools.ietf.org/html/rfc3501#section-6.4.1">rfc3501</a>.</para>
		/// <para>Since the <c>CHECK</c> command was removed in IMAP4rev2, the <c>NOOP</c> command is sent instead when
		/// IMAP4rev2 is in use (as recommended by <a href="https://tools.ietf.org/html/rfc9051">rfc9051</a>).</para>
		/// </remarks>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void Check (CancellationToken cancellationToken = default)
		{
			var ic = QueueCheckCommand (cancellationToken);

			Engine.Run (ic);

			ProcessCheckResponse (ic);
		}

		/// <summary>
		/// Asynchronously force the server to sync its in-memory state with its disk state.
		/// </summary>
		/// <remarks>
		/// <para>The <c>CHECK</c> command forces the IMAP server to sync its
		/// in-memory state with its disk state.</para>
		/// <para>For more information about the <c>CHECK</c> command, see
		/// <a href="https://tools.ietf.org/html/rfc3501#section-6.4.1">rfc3501</a>.</para>
		/// <para>Since the <c>CHECK</c> command was removed in IMAP4rev2, the <c>NOOP</c> command is sent instead when
		/// IMAP4rev2 is in use (as recommended by <a href="https://tools.ietf.org/html/rfc9051">rfc9051</a>).</para>
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task CheckAsync (CancellationToken cancellationToken = default)
		{
			var ic = QueueCheckCommand (cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessCheckResponse (ic);
		}

		ImapCommand? QueueStatusCommand (StatusItems items, CancellationToken cancellationToken)
		{
			if (!Engine.Capabilities.Contains (ImapCapability.Status))
				throw new NotSupportedException ("The IMAP server does not support the STATUS command.");

			CheckState (false, false);

			if (items == StatusItems.None)
				return null;

			var command = string.Format ("STATUS %F ({0})\r\n", Engine.GetStatusQuery (items));

			return Engine.QueueCommand (cancellationToken, null, command, this);
		}

		void ProcessStatusResponse (ImapCommand ic, bool throwNotFound)
		{
			ProcessResponseCodes (ic, this, throwNotFound);

			ic.ThrowIfNotOk ("STATUS");
		}

		internal void Status (StatusItems items, bool throwNotFound, CancellationToken cancellationToken)
		{
			var ic = QueueStatusCommand (items, cancellationToken);

			if (ic == null)
				return;

			Engine.Run (ic);

			ProcessStatusResponse (ic, throwNotFound);
		}

		internal async Task StatusAsync (StatusItems items, bool throwNotFound, CancellationToken cancellationToken)
		{
			var ic = QueueStatusCommand (items, cancellationToken);

			if (ic == null)
				return;

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessStatusResponse (ic, throwNotFound);
		}

		/// <summary>
		/// Update the values of the specified items.
		/// </summary>
		/// <remarks>
		/// <para>Updates the values of the specified items.</para>
		/// <para>The <see cref="Status(StatusItems, System.Threading.CancellationToken)"/> method
		/// MUST NOT be used on a folder that is already in the opened state. Instead, other ways
		/// of getting the desired information should be used.</para>
		/// <para>For example, a common use for the <see cref="Status(StatusItems,System.Threading.CancellationToken)"/>
		/// method is to get the number of unread messages in the folder. When the folder is open, however, it is
		/// possible to use the <see cref="MailFolder.Search(MailKit.Search.SearchQuery, System.Threading.CancellationToken)"/>
		/// method to query for the list of unread messages.</para>
		/// <para>For more information about the <c>STATUS</c> command, see
		/// <a href="https://tools.ietf.org/html/rfc3501#section-6.3.10">rfc3501</a>.</para>
		/// </remarks>
		/// <param name="items">The items to update.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the STATUS command.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void Status (StatusItems items, CancellationToken cancellationToken = default)
		{
			Status (items, true, cancellationToken);
		}

		/// <summary>
		/// Asynchronously update the values of the specified items.
		/// </summary>
		/// <remarks>
		/// <para>Updates the values of the specified items.</para>
		/// <para>The <see cref="Status(StatusItems, System.Threading.CancellationToken)"/> method
		/// MUST NOT be used on a folder that is already in the opened state. Instead, other ways
		/// of getting the desired information should be used.</para>
		/// <para>For example, a common use for the <see cref="Status(StatusItems,System.Threading.CancellationToken)"/>
		/// method is to get the number of unread messages in the folder. When the folder is open, however, it is
		/// possible to use the <see cref="MailFolder.Search(MailKit.Search.SearchQuery, System.Threading.CancellationToken)"/>
		/// method to query for the list of unread messages.</para>
		/// <para>For more information about the <c>STATUS</c> command, see
		/// <a href="https://tools.ietf.org/html/rfc3501#section-6.3.10">rfc3501</a>.</para>
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="items">The items to update.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the STATUS command.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override Task StatusAsync (StatusItems items, CancellationToken cancellationToken = default)
		{
			return StatusAsync (items, true, cancellationToken);
		}

		static void ParseAcl (ImapEngine engine, ImapCommand ic)
		{
			string format = string.Format (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ACL", "{0}");
			var acl = (AccessControlList) ic.UserData!;
			string name, rights;
			ImapToken token;

			// read the mailbox name
			ImapUtils.ReadFolderName (engine, format, false, ic.CancellationToken);

			do {
				name = ImapUtils.ReadStringToken (engine, format, ic.CancellationToken);
				rights = ImapUtils.ReadStringToken (engine, format, ic.CancellationToken);

				acl.Add (new AccessControl (name, rights));

				token = engine.PeekToken (ic.CancellationToken);
			} while (token.Type != ImapTokenType.Eoln);
		}

		static async Task ParseAclAsync (ImapEngine engine, ImapCommand ic)
		{
			string format = string.Format (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "ACL", "{0}");
			var acl = (AccessControlList) ic.UserData!;
			string name, rights;
			ImapToken token;

			// read the mailbox name
			await ImapUtils.ReadFolderNameAsync (engine, format, false, ic.CancellationToken).ConfigureAwait (false);

			do {
				name = await ImapUtils.ReadStringTokenAsync (engine, format, ic.CancellationToken).ConfigureAwait (false);
				rights = await ImapUtils.ReadStringTokenAsync (engine, format, ic.CancellationToken).ConfigureAwait (false);

				acl.Add (new AccessControl (name, rights));

				token = await engine.PeekTokenAsync (ic.CancellationToken).ConfigureAwait (false);
			} while (token.Type != ImapTokenType.Eoln);
		}

		static Task UntaggedAclHandler (ImapEngine engine, ImapCommand ic, int index, bool doAsync)
		{
			if (doAsync)
				return ParseAclAsync (engine, ic);

			ParseAcl (engine, ic);

			return Task.CompletedTask;
		}

		ImapCommand QueueGetAccessControlListCommand (CancellationToken cancellationToken)
		{
			if (!Engine.Capabilities.Contains (ImapCapability.Acl))
				throw new NotSupportedException ("The IMAP server does not support the ACL extension.");

			CheckState (false, false);

			var ic = new ImapCommand (Engine, cancellationToken, null, "GETACL %F\r\n", this);
			ic.RegisterUntaggedHandler ("ACL", UntaggedAclHandler);
			ic.UserData = new AccessControlList ();

			Engine.QueueCommand (ic);

			return ic;
		}

		AccessControlList ProcessGetAccessControlListResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("GETACL");

			return (AccessControlList) ic.UserData!;
		}

		/// <summary>
		/// Get the complete access control list for the folder.
		/// </summary>
		/// <remarks>
		/// Gets the complete access control list for the folder.
		/// </remarks>
		/// <returns>The access control list.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override AccessControlList GetAccessControlList (CancellationToken cancellationToken = default)
		{
			var ic = QueueGetAccessControlListCommand (cancellationToken);

			Engine.Run (ic);

			return ProcessGetAccessControlListResponse (ic);
		}

		/// <summary>
		/// Asynchronously get the complete access control list for the folder.
		/// </summary>
		/// <remarks>
		/// Gets the complete access control list for the folder.
		/// </remarks>
		/// <returns>The access control list.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override async Task<AccessControlList> GetAccessControlListAsync (CancellationToken cancellationToken = default)
		{
			var ic = QueueGetAccessControlListCommand (cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			return ProcessGetAccessControlListResponse (ic);
		}

		static void ParseListRights (ImapEngine engine, ImapCommand ic)
		{
			string format = string.Format (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "LISTRIGHTS", "{0}");
			var access = (AccessRights) ic.UserData!;
			ImapToken token;

			// read the mailbox name
			ImapUtils.ReadFolderName (engine, format, false, ic.CancellationToken);

			// read the identity name
			ImapUtils.ReadStringToken (engine, format, ic.CancellationToken);

			do {
				var rights = ImapUtils.ReadStringToken (engine, format, ic.CancellationToken);

				access.AddRange (rights);

				token = engine.PeekToken (ic.CancellationToken);
			} while (token.Type != ImapTokenType.Eoln);
		}

		static async Task ParseListRightsAsync (ImapEngine engine, ImapCommand ic)
		{
			string format = string.Format (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "LISTRIGHTS", "{0}");
			var access = (AccessRights) ic.UserData!;
			ImapToken token;

			// read the mailbox name
			await ImapUtils.ReadFolderNameAsync (engine, format, false, ic.CancellationToken).ConfigureAwait (false);

			// read the identity name
			await ImapUtils.ReadStringTokenAsync (engine, format, ic.CancellationToken).ConfigureAwait (false);

			do {
				var rights = await ImapUtils.ReadStringTokenAsync (engine, format, ic.CancellationToken).ConfigureAwait (false);

				access.AddRange (rights);

				token = await engine.PeekTokenAsync (ic.CancellationToken).ConfigureAwait (false);
			} while (token.Type != ImapTokenType.Eoln);
		}

		static Task UntaggedListRightsHandler (ImapEngine engine, ImapCommand ic, int index, bool doAsync)
		{
			if (doAsync)
				return ParseListRightsAsync (engine, ic);

			ParseListRights (engine, ic);

			return Task.CompletedTask;
		}

		ImapCommand QueueGetAccessRightsCommand (string name, CancellationToken cancellationToken)
		{
			if (name == null)
				throw new ArgumentNullException (nameof (name));

			if (!Engine.Capabilities.Contains (ImapCapability.Acl))
				throw new NotSupportedException ("The IMAP server does not support the ACL extension.");

			CheckState (false, false);

			var ic = new ImapCommand (Engine, cancellationToken, null, "LISTRIGHTS %F %S\r\n", this, name);
			ic.RegisterUntaggedHandler ("LISTRIGHTS", UntaggedListRightsHandler);
			ic.UserData = new AccessRights ();

			Engine.QueueCommand (ic);

			return ic;
		}

		AccessRights ProcessGetAccessRightsResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("LISTRIGHTS");

			return (AccessRights) ic.UserData!;
		}

		/// <summary>
		/// Get the access rights for a particular identifier.
		/// </summary>
		/// <remarks>
		/// Gets the access rights for a particular identifier.
		/// </remarks>
		/// <returns>The access rights.</returns>
		/// <param name="name">The identifier name.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="name"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override AccessRights GetAccessRights (string name, CancellationToken cancellationToken = default)
		{
			var ic = QueueGetAccessRightsCommand (name, cancellationToken);

			Engine.Run (ic);

			return ProcessGetAccessRightsResponse (ic);
		}

		/// <summary>
		/// Asynchronously get the access rights for a particular identifier.
		/// </summary>
		/// <remarks>
		/// Gets the access rights for a particular identifier.
		/// </remarks>
		/// <returns>The access rights.</returns>
		/// <param name="name">The identifier name.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="name"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override async Task<AccessRights> GetAccessRightsAsync (string name, CancellationToken cancellationToken = default)
		{
			var ic = QueueGetAccessRightsCommand (name, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			return ProcessGetAccessRightsResponse (ic);
		}

		static void ParseMyRights (ImapEngine engine, ImapCommand ic)
		{
			string format = string.Format (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "MYRIGHTS", "{0}");
			var access = (AccessRights) ic.UserData!;

			// read the mailbox name
			ImapUtils.ReadFolderName (engine, format, false, ic.CancellationToken);

			// read the access rights
			access.AddRange (ImapUtils.ReadStringToken (engine, format, ic.CancellationToken));
		}

		static async Task ParseMyRightsAsync (ImapEngine engine, ImapCommand ic)
		{
			string format = string.Format (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "MYRIGHTS", "{0}");
			var access = (AccessRights) ic.UserData!;

			// read the mailbox name
			await ImapUtils.ReadFolderNameAsync (engine, format, false, ic.CancellationToken).ConfigureAwait (false);

			// read the access rights
			access.AddRange (await ImapUtils.ReadStringTokenAsync (engine, format, ic.CancellationToken).ConfigureAwait (false));
		}

		static Task UntaggedMyRightsHandler (ImapEngine engine, ImapCommand ic, int index, bool doAsync)
		{
			if (doAsync)
				return ParseMyRightsAsync (engine, ic);

			ParseMyRights (engine, ic);

			return Task.CompletedTask;
		}

		ImapCommand QueueGetMyAccessRightsCommand (CancellationToken cancellationToken)
		{
			if (!Engine.Capabilities.Contains (ImapCapability.Acl))
				throw new NotSupportedException ("The IMAP server does not support the ACL extension.");

			CheckState (false, false);

			var ic = new ImapCommand (Engine, cancellationToken, null, "MYRIGHTS %F\r\n", this);
			ic.RegisterUntaggedHandler ("MYRIGHTS", UntaggedMyRightsHandler);
			ic.UserData = new AccessRights ();

			Engine.QueueCommand (ic);

			return ic;
		}

		AccessRights ProcessGetMyAccessRightsResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("MYRIGHTS");

			return (AccessRights) ic.UserData!;
		}

		/// <summary>
		/// Get the access rights for the current authenticated user.
		/// </summary>
		/// <remarks>
		/// Gets the access rights for the current authenticated user.
		/// </remarks>
		/// <returns>The access rights.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override AccessRights GetMyAccessRights (CancellationToken cancellationToken = default)
		{
			var ic = QueueGetMyAccessRightsCommand (cancellationToken);

			Engine.Run (ic);

			return ProcessGetMyAccessRightsResponse (ic);
		}

		/// <summary>
		/// Asynchronously get the access rights for the current authenticated user.
		/// </summary>
		/// <remarks>
		/// Gets the access rights for the current authenticated user.
		/// </remarks>
		/// <returns>The access rights.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override async Task<AccessRights> GetMyAccessRightsAsync (CancellationToken cancellationToken = default)
		{
			var ic = QueueGetMyAccessRightsCommand (cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			return ProcessGetMyAccessRightsResponse (ic);
		}

		ImapCommand QueueModifyAccessRightsCommand (string name, string action, AccessRights rights, CancellationToken cancellationToken)
		{
			if (name == null)
				throw new ArgumentNullException (nameof (name));

			if (rights == null)
				throw new ArgumentNullException (nameof (rights));

			if (action.Length != 0 && rights.Count == 0)
				throw new ArgumentException ("No rights were specified.", nameof (rights));

			if (!Engine.Capabilities.Contains (ImapCapability.Acl))
				throw new NotSupportedException ("The IMAP server does not support the ACL extension.");

			CheckState (false, false);

			return Engine.QueueCommand (cancellationToken, null, "SETACL %F %S %S\r\n", this, name, action + rights);
		}

		void ProcessModifyAccessRightsResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("SETACL");
		}

		/// <summary>
		/// Add access rights for the specified identity.
		/// </summary>
		/// <remarks>
		/// Adds the given access rights for the specified identity.
		/// </remarks>
		/// <param name="name">The identity name.</param>
		/// <param name="rights">The access rights.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="name"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="rights"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// No rights were specified.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override void AddAccessRights (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			var ic = QueueModifyAccessRightsCommand (name, "+", rights, cancellationToken);

			Engine.Run (ic);

			ProcessModifyAccessRightsResponse (ic);
		}

		/// <summary>
		/// Asynchronously add access rights for the specified identity.
		/// </summary>
		/// <remarks>
		/// Adds the given access rights for the specified identity.
		/// </remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="name">The identity name.</param>
		/// <param name="rights">The access rights.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="name"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="rights"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// No rights were specified.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override async Task AddAccessRightsAsync (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			var ic = QueueModifyAccessRightsCommand (name, "+", rights, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessModifyAccessRightsResponse (ic);
		}

		/// <summary>
		/// Remove access rights for the specified identity.
		/// </summary>
		/// <remarks>
		/// Removes the given access rights for the specified identity.
		/// </remarks>
		/// <param name="name">The identity name.</param>
		/// <param name="rights">The access rights.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="name"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="rights"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// No rights were specified.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override void RemoveAccessRights (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			var ic = QueueModifyAccessRightsCommand (name, "-", rights, cancellationToken);

			Engine.Run (ic);

			ProcessModifyAccessRightsResponse (ic);
		}

		/// <summary>
		/// Asynchronously remove access rights for the specified identity.
		/// </summary>
		/// <remarks>
		/// Removes the given access rights for the specified identity.
		/// </remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="name">The identity name.</param>
		/// <param name="rights">The access rights.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="name"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="rights"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// No rights were specified.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override async Task RemoveAccessRightsAsync (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			var ic = QueueModifyAccessRightsCommand (name, "-", rights, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessModifyAccessRightsResponse (ic);
		}

		/// <summary>
		/// Set the access rights for the specified identity.
		/// </summary>
		/// <remarks>
		/// Sets the access rights for the specified identity.
		/// </remarks>
		/// <param name="name">The identity name.</param>
		/// <param name="rights">The access rights.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="name"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="rights"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override void SetAccessRights (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			var ic = QueueModifyAccessRightsCommand (name, string.Empty, rights, cancellationToken);

			Engine.Run (ic);

			ProcessModifyAccessRightsResponse (ic);
		}

		/// <summary>
		/// Asynchronously get the access rights for the specified identity.
		/// </summary>
		/// <remarks>
		/// Sets the access rights for the specified identity.
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="name">The identity name.</param>
		/// <param name="rights">The access rights.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="name"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="rights"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override async Task SetAccessRightsAsync (string name, AccessRights rights, CancellationToken cancellationToken = default)
		{
			var ic = QueueModifyAccessRightsCommand (name, string.Empty, rights, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessModifyAccessRightsResponse (ic);
		}

		ImapCommand QueueRemoveAccessCommand (string name, CancellationToken cancellationToken)
		{
			if (name == null)
				throw new ArgumentNullException (nameof (name));

			if (!Engine.Capabilities.Contains (ImapCapability.Acl))
				throw new NotSupportedException ("The IMAP server does not support the ACL extension.");

			CheckState (false, false);

			return Engine.QueueCommand (cancellationToken, null, "DELETEACL %F %S\r\n", this, name);
		}

		void ProcessRemoveAccessResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("DELETEACL");
		}

		/// <summary>
		/// Remove all access rights for the given identity.
		/// </summary>
		/// <remarks>
		/// Removes all access rights for the given identity.
		/// </remarks>
		/// <param name="name">The identity name.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="name"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override void RemoveAccess (string name, CancellationToken cancellationToken = default)
		{
			var ic = QueueRemoveAccessCommand (name, cancellationToken);

			Engine.Run (ic);

			ProcessRemoveAccessResponse (ic);
		}

		/// <summary>
		/// Asynchronously remove all access rights for the given identity.
		/// </summary>
		/// <remarks>
		/// Removes all access rights for the given identity.
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="name">The identity name.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="name"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the ACL extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The command failed.
		/// </exception>
		public override async Task RemoveAccessAsync (string name, CancellationToken cancellationToken = default)
		{
			var ic = QueueRemoveAccessCommand (name, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessRemoveAccessResponse (ic);
		}

		ImapCommand QueueGetMetadataCommand (MetadataTag tag, CancellationToken cancellationToken)
		{
			CheckState (false, false);

			if (!Engine.Capabilities.Contains (ImapCapability.Metadata))
				throw new NotSupportedException ("The IMAP server does not support the METADATA extension.");

			var ic = new ImapCommand (Engine, cancellationToken, null, "GETMETADATA %F %S\r\n", this, tag.Id);
			ic.RegisterUntaggedHandler ("METADATA", ImapUtils.UntaggedMetadataHandler);
			var metadata = new MetadataCollection ();
			ic.UserData = metadata;

			Engine.QueueCommand (ic);

			return ic;
		}

		string? ProcessGetMetadataResponse (ImapCommand ic, MetadataTag tag)
		{
			var metadata = (MetadataCollection) ic.UserData!;

			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("GETMETADATA");

			string? value = null;

			for (int i = 0; i < metadata.Count; i++) {
				if (metadata[i].EncodedName == EncodedName && metadata[i].Tag.Id == tag.Id) {
					value = metadata[i].Value;
					metadata.RemoveAt (i);
					break;
				}
			}

			Engine.ProcessMetadataChanges (metadata);

			return value;
		}

		/// <summary>
		/// Get the specified metadata.
		/// </summary>
		/// <remarks>
		/// Gets the specified metadata.
		/// </remarks>
		/// <returns>The requested metadata value.</returns>
		/// <param name="tag">The metadata tag.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the METADATA extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override string? GetMetadata (MetadataTag tag, CancellationToken cancellationToken = default)
		{
			var ic = QueueGetMetadataCommand (tag, cancellationToken);

			Engine.Run (ic);

			return ProcessGetMetadataResponse (ic, tag);
		}

		/// <summary>
		/// Asynchronously get the specified metadata.
		/// </summary>
		/// <remarks>
		/// Gets the specified metadata.
		/// </remarks>
		/// <returns>The requested metadata value.</returns>
		/// <param name="tag">The metadata tag.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the METADATA extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<string?> GetMetadataAsync (MetadataTag tag, CancellationToken cancellationToken = default)
		{
			var ic = QueueGetMetadataCommand (tag, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			return ProcessGetMetadataResponse (ic, tag);
		}

		ImapCommand? QueueGetMetadataCommand (MetadataOptions options, IEnumerable<MetadataTag> tags, CancellationToken cancellationToken)
		{
			if (options == null)
				throw new ArgumentNullException (nameof (options));

			if (tags == null)
				throw new ArgumentNullException (nameof (tags));

			CheckState (false, false);

			if (!Engine.Capabilities.Contains (ImapCapability.Metadata))
				throw new NotSupportedException ("The IMAP server does not support the METADATA extension.");

			var command = new StringBuilder ("GETMETADATA %F");
			var args = new List<object> ();
			bool hasOptions = false;

			if (options.MaxSize.HasValue || options.Depth != 0) {
				command.Append (" (");
				if (options.MaxSize.HasValue) {
					command.Append ("MAXSIZE ");
					command.Append (options.MaxSize.Value.ToString (CultureInfo.InvariantCulture));
					command.Append (' ');
				}
				if (options.Depth > 0) {
					command.Append ("DEPTH ");
					command.Append (options.Depth == int.MaxValue ? "infinity" : "1");
					command.Append (' ');
				}
				command[command.Length - 1] = ')';
				command.Append (' ');
				hasOptions = true;
			}

			args.Add (this);

			int startIndex = command.Length;
			foreach (var tag in tags) {
				command.Append (" %S");
				args.Add (tag.Id);
			}

			if (hasOptions) {
				command[startIndex] = '(';
				command.Append (')');
			}

			command.Append ("\r\n");

			if (args.Count == 1)
				return null;

			var ic = new ImapCommand (Engine, cancellationToken, null, command.ToString (), args.ToArray ());
			ic.RegisterUntaggedHandler ("METADATA", ImapUtils.UntaggedMetadataHandler);
			ic.UserData = new MetadataCollection ();
			options.LongEntries = 0;

			Engine.QueueCommand (ic);

			return ic;
		}

		MetadataCollection ProcessGetMetadataResponse (ImapCommand ic, MetadataOptions options)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("GETMETADATA");

			var rc = ic.GetResponseCode (ImapResponseCodeType.Metadata);
			if (rc is MetadataResponseCode metadata && metadata.SubType == MetadataResponseCodeSubType.LongEntries)
				options.LongEntries = metadata.Value;

			return Engine.FilterMetadata ((MetadataCollection) ic.UserData!, EncodedName);
		}

		/// <summary>
		/// Get the specified metadata.
		/// </summary>
		/// <remarks>
		/// Gets the specified metadata.
		/// </remarks>
		/// <returns>The requested metadata.</returns>
		/// <param name="options">The metadata options.</param>
		/// <param name="tags">The metadata tags.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="tags"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the METADATA extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override MetadataCollection GetMetadata (MetadataOptions options, IEnumerable<MetadataTag> tags, CancellationToken cancellationToken = default)
		{
			var ic = QueueGetMetadataCommand (options, tags, cancellationToken);

			if (ic == null)
				return new MetadataCollection ();

			Engine.Run (ic);

			return ProcessGetMetadataResponse (ic, options);
		}

		/// <summary>
		/// Asynchronously get the specified metadata.
		/// </summary>
		/// <remarks>
		/// Gets the specified metadata.
		/// </remarks>
		/// <returns>The requested metadata.</returns>
		/// <param name="options">The metadata options.</param>
		/// <param name="tags">The metadata tags.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="tags"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the METADATA extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<MetadataCollection> GetMetadataAsync (MetadataOptions options, IEnumerable<MetadataTag> tags, CancellationToken cancellationToken = default)
		{
			var ic = QueueGetMetadataCommand (options, tags, cancellationToken);

			if (ic == null)
				return new MetadataCollection ();

			await Engine.RunAsync (ic).ConfigureAwait (false);

			return ProcessGetMetadataResponse (ic, options);
		}

		ImapCommand? QueueSetMetadataCommand (MetadataCollection metadata, CancellationToken cancellationToken)
		{
			if (metadata == null)
				throw new ArgumentNullException (nameof (metadata));

			CheckState (false, false);

			if (!Engine.Capabilities.Contains (ImapCapability.Metadata))
				throw new NotSupportedException ("The IMAP server does not support the METADATA extension.");

			if (metadata.Count == 0)
				return null;

			var command = new StringBuilder ("SETMETADATA %F (");
			var args = new List<object> {
				this
			};

			for (int i = 0; i < metadata.Count; i++) {
				if (i > 0)
					command.Append (' ');

				if (metadata[i].Value != null) {
					command.Append ("%S %S");
					args.Add (metadata[i].Tag.Id);
					args.Add (metadata[i].Value);
				} else {
					command.Append ("%S NIL");
					args.Add (metadata[i].Tag.Id);
				}
			}
			command.Append (")\r\n");

			var ic = new ImapCommand (Engine, cancellationToken, null, command.ToString (), args.ToArray ());

			Engine.QueueCommand (ic);

			return ic;
		}

		void ProcessSetMetadataResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("SETMETADATA");
		}

		/// <summary>
		/// Set the specified metadata.
		/// </summary>
		/// <remarks>
		/// Sets the specified metadata.
		/// </remarks>
		/// <param name="metadata">The metadata.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="metadata"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the METADATA extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void SetMetadata (MetadataCollection metadata, CancellationToken cancellationToken = default)
		{
			var ic = QueueSetMetadataCommand (metadata, cancellationToken);

			if (ic == null)
				return;

			Engine.Run (ic);

			ProcessSetMetadataResponse (ic);
		}

		/// <summary>
		/// Asynchronously set the specified metadata.
		/// </summary>
		/// <remarks>
		/// Sets the specified metadata.
		/// </remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="metadata">The metadata.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <paramref name="metadata"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the METADATA extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task SetMetadataAsync (MetadataCollection metadata, CancellationToken cancellationToken = default)
		{
			var ic = QueueSetMetadataCommand (metadata, cancellationToken);

			if (ic == null)
				return;

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessSetMetadataResponse (ic);
		}

		class Quota
		{
			public readonly List<FolderQuotaResource> Resources = new List<FolderQuotaResource> ();
		}

		class QuotaContext
		{
			public QuotaContext ()
			{
				Quotas = new Dictionary<string, Quota> ();
				QuotaRoots = new List<string> ();
			}

			public List<string> QuotaRoots {
				get; private set;
			}

			public Dictionary<string, Quota> Quotas {
				get; private set;
			}
		}

		// Note: rfc9208 defines quota values as number64 (0 to 2^63-1), but clamp out-of-range values rather than fail.
		static long ClampQuotaValue (ulong value)
		{
			return value > long.MaxValue ? long.MaxValue : (long) value;
		}

		static bool SupportsRfc9208Quota (ImapCapabilities capabilities)
		{
			return capabilities.Contains (ImapCapability.QuotaResourceStorage) ||
				capabilities.Contains (ImapCapability.QuotaResourceMessage) ||
				capabilities.Contains (ImapCapability.QuotaResourceMailbox) ||
				capabilities.Contains (ImapCapability.QuotaResourceAnnotationStorage);
		}

		static FolderQuota CreateFolderQuota (IMailFolder quotaRoot, Quota quota)
		{
			var folderQuota = new FolderQuota (quotaRoot);

			foreach (var resource in quota.Resources) {
				folderQuota.Resources[resource.Name] = resource;

				switch (resource.Name.ToUpperInvariant ()) {
				case "STORAGE":
					folderQuota.CurrentStorageSize = resource.Usage;
					folderQuota.StorageLimit = resource.Limit;
					break;
				case "MESSAGE":
					folderQuota.CurrentMessageCount = resource.Usage;
					folderQuota.MessageLimit = resource.Limit;
					break;
				case "MAILBOX":
					folderQuota.CurrentMailboxCount = resource.Usage;
					folderQuota.MailboxLimit = resource.Limit;
					break;
				case "ANNOTATION-STORAGE":
					folderQuota.CurrentAnnotationStorageSize = resource.Usage;
					folderQuota.AnnotationStorageLimit = resource.Limit;
					break;
				}
			}

			return folderQuota;
		}

		static void ParseQuotaRoot (ImapEngine engine, ImapCommand ic)
		{
			var format = string.Format (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "QUOTAROOT", "{0}");
			var ctx = (QuotaContext) ic.UserData!;

			// The first token should be the mailbox name
			ImapUtils.ReadFolderName (engine, format, false, ic.CancellationToken);

			// ...followed by 0 or more quota roots
			var token = engine.PeekToken (ImapStream.AtomSpecials, ic.CancellationToken);

			while (token.Type != ImapTokenType.Eoln) {
				var root = ImapUtils.ReadFolderName (engine, format, false, ic.CancellationToken);
				ctx.QuotaRoots.Add (root);

				token = engine.PeekToken (ImapStream.AtomSpecials, ic.CancellationToken);
			}
		}

		static async Task ParseQuotaRootAsync (ImapEngine engine, ImapCommand ic)
		{
			var format = string.Format (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "QUOTAROOT", "{0}");
			var ctx = (QuotaContext) ic.UserData!;

			// The first token should be the mailbox name
			await ImapUtils.ReadFolderNameAsync (engine, format, false, ic.CancellationToken).ConfigureAwait (false);

			// ...followed by 0 or more quota roots
			var token = await engine.PeekTokenAsync (ImapStream.AtomSpecials, ic.CancellationToken).ConfigureAwait (false);

			while (token.Type != ImapTokenType.Eoln) {
				var root = await ImapUtils.ReadFolderNameAsync (engine, format, false, ic.CancellationToken).ConfigureAwait (false);
				ctx.QuotaRoots.Add (root);

				token = await engine.PeekTokenAsync (ImapStream.AtomSpecials, ic.CancellationToken).ConfigureAwait (false);
			}
		}

		/// <summary>
		/// Handles an untagged QUOTAROOT response.
		/// </summary>
		/// <returns>An asynchronous task.</returns>
		/// <param name="engine">The IMAP engine.</param>
		/// <param name="ic">The IMAP command.</param>
		/// <param name="index">The index.</param>
		/// <param name="doAsync">Whether or not asynchronous IO methods should be used.</param>
		static Task UntaggedQuotaRootHandler (ImapEngine engine, ImapCommand ic, int index, bool doAsync)
		{
			if (doAsync)
				return ParseQuotaRootAsync (engine, ic);

			ParseQuotaRoot (engine, ic);

			return Task.CompletedTask;
		}

		static void ParseQuota (ImapEngine engine, ImapCommand ic)
		{
			var format = string.Format (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "QUOTA", "{0}");
			var quotaRoot = ImapUtils.ReadFolderName (engine, format, false, ic.CancellationToken);
			var ctx = (QuotaContext) ic.UserData!;
			var quota = new Quota ();

			var token = engine.ReadToken (ic.CancellationToken);

			ImapEngine.AssertToken (token, ImapTokenType.OpenParen, format, token);

			token = engine.PeekToken (ic.CancellationToken);

			while (token.Type != ImapTokenType.CloseParen) {
				ulong used, limit;
				string resource;

				token = engine.ReadToken (ic.CancellationToken);

				ImapEngine.AssertToken (token, ImapTokenType.Atom, format, token);

				resource = (string) token.Value;

				token = engine.ReadToken (ic.CancellationToken);

				// Note: We parse these quota values as UInt64 because GMail uses 64bit integer values.
				// See https://github.com/jstedfast/MailKit/issues/1602 for details.
				used = ImapEngine.ParseNumber64 (token, false, format, token);

				token = engine.ReadToken (ic.CancellationToken);

				// Note: We parse these quota values as UInt64 because GMail uses 64bit integer values.
				// See https://github.com/jstedfast/MailKit/issues/1602 for details.
				limit = ImapEngine.ParseNumber64 (token, false, format, token);

				quota.Resources.Add (new FolderQuotaResource (resource, ClampQuotaValue (used), ClampQuotaValue (limit)));

				token = engine.PeekToken (ic.CancellationToken);
			}

			// read the closing paren
			engine.ReadToken (ic.CancellationToken);

			ctx.Quotas[quotaRoot] = quota;
		}

		static async Task ParseQuotaAsync (ImapEngine engine, ImapCommand ic)
		{
			var format = string.Format (ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "QUOTA", "{0}");
			var quotaRoot = await ImapUtils.ReadFolderNameAsync (engine, format, false, ic.CancellationToken).ConfigureAwait (false);
			var ctx = (QuotaContext) ic.UserData!;
			var quota = new Quota ();

			var token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

			ImapEngine.AssertToken (token, ImapTokenType.OpenParen, format, token);

			token = await engine.PeekTokenAsync (ic.CancellationToken).ConfigureAwait (false);

			while (token.Type != ImapTokenType.CloseParen) {
				ulong used, limit;
				string resource;

				token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

				ImapEngine.AssertToken (token, ImapTokenType.Atom, format, token);

				resource = (string) token.Value;

				token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

				// Note: We parse these quota values as UInt64 because GMail uses 64bit integer values.
				// See https://github.com/jstedfast/MailKit/issues/1602 for details.
				used = ImapEngine.ParseNumber64 (token, false, format, token);

				token = await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

				// Note: We parse these quota values as UInt64 because GMail uses 64bit integer values.
				// See https://github.com/jstedfast/MailKit/issues/1602 for details.
				limit = ImapEngine.ParseNumber64 (token, false, format, token);

				quota.Resources.Add (new FolderQuotaResource (resource, ClampQuotaValue (used), ClampQuotaValue (limit)));

				token = await engine.PeekTokenAsync (ic.CancellationToken).ConfigureAwait (false);
			}

			// read the closing paren
			await engine.ReadTokenAsync (ic.CancellationToken).ConfigureAwait (false);

			ctx.Quotas[quotaRoot] = quota;
		}

		/// <summary>
		/// Handles an untagged QUOTA response.
		/// </summary>
		/// <returns>An asynchronous task.</returns>
		/// <param name="engine">The IMAP engine.</param>
		/// <param name="ic">The IMAP command.</param>
		/// <param name="index">The index.</param>
		/// <param name="doAsync">Whether or not asynchronous IO methods should be used.</param>
		static Task UntaggedQuotaHandler (ImapEngine engine, ImapCommand ic, int index, bool doAsync)
		{
			if (doAsync)
				return ParseQuotaAsync (engine, ic);

			ParseQuota (engine, ic);

			return Task.CompletedTask;
		}

		ImapCommand QueueGetQuotaCommand (CancellationToken cancellationToken)
		{
			CheckState (false, false);

			if (!Engine.Capabilities.Contains (ImapCapability.Quota))
				throw new NotSupportedException ("The IMAP server does not support the QUOTA extension.");

			var ic = new ImapCommand (Engine, cancellationToken, null, "GETQUOTAROOT %F\r\n", this);
			var ctx = new QuotaContext ();

			ic.RegisterUntaggedHandler ("QUOTAROOT", UntaggedQuotaRootHandler);
			ic.RegisterUntaggedHandler ("QUOTA", UntaggedQuotaHandler);
			ic.UserData = ctx;

			Engine.QueueCommand (ic);

			return ic;
		}

		bool TryProcessGetQuotaResponse (ImapCommand ic, [NotNullWhen (true)] out string? encodedName, [NotNullWhen (true)] out Quota? quota)
		{
			var ctx = (QuotaContext) ic.UserData!;

			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("GETQUOTAROOT");

			for (int i = 0; i < ctx.QuotaRoots.Count; i++) {
				encodedName = ctx.QuotaRoots[i];

				if (ctx.Quotas.TryGetValue (encodedName, out quota))
					return true;
			}

			encodedName = null;
			quota = null;

			return false;
		}

		/// <summary>
		/// Get the quota information for the folder.
		/// </summary>
		/// <remarks>
		/// <para>Gets the quota information for the folder.</para>
		/// <para>To determine if a quotas are supported, check the 
		/// <see cref="ImapClient.SupportsQuotas"/> property.</para>
		/// </remarks>
		/// <returns>The folder quota.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the QUOTA extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override FolderQuota GetQuota (CancellationToken cancellationToken = default)
		{
			var ic = QueueGetQuotaCommand (cancellationToken);

			Engine.Run (ic);

			if (!TryProcessGetQuotaResponse (ic, out var encodedName, out var quota))
				return new FolderQuota (null);

			var quotaRoot = Engine.GetQuotaRootFolder (encodedName, cancellationToken);

			return CreateFolderQuota (quotaRoot, quota);
		}

		/// <summary>
		/// Asynchronously get the quota information for the folder.
		/// </summary>
		/// <remarks>
		/// <para>Gets the quota information for the folder.</para>
		/// <para>To determine if a quotas are supported, check the 
		/// <see cref="ImapClient.SupportsQuotas"/> property.</para>
		/// </remarks>
		/// <returns>The folder quota.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the QUOTA extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<FolderQuota> GetQuotaAsync (CancellationToken cancellationToken = default)
		{
			var ic = QueueGetQuotaCommand (cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			if (!TryProcessGetQuotaResponse (ic, out var encodedName, out var quota))
				return new FolderQuota (null);

			var quotaRoot = await Engine.GetQuotaRootFolderAsync (encodedName, cancellationToken).ConfigureAwait (false);

			return CreateFolderQuota (quotaRoot, quota);
		}

		ImapCommand QueueSetQuotaCommand (long? messageLimit, long? storageLimit, CancellationToken cancellationToken)
		{
			if (messageLimit < 0)
				throw new ArgumentOutOfRangeException (nameof (messageLimit));

			if (storageLimit < 0)
				throw new ArgumentOutOfRangeException (nameof (storageLimit));

			CheckState (false, false);

			if (!Engine.Capabilities.Contains (ImapCapability.Quota))
				throw new NotSupportedException ("The IMAP server does not support the QUOTA extension.");

			// Note: rfc9208 servers (which advertise QUOTA=RES-*) must also advertise QUOTASET if they support SETQUOTA.
			if (!Engine.Capabilities.Contains (ImapCapability.QuotaSet) && SupportsRfc9208Quota (Engine.Capabilities))
				throw new NotSupportedException ("The IMAP server does not support the QUOTASET extension.");

			var command = new StringBuilder ("SETQUOTA %F (");
			if (messageLimit.HasValue) {
				command.Append ("MESSAGE ");
				command.Append (messageLimit.Value.ToString (CultureInfo.InvariantCulture));
			}
			if (storageLimit.HasValue) {
				if (messageLimit.HasValue)
					command.Append (' ');
				command.Append ("STORAGE ");
				command.Append (storageLimit.Value.ToString (CultureInfo.InvariantCulture));
			}
			command.Append (")\r\n");

			var ic = new ImapCommand (Engine, cancellationToken, null, command.ToString (), this);
			var ctx = new QuotaContext ();

			ic.RegisterUntaggedHandler ("QUOTA", UntaggedQuotaHandler);
			ic.UserData = ctx;

			Engine.QueueCommand (ic);

			return ic;
		}

		FolderQuota ProcessSetQuotaResponse (ImapCommand ic)
		{
			var ctx = (QuotaContext) ic.UserData!;

			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("SETQUOTA");

			if (ctx.Quotas.TryGetValue (EncodedName, out var quota))
				return CreateFolderQuota (this, quota);

			return new FolderQuota (null);
		}

		/// <summary>
		/// Set the quota limits for the folder.
		/// </summary>
		/// <remarks>
		/// <para>Sets the quota limits for the folder.</para>
		/// <para>Any limit that is not specified is removed. If both <paramref name="messageLimit"/>
		/// and <paramref name="storageLimit"/> are <see langword="null" />, then all limits are removed.</para>
		/// <para>To determine if a quotas are supported, check the 
		/// <see cref="ImapClient.SupportsQuotas"/> property.</para>
		/// </remarks>
		/// <returns>The folder quota.</returns>
		/// <param name="messageLimit">If not <see langword="null" />, sets the maximum number of messages to allow.</param>
		/// <param name="storageLimit">If not <see langword="null" />, sets the maximum storage size (in kilobytes).</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="messageLimit"/> is negative.</para>
		/// <para>-or-</para>
		/// <para><paramref name="storageLimit"/> is negative.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the QUOTA extension or does not support setting quota
		/// limits (it advertises one or more <c>QUOTA=RES-*</c> capabilities but not <c>QUOTASET</c>).
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override FolderQuota SetQuota (long? messageLimit, long? storageLimit, CancellationToken cancellationToken = default)
		{
			var ic = QueueSetQuotaCommand (messageLimit, storageLimit, cancellationToken);

			Engine.Run (ic);

			return ProcessSetQuotaResponse (ic);
		}

		/// <summary>
		/// Asynchronously set the quota limits for the folder.
		/// </summary>
		/// <remarks>
		/// <para>Sets the quota limits for the folder.</para>
		/// <para>Any limit that is not specified is removed. If both <paramref name="messageLimit"/>
		/// and <paramref name="storageLimit"/> are <see langword="null" />, then all limits are removed.</para>
		/// <para>To determine if a quotas are supported, check the 
		/// <see cref="ImapClient.SupportsQuotas"/> property.</para>
		/// </remarks>
		/// <returns>The folder quota.</returns>
		/// <param name="messageLimit">If not <see langword="null" />, sets the maximum number of messages to allow.</param>
		/// <param name="storageLimit">If not <see langword="null" />, sets the maximum storage size (in kilobytes).</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <para><paramref name="messageLimit"/> is negative.</para>
		/// <para>-or-</para>
		/// <para><paramref name="storageLimit"/> is negative.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the QUOTA extension or does not support setting quota
		/// limits (it advertises one or more <c>QUOTA=RES-*</c> capabilities but not <c>QUOTASET</c>).
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<FolderQuota> SetQuotaAsync (long? messageLimit, long? storageLimit, CancellationToken cancellationToken = default)
		{
			var ic = QueueSetQuotaCommand (messageLimit, storageLimit, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			return ProcessSetQuotaResponse (ic);
		}

		ImapCommand QueueExpungeCommand (CancellationToken cancellationToken)
		{
			CheckState (true, true);

			return Engine.QueueCommand (cancellationToken, this, "EXPUNGE\r\n");
		}

		void ProcessExpungeResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, null);

			ic.ThrowIfNotOk ("EXPUNGE");
		}

		/// <summary>
		/// Expunge the folder, permanently removing all messages marked for deletion.
		/// </summary>
		/// <remarks>
		/// <para>The <c>EXPUNGE</c> command permanently removes all messages in the folder
		/// that have the <see cref="MessageFlags.Deleted"/> flag set.</para>
		/// <para>For more information about the <c>EXPUNGE</c> command, see
		/// <a href="https://tools.ietf.org/html/rfc3501#section-6.4.3">rfc3501</a>.</para>
		/// <note type="note">Normally, a <see cref="MailFolder.MessageExpunged"/> event will be emitted
		/// for each message that is expunged. However, if the IMAP server supports the QRESYNC extension
		/// and it has been enabled via the <see cref="ImapClient.Enable(ImapFeatures,CancellationToken)"/>
		/// method, then the <see cref="MailFolder.MessagesVanished"/> event will be emitted rather than
		/// the <see cref="MailFolder.MessageExpunged"/> event.</note>
		/// </remarks>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void Expunge (CancellationToken cancellationToken = default)
		{
			var ic = QueueExpungeCommand (cancellationToken);

			Engine.Run (ic);

			ProcessExpungeResponse (ic);
		}

		/// <summary>
		/// Asynchronously expunge the folder, permanently removing all messages marked for deletion.
		/// </summary>
		/// <remarks>
		/// <para>The <c>EXPUNGE</c> command permanently removes all messages in the folder
		/// that have the <see cref="MessageFlags.Deleted"/> flag set.</para>
		/// <para>For more information about the <c>EXPUNGE</c> command, see
		/// <a href="https://tools.ietf.org/html/rfc3501#section-6.4.3">rfc3501</a>.</para>
		/// <note type="note">Normally, a <see cref="MailFolder.MessageExpunged"/> event will be emitted
		/// for each message that is expunged. However, if the IMAP server supports the QRESYNC extension
		/// and it has been enabled via the <see cref="ImapClient.Enable(ImapFeatures,CancellationToken)"/>
		/// method, then the <see cref="MailFolder.MessagesVanished"/> event will be emitted rather than
		/// the <see cref="MailFolder.MessageExpunged"/> event.</note>
		/// </remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task ExpungeAsync (CancellationToken cancellationToken = default)
		{
			var ic = QueueExpungeCommand (cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessExpungeResponse (ic);
		}

		/// <summary>
		/// Expunge the specified uids, permanently removing them from the folder.
		/// </summary>
		/// <remarks>
		/// <para>Expunges the specified uids, permanently removing them from the folder.</para>
		/// <para>If the IMAP server supports the UIDPLUS extension (check the
		/// <see cref="ImapClient.Capabilities"/> for the <see cref="ImapCapability.UidPlus"/>
		/// flag), then this operation is atomic. Otherwise, MailKit implements this operation
		/// by first searching for the full list of message uids in the folder that are marked for
		/// deletion, unmarking the set of message uids that are not within the specified list of
		/// uids to be be expunged, expunging the folder (thus expunging the requested uids), and
		/// finally restoring the deleted flag on the collection of message uids that were originally
		/// marked for deletion that were not included in the list of uids provided. For this reason,
		/// it is advisable for clients that wish to maintain state to implement this themselves when
		/// the IMAP server does not support the UIDPLUS extension.</para>
		/// <para>For more information about the <c>UID EXPUNGE</c> command, see
		/// <a href="https://tools.ietf.org/html/rfc4315#section-2.1">rfc4315</a>.</para>
		/// <note type="note">Normally, a <see cref="MailFolder.MessageExpunged"/> event will be emitted
		/// for each message that is expunged. However, if the IMAP server supports the QRESYNC extension
		/// and it has been enabled via the <see cref="ImapClient.Enable(ImapFeatures,CancellationToken)"/>
		/// method, then the <see cref="MailFolder.MessagesVanished"/> event will be emitted rather than
		/// the <see cref="MailFolder.MessageExpunged"/> event.</note>
		/// </remarks>
		/// <param name="uids">The message uids.</param>
		/// <param name="request">The expunge request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// One or more of the <paramref name="uids"/> is invalid.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void Expunge (IList<UniqueId> uids, IExpungeRequest request, CancellationToken cancellationToken = default)
		{
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			if (request == null)
				throw new ArgumentNullException (nameof (request));

			CheckState (true, true);

			if (uids.Count == 0)
				return;

			if (!Engine.Capabilities.Contains (ImapCapability.UidPlus)) {
				// get the list of messages marked for deletion that should not be expunged
				var query = SearchQuery.Deleted.And (SearchQuery.Not (SearchQuery.Uids (uids)));
				var unmark = Search (SearchOptions.None, query, cancellationToken);

				request.OnStarted (this, uids);

				if (unmark.Count > 0) {
					// clear the \Deleted flag on all messages except the ones that are to be expunged
					Store (unmark.UniqueIds, RemoveDeletedFlag, cancellationToken);
				}

				// expunge the folder
				Expunge (cancellationToken);

				if (unmark.Count > 0) {
					// restore the \Deleted flags
					Store (unmark.UniqueIds, AddDeletedFlag, cancellationToken);
				}

				request.OnCompleted (this, uids);

				return;
			}

			foreach (var ic in Engine.CreateCommands (cancellationToken, this, "UID EXPUNGE %s\r\n", uids)) {
				var chunk = ic.UniqueIds!;

				request.OnStarted (this, chunk);

				ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
				Engine.QueueCommand (ic);
				Engine.Run (ic);

				ProcessExpungeResponse (ic);

				request.OnCompleted (this, chunk);
			}
		}

		/// <summary>
		/// Asynchronously expunge the specified uids, permanently removing them from the folder.
		/// </summary>
		/// <remarks>
		/// <para>Expunges the specified uids, permanently removing them from the folder.</para>
		/// <para>If the IMAP server supports the UIDPLUS extension (check the
		/// <see cref="ImapClient.Capabilities"/> for the <see cref="ImapCapability.UidPlus"/>
		/// flag), then this operation is atomic. Otherwise, MailKit implements this operation
		/// by first searching for the full list of message uids in the folder that are marked for
		/// deletion, unmarking the set of message uids that are not within the specified list of
		/// uids to be be expunged, expunging the folder (thus expunging the requested uids), and
		/// finally restoring the deleted flag on the collection of message uids that were originally
		/// marked for deletion that were not included in the list of uids provided. For this reason,
		/// it is advisable for clients that wish to maintain state to implement this themselves when
		/// the IMAP server does not support the UIDPLUS extension.</para>
		/// <para>For more information about the <c>UID EXPUNGE</c> command, see
		/// <a href="https://tools.ietf.org/html/rfc4315#section-2.1">rfc4315</a>.</para>
		/// <note type="note">Normally, a <see cref="MailFolder.MessageExpunged"/> event will be emitted
		/// for each message that is expunged. However, if the IMAP server supports the QRESYNC extension
		/// and it has been enabled via the <see cref="ImapClient.Enable(ImapFeatures,CancellationToken)"/>
		/// method, then the <see cref="MailFolder.MessagesVanished"/> event will be emitted rather than
		/// the <see cref="MailFolder.MessageExpunged"/> event.</note>
		/// </remarks>
		/// <returns>An asynchronous task context.</returns>
		/// <param name="uids">The message uids.</param>
		/// <param name="request">The expunge request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// One or more of the <paramref name="uids"/> is invalid.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task ExpungeAsync (IList<UniqueId> uids, IExpungeRequest request, CancellationToken cancellationToken = default)
		{
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			if (request == null)
				throw new ArgumentNullException (nameof (request));

			CheckState (true, true);

			if (uids.Count == 0)
				return;

			if (!Engine.Capabilities.Contains (ImapCapability.UidPlus)) {
				// get the list of messages marked for deletion that should not be expunged
				var query = SearchQuery.Deleted.And (SearchQuery.Not (SearchQuery.Uids (uids)));
				var unmark = await SearchAsync (SearchOptions.None, query, cancellationToken).ConfigureAwait (false);

				request.OnStarted (this, uids);

				if (unmark.Count > 0) {
					// clear the \Deleted flag on all messages except the ones that are to be expunged
					await StoreAsync (unmark.UniqueIds, RemoveDeletedFlag, cancellationToken).ConfigureAwait (false);
				}

				// expunge the folder
				await ExpungeAsync (cancellationToken).ConfigureAwait (false);

				if (unmark.Count > 0) {
					// restore the \Deleted flags
					await StoreAsync (unmark.UniqueIds, AddDeletedFlag, cancellationToken).ConfigureAwait (false);
				}

				request.OnCompleted (this, uids);

				return;
			}

			foreach (var ic in Engine.CreateCommands (cancellationToken, this, "UID EXPUNGE %s\r\n", uids)) {
				var chunk = ic.UniqueIds!;

				request.OnStarted (this, chunk);

				ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
				Engine.QueueCommand (ic);
				await Engine.RunAsync (ic).ConfigureAwait (false);

				ProcessExpungeResponse (ic);

				request.OnCompleted (this, chunk);
			}
		}

		FormatOptions CreateAppendOptions (FormatOptions options)
		{
			if (options.International && !Engine.Capabilities.Contains (ImapCapability.UTF8Accept))
				throw new NotSupportedException ("The IMAP server does not support the UTF8 extension.");

			var format = options.Clone ();
			format.NewLineFormat = NewLineFormat.Dos;
			format.EnsureNewLine = true;

			if (Engine.Capabilities.Contains (ImapCapability.UTF8Only))
				format.International = true;

			if (format.International && !Engine.UTF8Enabled)
				throw new InvalidOperationException ("The UTF8 extension has not been enabled.");

			return format;
		}

		ImapCommand CreateAppendCommand (FormatOptions options, IAppendRequest request, CancellationToken cancellationToken)
		{
			if (options == null)
				throw new ArgumentNullException (nameof (options));

			if (request == null)
				throw new ArgumentNullException (nameof (request));

			CheckState (false, false);

			var format = CreateAppendOptions (options);

			if (request.Annotations != null && request.Annotations.Count > 0 && !Engine.Capabilities.Contains (ImapCapability.Annotate))
				throw new NotSupportedException ("The IMAP server does not support annotations.");

			int numKeywords = request.Keywords != null ? request.Keywords.Count : 0;
			var builder = new StringBuilder ("APPEND %F ");
			var list = new List<object> {
				this
			};

			if ((request.Flags & SettableFlags) != 0 || numKeywords > 0) {
				ImapUtils.FormatFlagsList (builder, request.Flags, numKeywords);
				builder.Append (' ');
			}

			if (request.Keywords != null) {
				foreach (var keyword in request.Keywords)
					list.Add (keyword);
			}

			if (request.InternalDate.HasValue) {
				builder.Append ('"');
				builder.Append (ImapUtils.FormatInternalDate (request.InternalDate.Value));
				builder.Append ("\" ");
			}

			if (request.Annotations != null && request.Annotations.Count > 0) {
				ImapUtils.FormatAnnotations (builder, request.Annotations, list, false);

				if (builder[builder.Length - 1] != ' ')
					builder.Append (' ');
			}

			builder.Append ("%L\r\n");
			list.Add (request.Message);

			var command = builder.ToString ();
			var args = list.ToArray ();

			var ic = new ImapCommand (Engine, cancellationToken, null, format, command, args) {
				Progress = request.TransferProgress
			};

			return ic;
		}


		sealed class AppendTransferProgress : ITransferProgress
		{
			readonly ITransferProgress progress;
			readonly long offset, totalSize;

			public AppendTransferProgress (ITransferProgress progress, long offset, long totalSize)
			{
				this.progress = progress;
				this.totalSize = totalSize;
				this.offset = offset;
			}

			public void Report (long bytesTransferred, long totalSize)
			{
				progress.Report (offset + bytesTransferred, this.totalSize);
			}

			public void Report (long bytesTransferred)
			{
				progress.Report (offset + bytesTransferred);
			}
		}

		ImapCommand[] CreateAppendCommands (FormatOptions options, IList<IAppendRequest> requests, CancellationToken cancellationToken)
		{
			var commands = new ImapCommand[requests.Count];
			long totalSize = 0;

			for (int i = 0; i < requests.Count; i++) {
				commands[i] = CreateAppendCommand (options, requests[i], cancellationToken);
				totalSize += commands[i].TotalSize;
			}

			// Note: Report the aggregate progress of all of the messages to the first request's progress
			// reporter, which matches the behavior of the MULTIAPPEND code path.
			var progress = requests[0].TransferProgress;
			long offset = 0;

			for (int i = 0; i < commands.Length; i++) {
				commands[i].Progress = progress != null ? new AppendTransferProgress (progress, offset, totalSize) : null;
				offset += commands[i].TotalSize;
			}

			return commands;
		}

		UniqueId? ProcessAppendResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, this);

			ic.ThrowIfNotOk ("APPEND");

			var rc = ic.GetResponseCode (ImapResponseCodeType.AppendUid) as AppendUidResponseCode;

			return rc?.UidSet?[0];
		}

		/// <summary>
		/// Append a message to the folder.
		/// </summary>
		/// <remarks>
		/// Appends a message to the folder and returns the UniqueId assigned to the message.
		/// </remarks>
		/// <returns>The UID of the appended message, if available; otherwise, <see langword="null" />.</returns>
		/// <param name="options">The formatting options.</param>
		/// <param name="request">The append request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// Internationalized formatting was requested but has not been enabled.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>Internationalized formatting was requested but is not supported by the server.</para>
		/// <para>-or-</para>
		/// <para>The request included annotations but the folder does not support annotations.</para>
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override UniqueId? Append (FormatOptions options, IAppendRequest request, CancellationToken cancellationToken = default)
		{
			var ic = CreateAppendCommand (options, request, cancellationToken);

			request.OnStarted (this);

			Engine.QueueCommand (ic);
			Engine.Run (ic);

			var uid = ProcessAppendResponse (ic);

			request.OnCompleted (this, uid);

			return uid;
		}

		/// <summary>
		/// Asynchronously append a message to the folder.
		/// </summary>
		/// <remarks>
		/// Asynchronously appends a message to the folder and returns the UniqueId assigned to the message.
		/// </remarks>
		/// <returns>The UID of the appended message, if available; otherwise, <see langword="null" />.</returns>
		/// <param name="options">The formatting options.</param>
		/// <param name="request">The append request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// Internationalized formatting was requested but has not been enabled.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>Internationalized formatting was requested but is not supported by the server.</para>
		/// <para>-or-</para>
		/// <para>The request included annotations but the folder does not support annotations.</para>
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<UniqueId?> AppendAsync (FormatOptions options, IAppendRequest request, CancellationToken cancellationToken = default)
		{
			var ic = CreateAppendCommand (options, request, cancellationToken);

			request.OnStarted (this);

			Engine.QueueCommand (ic);
			await Engine.RunAsync (ic).ConfigureAwait (false);

			var uid = ProcessAppendResponse (ic);

			request.OnCompleted (this, uid);

			return uid;
		}

		void ValidateArguments (FormatOptions options, IList<IAppendRequest> requests)
		{
			if (options == null)
				throw new ArgumentNullException (nameof (options));

			if (requests == null)
				throw new ArgumentNullException (nameof (requests));

			for (int i = 0; i < requests.Count; i++) {
				if (requests[i] == null)
					throw new ArgumentException ("One or more of the requests is null.");

				var annotations = requests[i].Annotations;
				if (annotations != null && annotations.Count > 0 && !Engine.Capabilities.Contains (ImapCapability.Annotate))
					throw new NotSupportedException ("One ore more requests included annotations but the IMAP server does not support annotations.");
			}

			CheckState (false, false);
		}

		ImapCommand CreateMultiAppendCommand (FormatOptions options, IList<IAppendRequest> requests, CancellationToken cancellationToken)
		{
			var format = CreateAppendOptions (options);
			var builder = new StringBuilder ("APPEND %F");
			var list = new List<object> {
				this
			};

			for (int i = 0; i < requests.Count; i++) {
				var keywords = requests[i].Keywords;
				int numKeywords = keywords != null ? keywords.Count : 0;

				builder.Append (' ');

				if ((requests[i].Flags & SettableFlags) != 0 || numKeywords > 0) {
					ImapUtils.FormatFlagsList (builder, requests[i].Flags, numKeywords);
					builder.Append (' ');
				}

				if (keywords != null) {
					foreach (var keyword in keywords)
						list.Add (keyword);
				}

				var internalDate = requests[i].InternalDate;
				if (internalDate.HasValue) {
					builder.Append ('"');
					builder.Append (ImapUtils.FormatInternalDate (internalDate.Value));
					builder.Append ("\" ");
				}

				var annotations = requests[i].Annotations;
				if (annotations != null && annotations.Count > 0) {
					ImapUtils.FormatAnnotations (builder, annotations, list, false);

					if (builder[builder.Length - 1] != ' ')
						builder.Append (' ');
				}

				builder.Append ("%L");
				list.Add (requests[i].Message);
			}

			builder.Append ("\r\n");

			var command = builder.ToString ();
			var args = list.ToArray ();

			var ic = new ImapCommand (Engine, cancellationToken, null, format, command, args) {
				Progress = requests[0].TransferProgress
			};

			return ic;
		}

		IList<UniqueId> ProcessMultiAppendResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, this);

			ic.ThrowIfNotOk ("APPEND");

			var rc = ic.GetResponseCode (ImapResponseCodeType.AppendUid) as AppendUidResponseCode;

			if (rc != null && rc.UidSet != null)
				return rc.UidSet;

			return Array.Empty<UniqueId> ();
		}

		/// <summary>
		/// Append multiple messages to the folder.
		/// </summary>
		/// <remarks>
		/// <para>Appends multiple messages to the folder and returns the UniqueIds assigned to the messages.</para>
		/// <para>Only the <see cref="IAppendRequest.TransferProgress"/> of the first request is used, and it reports the progress of the entire batch.</para>
		/// </remarks>
		/// <returns>The UIDs of the appended messages, if available; otherwise an empty array.</returns>
		/// <param name="options">The formatting options.</param>
		/// <param name="requests">The append requests.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="requests"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="ArgumentException">
		/// One or more of the <paramref name="requests"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// Internationalized formatting was requested but has not been enabled.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>Internationalized formatting was requested but is not supported by the server.</para>
		/// <para>-or-</para>
		/// <para>One ore more requests included annotations but the folder does not support annotations.</para>
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override IList<UniqueId> Append (FormatOptions options, IList<IAppendRequest> requests, CancellationToken cancellationToken = default)
		{
			ValidateArguments (options, requests);

			if (requests.Count == 0)
				return Array.Empty<UniqueId> ();

			if (Engine.Capabilities.Contains (ImapCapability.MultiAppend)) {
				var ic = CreateMultiAppendCommand (options, requests, cancellationToken);

				for (int i = 0; i < requests.Count; i++)
					requests[i].OnStarted (this);

				Engine.QueueCommand (ic);
				Engine.Run (ic);

				var appended = ProcessMultiAppendResponse (ic);

				for (int i = 0; i < requests.Count; i++)
					requests[i].OnCompleted (this, i < appended.Count ? appended[i] : null);

				return appended;
			}

			var commands = CreateAppendCommands (options, requests, cancellationToken);
			var uids = new List<UniqueId> ();

			for (int i = 0; i < commands.Length; i++) {
				requests[i].OnStarted (this);

				Engine.QueueCommand (commands[i]);
				Engine.Run (commands[i]);

				var uid = ProcessAppendResponse (commands[i]);

				requests[i].OnCompleted (this, uid);

				if (uids != null && uid.HasValue)
					uids.Add (uid.Value);
				else
					uids = null;
			}

			if (uids == null)
				return Array.Empty<UniqueId> ();

			return uids;
		}

		/// <summary>
		/// Asynchronously append multiple messages to the folder.
		/// </summary>
		/// <remarks>
		/// <para>Asynchronously appends multiple messages to the folder and returns the UniqueIds assigned to the messages.</para>
		/// <para>Only the <see cref="IAppendRequest.TransferProgress"/> of the first request is used, and it reports the progress of the entire batch.</para>
		/// </remarks>
		/// <returns>The UIDs of the appended messages, if available; otherwise an empty array.</returns>
		/// <param name="options">The formatting options.</param>
		/// <param name="requests">The append requests.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="requests"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="ArgumentException">
		/// One or more of the <paramref name="requests"/> is <see langword="null" />.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// Internationalized formatting was requested but has not been enabled.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>Internationalized formatting was requested but is not supported by the server.</para>
		/// <para>-or-</para>
		/// <para>One ore more requests included annotations but the folder does not support annotations.</para>
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<IList<UniqueId>> AppendAsync (FormatOptions options, IList<IAppendRequest> requests, CancellationToken cancellationToken = default)
		{
			ValidateArguments (options, requests);

			if (requests.Count == 0)
				return Array.Empty<UniqueId> ();

			if (Engine.Capabilities.Contains (ImapCapability.MultiAppend)) {
				var ic = CreateMultiAppendCommand (options, requests, cancellationToken);

				for (int i = 0; i < requests.Count; i++)
					requests[i].OnStarted (this);

				Engine.QueueCommand (ic);
				await Engine.RunAsync (ic).ConfigureAwait (false);

				var appended = ProcessMultiAppendResponse (ic);

				for (int i = 0; i < requests.Count; i++)
					requests[i].OnCompleted (this, i < appended.Count ? appended[i] : null);

				return appended;
			}

			var commands = CreateAppendCommands (options, requests, cancellationToken);
			var uids = new List<UniqueId> ();

			for (int i = 0; i < commands.Length; i++) {
				requests[i].OnStarted (this);

				Engine.QueueCommand (commands[i]);
				await Engine.RunAsync (commands[i]).ConfigureAwait (false);

				var uid = ProcessAppendResponse (commands[i]);

				requests[i].OnCompleted (this, uid);

				if (uids != null && uid.HasValue)
					uids.Add (uid.Value);
				else
					uids = null;
			}

			if (uids == null)
				return Array.Empty<UniqueId> ();

			return uids;
		}

		void ValidateArguments (FormatOptions options, UniqueId uid, IReplaceRequest request)
		{
			if (options == null)
				throw new ArgumentNullException (nameof (options));

			if (!uid.IsValid)
				throw new ArgumentException ("The uid is invalid.", nameof (uid));

			if (request == null)
				throw new ArgumentNullException (nameof (request));

			if (request.Destination != null && !(request.Destination is ImapFolder target && target.Engine == Engine))
				throw new ArgumentException ("The destination folder does not belong to this ImapClient.", nameof (request));

			if (request.Annotations != null && request.Annotations.Count > 0 && !Engine.Capabilities.Contains (ImapCapability.Annotate))
				throw new NotSupportedException ("The IMAP server does not support annotations.");

			CheckState (true, true);
		}

		ImapCommand CreateReplaceCommand (FormatOptions options, UniqueId uid, IReplaceRequest request, CancellationToken cancellationToken)
		{
			var format = CreateAppendOptions (options);
			int numKeywords = request.Keywords != null ? request.Keywords.Count : 0;
			var builder = new StringBuilder ($"UID REPLACE {uid} %F ");
			var list = new List<object> {
				request.Destination ?? this
			};

			if ((request.Flags & SettableFlags) != 0 || numKeywords > 0) {
				ImapUtils.FormatFlagsList (builder, request.Flags, numKeywords);
				builder.Append (' ');
			}

			if (request.Keywords != null) {
				foreach (var keyword in request.Keywords)
					list.Add (keyword);
			}

			if (request.InternalDate.HasValue) {
				builder.Append ('"');
				builder.Append (ImapUtils.FormatInternalDate (request.InternalDate.Value));
				builder.Append ("\" ");
			}

			if (request.Annotations != null && request.Annotations.Count > 0) {
				ImapUtils.FormatAnnotations (builder, request.Annotations, list, false);

				if (builder[builder.Length - 1] != ' ')
					builder.Append (' ');
			}

			builder.Append ("%L\r\n");
			list.Add (request.Message);

			var command = builder.ToString ();
			var args = list.ToArray ();

			var ic = new ImapCommand (Engine, cancellationToken, null, format, command, args) {
				Progress = request.TransferProgress
			};

			return ic;
		}

		UniqueId? ProcessReplaceResponse (ImapCommand ic)
		{
			ProcessResponseCodes (ic, this);

			ic.ThrowIfNotOk ("REPLACE");

			var rc = ic.GetResponseCode (ImapResponseCodeType.AppendUid) as AppendUidResponseCode;

			return rc?.UidSet?[0];
		}

		/// <summary>
		/// Replace a message in the folder.
		/// </summary>
		/// <remarks>
		/// Replaces a message in the folder and returns the UniqueId assigned to the new message.
		/// </remarks>
		/// <returns>The UID of the new message, if available; otherwise, <see langword="null" />.</returns>
		/// <param name="options">The formatting options.</param>
		/// <param name="uid">The UID of the message to be replaced.</param>
		/// <param name="request">The replace request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uid"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para>The destination folder does not belong to this <see cref="ImapClient"/>.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// Internationalized formatting was requested but has not been enabled.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>Internationalized formatting was requested but is not supported by the server.</para>
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override UniqueId? Replace (FormatOptions options, UniqueId uid, IReplaceRequest request, CancellationToken cancellationToken = default)
		{
			ValidateArguments (options, uid, request);

			if (!Engine.Capabilities.Contains (ImapCapability.Replace)) {
				var destination = request.Destination as ImapFolder ?? this;
				var aic = destination.CreateAppendCommand (options, request, cancellationToken);

				request.OnStarted (destination);

				Engine.QueueCommand (aic);
				Engine.Run (aic);

				var auid = destination.ProcessAppendResponse (aic);

				Store (new[] { uid }, AddDeletedFlag, cancellationToken);
				if (Engine.Capabilities.Contains (ImapCapability.UidPlus))
					Expunge (new[] { uid }, new ExpungeRequest (), cancellationToken);

				request.OnCompleted (destination, auid);

				return auid;
			}

			var target = request.Destination ?? this;
			var ic = CreateReplaceCommand (options, uid, request, cancellationToken);

			request.OnStarted (target);

			Engine.QueueCommand (ic);
			Engine.Run (ic);

			var appended = ProcessReplaceResponse (ic);

			request.OnCompleted (target, appended);

			return appended;
		}

		/// <summary>
		/// Asynchronously replace a message in the folder.
		/// </summary>
		/// <remarks>
		/// Asynchronously replaces a message in the folder and returns the UniqueId assigned to the new message.
		/// </remarks>
		/// <returns>The UID of the new message, if available; otherwise, <see langword="null" />.</returns>
		/// <param name="options">The formatting options.</param>
		/// <param name="uid">The UID of the message to be replaced.</param>
		/// <param name="request">The replace request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uid"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para>The destination folder does not belong to this <see cref="ImapClient"/>.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// Internationalized formatting was requested but has not been enabled.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>Internationalized formatting was requested but is not supported by the server.</para>
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<UniqueId?> ReplaceAsync (FormatOptions options, UniqueId uid, IReplaceRequest request, CancellationToken cancellationToken = default)
		{
			ValidateArguments (options, uid, request);

			if (!Engine.Capabilities.Contains (ImapCapability.Replace)) {
				var destination = request.Destination as ImapFolder ?? this;
				var aic = destination.CreateAppendCommand (options, request, cancellationToken);

				request.OnStarted (destination);

				Engine.QueueCommand (aic);
				await Engine.RunAsync (aic).ConfigureAwait (false);

				var auid = destination.ProcessAppendResponse (aic);

				await StoreAsync (new[] { uid }, AddDeletedFlag, cancellationToken).ConfigureAwait (false);
				if (Engine.Capabilities.Contains (ImapCapability.UidPlus))
					await ExpungeAsync (new[] { uid }, new ExpungeRequest (), cancellationToken).ConfigureAwait (false);

				request.OnCompleted (destination, auid);

				return auid;
			}

			var target = request.Destination ?? this;
			var ic = CreateReplaceCommand (options, uid, request, cancellationToken);

			request.OnStarted (target);

			Engine.QueueCommand (ic);
			await Engine.RunAsync (ic).ConfigureAwait (false);

			var appended = ProcessReplaceResponse (ic);

			request.OnCompleted (target, appended);

			return appended;
		}

		ImapCommand CreateReplaceCommand (FormatOptions options, int index, IReplaceRequest request, CancellationToken cancellationToken)
		{
			var format = CreateAppendOptions (options);
			int numKeywords = request.Keywords != null ? request.Keywords.Count : 0;
			var builder = new StringBuilder ($"REPLACE %d %F ");
			var list = new List<object> {
				index + 1,
				request.Destination ?? this
			};

			if ((request.Flags & SettableFlags) != 0) {
				ImapUtils.FormatFlagsList (builder, request.Flags, numKeywords);
				builder.Append (' ');
			}

			if (request.Keywords != null) {
				foreach (var keyword in request.Keywords)
					list.Add (keyword);
			}

			if (request.InternalDate.HasValue) {
				builder.Append ('"');
				builder.Append (ImapUtils.FormatInternalDate (request.InternalDate.Value));
				builder.Append ("\" ");
			}

			if (request.Annotations != null && request.Annotations.Count > 0) {
				ImapUtils.FormatAnnotations (builder, request.Annotations, list, false);

				if (builder[builder.Length - 1] != ' ')
					builder.Append (' ');
			}

			builder.Append ("%L\r\n");
			list.Add (request.Message);

			var command = builder.ToString ();
			var args = list.ToArray ();

			var ic = new ImapCommand (Engine, cancellationToken, null, format, command, args) {
				Progress = request.TransferProgress
			};

			return ic;
		}

		void ValidateArguments (FormatOptions options, int index, IReplaceRequest request)
		{
			if (options == null)
				throw new ArgumentNullException (nameof (options));

			if (index < 0 || index >= Count)
				throw new ArgumentOutOfRangeException (nameof (index));

			if (request == null)
				throw new ArgumentNullException (nameof (request));

			if (request.Destination != null && !(request.Destination is ImapFolder target && target.Engine == Engine))
				throw new ArgumentException ("The destination folder does not belong to this ImapClient.", nameof (request));

			if (request.Annotations != null && request.Annotations.Count > 0 && !Engine.Capabilities.Contains (ImapCapability.Annotate))
				throw new NotSupportedException ("The IMAP server does not support annotations.");

			CheckState (true, true);
		}

		/// <summary>
		/// Replace a message in the folder.
		/// </summary>
		/// <remarks>
		/// Replaces a message in the folder and returns the UniqueId assigned to the new message.
		/// </remarks>
		/// <returns>The UID of the new message, if available; otherwise, <see langword="null" />.</returns>
		/// <param name="options">The formatting options.</param>
		/// <param name="index">The index of the message to be replaced.</param>
		/// <param name="request">The replace request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// The destination folder does not belong to this <see cref="ImapClient"/>.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// Internationalized formatting was requested but has not been enabled.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>Internationalized formatting was requested but is not supported by the server.</para>
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override UniqueId? Replace (FormatOptions options, int index, IReplaceRequest request, CancellationToken cancellationToken = default)
		{
			ValidateArguments (options, index, request);

			if (!Engine.Capabilities.Contains (ImapCapability.Replace)) {
				var destination = request.Destination as ImapFolder ?? this;
				var aic = destination.CreateAppendCommand (options, request, cancellationToken);

				request.OnStarted (destination);

				Engine.QueueCommand (aic);
				Engine.Run (aic);

				var auid = destination.ProcessAppendResponse (aic);

				Store (new[] { index }, AddDeletedFlag, cancellationToken);

				request.OnCompleted (destination, auid);

				return auid;
			}

			var target = request.Destination ?? this;
			var ic = CreateReplaceCommand (options, index, request, cancellationToken);

			request.OnStarted (target);

			Engine.QueueCommand (ic);
			Engine.Run (ic);

			var appended = ProcessReplaceResponse (ic);

			request.OnCompleted (target, appended);

			return appended;
		}

		/// <summary>
		/// Asynchronously replace a message in the folder.
		/// </summary>
		/// <remarks>
		/// Asynchronously replaces a message in the folder and returns the UniqueId assigned to the new message.
		/// </remarks>
		/// <returns>The UID of the new message, if available; otherwise, <see langword="null" />.</returns>
		/// <param name="options">The formatting options.</param>
		/// <param name="index">The index of the message to be replaced.</param>
		/// <param name="request">The replace request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="options"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentOutOfRangeException">
		/// <paramref name="index"/> is out of range.
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// The destination folder does not belong to this <see cref="ImapClient"/>.
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="System.InvalidOperationException">
		/// Internationalized formatting was requested but has not been enabled.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ImapFolder"/> does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// <para>Internationalized formatting was requested but is not supported by the server.</para>
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<UniqueId?> ReplaceAsync (FormatOptions options, int index, IReplaceRequest request, CancellationToken cancellationToken = default)
		{
			ValidateArguments (options, index, request);

			if (!Engine.Capabilities.Contains (ImapCapability.Replace)) {
				var destination = request.Destination as ImapFolder ?? this;
				var aic = destination.CreateAppendCommand (options, request, cancellationToken);

				request.OnStarted (destination);

				Engine.QueueCommand (aic);
				await Engine.RunAsync (aic).ConfigureAwait (false);

				var auid = destination.ProcessAppendResponse (aic);

				await StoreAsync (new[] { index }, AddDeletedFlag, cancellationToken).ConfigureAwait (false);

				request.OnCompleted (destination, auid);

				return auid;
			}

			var target = request.Destination ?? this;
			var ic = CreateReplaceCommand (options, index, request, cancellationToken);

			request.OnStarted (target);

			Engine.QueueCommand (ic);
			await Engine.RunAsync (ic).ConfigureAwait (false);

			var appended = ProcessReplaceResponse (ic);

			request.OnCompleted (target, appended);

			return appended;
		}

		ImapCommand QueueGetIndexesCommand (IList<UniqueId> uids, CancellationToken cancellationToken)
		{
			var command = string.Format ("SEARCH UID {0}\r\n", UniqueIdSet.ToString (uids));
			var ic = new ImapCommand (Engine, cancellationToken, this, command);

			if (Engine.Capabilities.Contains (ImapCapability.ESearch))
				ic.RegisterUntaggedHandler ("ESEARCH", UntaggedESearchHandler);

			ic.RegisterUntaggedHandler ("SEARCH", UntaggedSearchHandler);
			ic.UserData = new SearchResults (SortOrder.Ascending);

			Engine.QueueCommand (ic);

			return ic;
		}

		static void ValidateResponseSet (IList<UniqueId> uids, int maxCount, string response)
		{
			long count = uids is UniqueIdSet set ? set.LongCount : uids.Count;

			if (count > maxCount)
				throw new ImapProtocolException ($"The {response} response contains more messages than requested.", ProtocolErrorType.InvalidResponse);
		}

		IList<int> ProcessGetIndexesResponse (ImapCommand ic, int maxCount)
		{
			var results = ProcessSearchResponse (ic);

			ValidateResponseSet (results.UniqueIds, maxCount, "SEARCH");

			var indexes = new int[results.UniqueIds.Count];
			int i = 0;

			foreach (var uid in results.UniqueIds)
				indexes[i++] = (int) uid.Id - 1;

			return indexes;
		}

		IList<int> GetIndexes (IList<UniqueId> uids, CancellationToken cancellationToken)
		{
			var ic = QueueGetIndexesCommand (uids, cancellationToken);

			Engine.Run (ic);

			return ProcessGetIndexesResponse (ic, uids.Count);
		}

		async Task<IList<int>> GetIndexesAsync (IList<UniqueId> uids, CancellationToken cancellationToken)
		{
			var ic = QueueGetIndexesCommand (uids, cancellationToken);

			await Engine.RunAsync (ic).ConfigureAwait (false);

			return ProcessGetIndexesResponse (ic, uids.Count);
		}

		void ValidateArguments (IList<UniqueId> uids, IMailFolder destination)
		{
			if (uids == null)
				throw new ArgumentNullException (nameof (uids));

			CheckValidDestination (destination);
		}

		static UniqueIdMap GetCopiedUids (ImapCommand ic, ref UniqueIdSet? src, ref UniqueIdSet? dest)
		{
			var rc = ic.GetResponseCode (ImapResponseCodeType.CopyUid);

			if (rc is CopyUidResponseCode copy) {
				ValidateResponseSet (copy.SourceUidSet, ic.UniqueIds!.Count, "COPYUID");

				if (copy.SourceUidSet.LongCount != copy.DestinationUidSet.LongCount)
					throw new ImapProtocolException ("The COPYUID source and destination sets have different sizes.", ProtocolErrorType.InvalidResponse);

				if (dest == null) {
					dest = new UniqueIdSet (copy.DestinationUidSet.Validity, copy.DestinationUidSet.SortOrder);
					src = new UniqueIdSet (copy.SourceUidSet.Validity, copy.SourceUidSet.SortOrder);
				}

				dest.AddRange (copy.DestinationUidSet);
				src!.AddRange (copy.SourceUidSet);

				return new UniqueIdMap (copy.SourceUidSet, copy.DestinationUidSet);
			}

			return UniqueIdMap.Empty;
		}

		UniqueIdMap ProcessCopyToResponse (ImapCommand ic, IMailFolder destination, ref UniqueIdSet? src, ref UniqueIdSet? dest)
		{
			ProcessCopyToResponse (ic, destination);

			return GetCopiedUids (ic, ref src, ref dest);
		}

		/// <summary>
		/// Copy the specified messages to the destination folder.
		/// </summary>
		/// <remarks>
		/// Copies the specified messages to the destination folder.
		/// </remarks>
		/// <returns>The UID mapping of the messages in the destination folder, if available; otherwise an empty mapping.</returns>
		/// <param name="uids">The UIDs of the messages to copy.</param>
		/// <param name="request">The copy request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para>One or more of the <paramref name="uids"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para>The <see cref="ICopyRequest.Destination"/> folder does not belong to the <see cref="ImapClient"/>.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ICopyRequest.Destination"/> folder does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the UIDPLUS extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override UniqueIdMap CopyTo (IList<UniqueId> uids, ICopyRequest request, CancellationToken cancellationToken = default)
		{
			if (request == null)
				throw new ArgumentNullException (nameof (request));

			var destination = request.Destination;

			ValidateArguments (uids, destination);

			CheckState (true, false);

			if (uids.Count == 0)
				return UniqueIdMap.Empty;

			if (!Engine.Capabilities.Contains (ImapCapability.UidPlus)) {
				var indexes = GetIndexes (uids, cancellationToken);

				request.OnStarted (this, uids);

				CopyTo (indexes, new CopyRequest (destination), cancellationToken);

				request.OnCompleted (this, UniqueIdMap.Empty);

				return UniqueIdMap.Empty;
			}

			UniqueIdSet? dest = null;
			UniqueIdSet? src = null;

			foreach (var ic in Engine.CreateCommands (cancellationToken, this, "UID COPY %s %F\r\n", uids, destination)) {
				var chunk = ic.UniqueIds!;

				request.OnStarted (this, chunk);

				ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
				Engine.QueueCommand (ic);
				Engine.Run (ic);

				var copied = ProcessCopyToResponse (ic, destination, ref src, ref dest);

				request.OnCompleted (this, copied);
			}

			if (src == null || dest == null)
				return UniqueIdMap.Empty;

			return new UniqueIdMap (src, dest);
		}

		/// <summary>
		/// Asynchronously copy the specified messages to the destination folder.
		/// </summary>
		/// <remarks>
		/// Copies the specified messages to the destination folder.
		/// </remarks>
		/// <returns>The UID mapping of the messages in the destination folder, if available; otherwise an empty mapping.</returns>
		/// <param name="uids">The UIDs of the messages to copy.</param>
		/// <param name="request">The copy request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para>One or more of the <paramref name="uids"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para>The <see cref="ICopyRequest.Destination"/> folder does not belong to the <see cref="ImapClient"/>.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ICopyRequest.Destination"/> folder does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.NotSupportedException">
		/// The IMAP server does not support the UIDPLUS extension.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<UniqueIdMap> CopyToAsync (IList<UniqueId> uids, ICopyRequest request, CancellationToken cancellationToken = default)
		{
			if (request == null)
				throw new ArgumentNullException (nameof (request));

			var destination = request.Destination;

			ValidateArguments (uids, destination);

			CheckState (true, false);

			if (uids.Count == 0)
				return UniqueIdMap.Empty;

			if (!Engine.Capabilities.Contains (ImapCapability.UidPlus)) {
				var indexes = await GetIndexesAsync (uids, cancellationToken).ConfigureAwait (false);

				request.OnStarted (this, uids);

				await CopyToAsync (indexes, new CopyRequest (destination), cancellationToken).ConfigureAwait (false);

				request.OnCompleted (this, UniqueIdMap.Empty);

				return UniqueIdMap.Empty;
			}

			UniqueIdSet? dest = null;
			UniqueIdSet? src = null;

			foreach (var ic in Engine.CreateCommands (cancellationToken, this, "UID COPY %s %F\r\n", uids, destination)) {
				var chunk = ic.UniqueIds!;

				request.OnStarted (this, chunk);

				ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
				Engine.QueueCommand (ic);
				await Engine.RunAsync (ic).ConfigureAwait (false);

				var copied = ProcessCopyToResponse (ic, destination, ref src, ref dest);

				request.OnCompleted (this, copied);
			}

			if (src == null || dest == null)
				return UniqueIdMap.Empty;

			return new UniqueIdMap (src, dest);
		}

		UniqueIdMap ProcessMoveToResponse (ImapCommand ic, IMailFolder destination, ref UniqueIdSet? src, ref UniqueIdSet? dest)
		{
			ProcessMoveToResponse (ic, destination);

			return GetCopiedUids (ic, ref src, ref dest);
		}

		/// <summary>
		/// Move the specified messages to the destination folder.
		/// </summary>
		/// <remarks>
		/// <para>Moves the specified messages to the destination folder.</para>
		/// <para>If the IMAP server supports the MOVE extension (check the <see cref="ImapClient.Capabilities"/>
		/// property for the <see cref="ImapCapability.Move"/> flag), then this operation will be atomic.
		/// Otherwise, MailKit implements this by first copying the messages to the destination folder, then
		/// marking them for deletion in the originating folder, and finally expunging them (see
		/// <see cref="Expunge(IList{UniqueId},IExpungeRequest,CancellationToken)"/> for more information about how a
		/// subset of messages are expunged). Since the server could disconnect at any point between those 3
		/// (or more) commands, it is advisable for clients to implement their own logic for moving messages when
		/// the IMAP server does not support the MOVE command in order to better handle spontaneous server
		/// disconnects and other error conditions.</para>
		/// </remarks>
		/// <returns>The UID mapping of the messages in the destination folder, if available; otherwise an empty mapping.</returns>
		/// <param name="uids">The UIDs of the messages to move.</param>
		/// <param name="request">The move request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uids"/> is empty.</para>
		/// <para>-or-</para>
		/// <para>One or more of the <paramref name="uids"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para>The <see cref="IMoveRequest.Destination"/> folder does not belong to the <see cref="ImapClient"/>.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="IMoveRequest.Destination"/> folder does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override UniqueIdMap MoveTo (IList<UniqueId> uids, IMoveRequest request, CancellationToken cancellationToken = default)
		{
			if (request == null)
				throw new ArgumentNullException (nameof (request));

			var destination = request.Destination;

			ValidateArguments (uids, destination);

			CheckState (true, true);

			if (uids.Count == 0)
				return UniqueIdMap.Empty;

			if (!Engine.Capabilities.Contains (ImapCapability.Move)) {
				request.OnStarted (this, uids);

				var copied = CopyTo (uids, new CopyRequest (destination), cancellationToken);
				Store (uids, AddDeletedFlag, cancellationToken);
				Expunge (uids, new ExpungeRequest (), cancellationToken);

				request.OnCompleted (this, copied);

				return copied;
			}

			if (!Engine.Capabilities.Contains (ImapCapability.UidPlus)) {
				var indexes = GetIndexes (uids, cancellationToken);

				request.OnStarted (this, uids);

				MoveTo (indexes, new MoveRequest (destination), cancellationToken);

				request.OnCompleted (this, UniqueIdMap.Empty);

				return UniqueIdMap.Empty;
			}

			UniqueIdSet? dest = null;
			UniqueIdSet? src = null;

			foreach (var ic in Engine.CreateCommands (cancellationToken, this, "UID MOVE %s %F\r\n", uids, destination)) {
				var chunk = ic.UniqueIds!;

				request.OnStarted (this, chunk);

				ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
				Engine.QueueCommand (ic);
				Engine.Run (ic);

				var moved = ProcessMoveToResponse (ic, destination, ref src, ref dest);

				request.OnCompleted (this, moved);
			}

			if (dest == null)
				return UniqueIdMap.Empty;

			return new UniqueIdMap (src!, dest);
		}

		/// <summary>
		/// Asynchronously move the specified messages to the destination folder.
		/// </summary>
		/// <remarks>
		/// <para>Moves the specified messages to the destination folder.</para>
		/// <para>If the IMAP server supports the MOVE extension (check the <see cref="ImapClient.Capabilities"/>
		/// property for the <see cref="ImapCapability.Move"/> flag), then this operation will be atomic.
		/// Otherwise, MailKit implements this by first copying the messages to the destination folder, then
		/// marking them for deletion in the originating folder, and finally expunging them (see
		/// <see cref="Expunge(IList{UniqueId},IExpungeRequest,CancellationToken)"/> for more information about how a
		/// subset of messages are expunged). Since the server could disconnect at any point between those 3
		/// (or more) commands, it is advisable for clients to implement their own logic for moving messages when
		/// the IMAP server does not support the MOVE command in order to better handle spontaneous server
		/// disconnects and other error conditions.</para>
		/// </remarks>
		/// <returns>The UID mapping of the messages in the destination folder, if available; otherwise an empty mapping.</returns>
		/// <param name="uids">The UIDs of the messages to move.</param>
		/// <param name="request">The move request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="uids"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para><paramref name="uids"/> is empty.</para>
		/// <para>-or-</para>
		/// <para>One or more of the <paramref name="uids"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para>The <see cref="IMoveRequest.Destination"/> folder does not belong to the <see cref="ImapClient"/>.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="IMoveRequest.Destination"/> folder does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task<UniqueIdMap> MoveToAsync (IList<UniqueId> uids, IMoveRequest request, CancellationToken cancellationToken = default)
		{
			if (request == null)
				throw new ArgumentNullException (nameof (request));

			var destination = request.Destination;

			ValidateArguments (uids, destination);

			CheckState (true, true);

			if (uids.Count == 0)
				return UniqueIdMap.Empty;

			if (!Engine.Capabilities.Contains (ImapCapability.Move)) {
				request.OnStarted (this, uids);

				var copied = await CopyToAsync (uids, new CopyRequest (destination), cancellationToken).ConfigureAwait (false);
				await StoreAsync (uids, AddDeletedFlag, cancellationToken).ConfigureAwait (false);
				await ExpungeAsync (uids, new ExpungeRequest (), cancellationToken).ConfigureAwait (false);

				request.OnCompleted (this, copied);

				return copied;
			}

			if (!Engine.Capabilities.Contains (ImapCapability.UidPlus)) {
				var indexes = await GetIndexesAsync (uids, cancellationToken).ConfigureAwait (false);

				request.OnStarted (this, uids);

				await MoveToAsync (indexes, new MoveRequest (destination), cancellationToken).ConfigureAwait (false);

				request.OnCompleted (this, UniqueIdMap.Empty);

				return UniqueIdMap.Empty;
			}

			UniqueIdSet? dest = null;
			UniqueIdSet? src = null;

			foreach (var ic in Engine.CreateCommands (cancellationToken, this, "UID MOVE %s %F\r\n", uids, destination)) {
				var chunk = ic.UniqueIds!;

				request.OnStarted (this, chunk);

				ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
				Engine.QueueCommand (ic);
				await Engine.RunAsync (ic).ConfigureAwait (false);

				var moved = ProcessMoveToResponse (ic, destination, ref src, ref dest);

				request.OnCompleted (this, moved);
			}

			if (dest == null)
				return UniqueIdMap.Empty;

			return new UniqueIdMap (src!, dest);
		}

		void ValidateArguments (IList<int> indexes, IMailFolder destination)
		{
			if (indexes == null)
				throw new ArgumentNullException (nameof (indexes));

			CheckValidDestination (destination);
		}

		ImapCommand? CreateCopyToCommand (IList<int> indexes, IMailFolder destination, CancellationToken cancellationToken)
		{
			ValidateArguments (indexes, destination);

			CheckState (true, false);
			CheckAllowIndexes ();

			if (indexes.Count == 0)
				return null;

			var command = new StringBuilder ("COPY ");
			ImapUtils.FormatIndexSet (Engine, command, indexes);
			command.Append (" %F\r\n");

			return new ImapCommand (Engine, cancellationToken, this, command.ToString (), destination);
		}

		void ProcessCopyToResponse (ImapCommand ic, IMailFolder destination)
		{
			ProcessResponseCodes (ic, destination);

			ic.ThrowIfNotOk ("COPY");
		}

		/// <summary>
		/// Copy the specified messages to the destination folder.
		/// </summary>
		/// <remarks>
		/// Copies the specified messages to the destination folder.
		/// </remarks>
		/// <param name="indexes">The indexes of the messages to copy.</param>
		/// <param name="request">The copy request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="indexes"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para>One or more of the <paramref name="indexes"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para>The <see cref="ICopyRequest.Destination"/> folder does not belong to the <see cref="ImapClient"/>.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ICopyRequest.Destination"/> folder does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void CopyTo (IList<int> indexes, ICopyRequest request, CancellationToken cancellationToken = default)
		{
			if (request == null)
				throw new ArgumentNullException (nameof (request));

			var destination = request.Destination;
			var ic = CreateCopyToCommand (indexes, destination, cancellationToken);

			if (ic == null)
				return;

			request.OnStarted (this, indexes);

			ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
			Engine.QueueCommand (ic);
			Engine.Run (ic);

			ProcessCopyToResponse (ic, destination);

			request.OnCompleted (this, indexes);
		}

		/// <summary>
		/// Asynchronously copy the specified messages to the destination folder.
		/// </summary>
		/// <remarks>
		/// Copies the specified messages to the destination folder.
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="indexes">The indexes of the messages to copy.</param>
		/// <param name="request">The copy request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="indexes"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para>One or more of the <paramref name="indexes"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para>The <see cref="ICopyRequest.Destination"/> folder does not belong to the <see cref="ImapClient"/>.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="ICopyRequest.Destination"/> folder does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task CopyToAsync (IList<int> indexes, ICopyRequest request, CancellationToken cancellationToken = default)
		{
			if (request == null)
				throw new ArgumentNullException (nameof (request));

			var destination = request.Destination;
			var ic = CreateCopyToCommand (indexes, destination, cancellationToken);

			if (ic == null)
				return;

			request.OnStarted (this, indexes);

			ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
			Engine.QueueCommand (ic);
			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessCopyToResponse (ic, destination);

			request.OnCompleted (this, indexes);
		}

		ImapCommand? CreateMoveToCommand (IList<int> indexes, IMailFolder destination, CancellationToken cancellationToken)
		{
			ValidateArguments (indexes, destination);

			CheckState (true, true);
			CheckAllowIndexes ();

			if (indexes.Count == 0)
				return null;

			var command = new StringBuilder ("MOVE ");
			ImapUtils.FormatIndexSet (Engine, command, indexes);
			command.Append (" %F\r\n");

			return new ImapCommand (Engine, cancellationToken, this, command.ToString (), destination);
		}

		void ProcessMoveToResponse (ImapCommand ic, IMailFolder destination)
		{
			ProcessResponseCodes (ic, destination);

			ic.ThrowIfNotOk ("MOVE");
		}

		/// <summary>
		/// Move the specified messages to the destination folder.
		/// </summary>
		/// <remarks>
		/// <para>If the IMAP server supports the MOVE command, then the MOVE command will be used. Otherwise,
		/// the messages will first be copied to the destination folder and then marked as \Deleted in the
		/// originating folder. Since the server could disconnect at any point between those 2 operations, it
		/// may be advisable to implement your own logic for moving messages in this case in order to better
		/// handle spontaneous server disconnects and other error conditions.</para>
		/// </remarks>
		/// <param name="indexes">The indexes of the messages to move.</param>
		/// <param name="request">The move request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="indexes"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para>One or more of the <paramref name="indexes"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para>The <see cref="IMoveRequest.Destination"/> folder does not belong to the <see cref="ImapClient"/>.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="IMoveRequest.Destination"/> folder does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override void MoveTo (IList<int> indexes, IMoveRequest request, CancellationToken cancellationToken = default)
		{
			if (request == null)
				throw new ArgumentNullException (nameof (request));

			var destination = request.Destination;

			if (!Engine.Capabilities.Contains (ImapCapability.Move)) {
				ValidateArguments (indexes, destination);

				CheckState (true, true);
				CheckAllowIndexes ();

				if (indexes.Count == 0)
					return;

				request.OnStarted (this, indexes);

				CopyTo (indexes, new CopyRequest (destination), cancellationToken);
				Store (indexes, AddDeletedFlag, cancellationToken);

				request.OnCompleted (this, indexes);

				return;
			}

			var ic = CreateMoveToCommand (indexes, destination, cancellationToken);

			if (ic == null)
				return;

			request.OnStarted (this, indexes);

			ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
			Engine.QueueCommand (ic);
			Engine.Run (ic);

			ProcessMoveToResponse (ic, destination);

			request.OnCompleted (this, indexes);
		}

		/// <summary>
		/// Asynchronously move the specified messages to the destination folder.
		/// </summary>
		/// <remarks>
		/// <para>If the IMAP server supports the MOVE command, then the MOVE command will be used. Otherwise,
		/// the messages will first be copied to the destination folder and then marked as \Deleted in the
		/// originating folder. Since the server could disconnect at any point between those 2 operations, it
		/// may be advisable to implement your own logic for moving messages in this case in order to better
		/// handle spontaneous server disconnects and other error conditions.</para>
		/// </remarks>
		/// <returns>An awaitable task.</returns>
		/// <param name="indexes">The indexes of the messages to move.</param>
		/// <param name="request">The move request.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <exception cref="System.ArgumentNullException">
		/// <para><paramref name="indexes"/> is <see langword="null" />.</para>
		/// <para>-or-</para>
		/// <para><paramref name="request"/> is <see langword="null" />.</para>
		/// </exception>
		/// <exception cref="System.ArgumentException">
		/// <para>One or more of the <paramref name="indexes"/> is invalid.</para>
		/// <para>-or-</para>
		/// <para>The <see cref="IMoveRequest.Destination"/> folder does not belong to the <see cref="ImapClient"/>.</para>
		/// </exception>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotFoundException">
		/// The <see cref="IMoveRequest.Destination"/> folder does not exist.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open in read-write mode.
		/// </exception>
		/// <exception cref="System.OperationCanceledException">
		/// The operation was canceled via the cancellation token.
		/// </exception>
		/// <exception cref="System.IO.IOException">
		/// An I/O error occurred.
		/// </exception>
		/// <exception cref="ImapProtocolException">
		/// The server's response contained unexpected tokens.
		/// </exception>
		/// <exception cref="ImapCommandException">
		/// The server replied with a NO or BAD response.
		/// </exception>
		public override async Task MoveToAsync (IList<int> indexes, IMoveRequest request, CancellationToken cancellationToken = default)
		{
			if (request == null)
				throw new ArgumentNullException (nameof (request));

			var destination = request.Destination;

			if (!Engine.Capabilities.Contains (ImapCapability.Move)) {
				ValidateArguments (indexes, destination);

				CheckState (true, true);
				CheckAllowIndexes ();

				if (indexes.Count == 0)
					return;

				request.OnStarted (this, indexes);

				await CopyToAsync (indexes, new CopyRequest (destination), cancellationToken).ConfigureAwait (false);
				await StoreAsync (indexes, AddDeletedFlag, cancellationToken).ConfigureAwait (false);

				request.OnCompleted (this, indexes);

				return;
			}

			var ic = CreateMoveToCommand (indexes, destination, cancellationToken);

			if (ic == null)
				return;

			request.OnStarted (this, indexes);

			ic.InProgressHandler = (processed, total) => request.OnProgress (this, processed, total);
			Engine.QueueCommand (ic);
			await Engine.RunAsync (ic).ConfigureAwait (false);

			ProcessMoveToResponse (ic, destination);

			request.OnCompleted (this, indexes);
		}

		#region IEnumerable<MimeMessage> implementation

		/// <summary>
		/// Get an enumerator for the messages in the folder.
		/// </summary>
		/// <remarks>
		/// Gets an enumerator for the messages in the folder.
		/// </remarks>
		/// <returns>The enumerator.</returns>
		/// <exception cref="System.ObjectDisposedException">
		/// The <see cref="ImapClient"/> has been disposed.
		/// </exception>
		/// <exception cref="ServiceNotConnectedException">
		/// The <see cref="ImapClient"/> is not connected.
		/// </exception>
		/// <exception cref="ServiceNotAuthenticatedException">
		/// The <see cref="ImapClient"/> is not authenticated.
		/// </exception>
		/// <exception cref="FolderNotOpenException">
		/// The <see cref="ImapFolder"/> is not currently open.
		/// </exception>
		public override IEnumerator<MimeMessage> GetEnumerator ()
		{
			CheckState (true, false);

			for (int i = 0; i < Count; i++)
				yield return GetMessage (i, CancellationToken.None);

			yield break;
		}

		#endregion

		#region Untagged response handlers called by ImapEngine

		internal void OnExists (int count)
		{
			var session = Engine.IdleSession;
			int previous = Count;

			if (session != null) {
				if (queuedExpunges > 0)
					session.OnEvent (new CountChangedIdleEvent (this, previous + queuedExpunges, previous));

				if (count != previous)
					session.OnEvent (new CountChangedIdleEvent (this, previous, count));
			}

			queuedExpunges = 0;
			Count = count;

			OnCountChanged ();
		}

		internal void OnExpunge (int index)
		{
			// Note: It is not required for the IMAP server to send an explicit untagged `* # EXISTS` response if it sends
			// untagged `* # EXPUNGE` responses, so we queue a CountChanged event (that is only emitted if the server does
			// NOT send the `* # EXISTS` response).
			queuedExpunges++;
			Count--;

			Engine.IdleSession?.OnEvent (new MessageExpungedIdleEvent (this, index));

			OnMessageExpunged (new MessageEventArgs (index));
		}

		internal void FlushQueuedEvents ()
		{
			if (queuedExpunges > 0) {
				int previous = Count + queuedExpunges;

				queuedExpunges = 0;

				Engine.IdleSession?.OnEvent (new CountChangedIdleEvent (this, previous, Count));

				OnCountChanged ();
			}
		}

		void OnFetchAsyncCompleted (MessageSummary message)
		{
			int index = message.Index;
			UniqueId? uid = null;

			if ((message.Fields & MessageSummaryItems.UniqueId) != 0)
				uid = message.UniqueId;

			Engine.IdleSession?.OnEvent (new MessageChangedIdleEvent (this, message));

			if (message.Flags.HasValue) {
				var args = new MessageFlagsChangedEventArgs (index, message.Flags.Value, (HashSet<string>) message.Keywords) {
					ModSeq = message.ModSeq,
					UniqueId = uid
				};

				OnMessageFlagsChanged (args);
			}

			if (message.GMailLabels != null) {
				var args = new MessageLabelsChangedEventArgs (index, message.GMailLabels) {
					ModSeq = message.ModSeq,
					UniqueId = uid
				};

				OnMessageLabelsChanged (args);
			}

			if (message.Annotations != null) {
				var args = new AnnotationsChangedEventArgs (index, message.Annotations) {
					ModSeq = message.ModSeq,
					UniqueId = uid
				};

				OnAnnotationsChanged (args);
			}

			if (message.ModSeq.HasValue) {
				var args = new ModSeqChangedEventArgs (index, message.ModSeq.Value) {
					UniqueId = uid
				};

				OnModSeqChanged (args);
			}

			if (message.Fields != MessageSummaryItems.None)
				OnMessageSummaryFetched (message);
		}

		internal void OnUntaggedFetchResponse (ImapEngine engine, int index, CancellationToken cancellationToken)
		{
			var message = new MessageSummary (index);

			ParseSummaryItems (engine, message, OnFetchAsyncCompleted, cancellationToken);
		}

		internal Task OnUntaggedFetchResponseAsync (ImapEngine engine, int index, CancellationToken cancellationToken)
		{
			var message = new MessageSummary (index);

			return ParseSummaryItemsAsync (engine, message, OnFetchAsyncCompleted, cancellationToken);
		}

		internal void OnRecent (int count)
		{
			if (Recent == count)
				return;

			Recent = count;

			Engine.IdleSession?.OnEvent (new FolderStatusChangedIdleEvent (this, StatusItems.Recent));

			OnRecentChanged ();
		}

		void OnVanished (bool earlier, ImapToken token)
		{
			var vanished = ImapEngine.ParseUidSet (token, UidValidity, out _, out _, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "VANISHED", token);

			Engine.IdleSession?.OnEvent (new MessagesVanishedIdleEvent (this, vanished, earlier));

			OnMessagesVanished (new MessagesVanishedEventArgs (vanished, earlier));

			if (!earlier) {
				int previous = Count;

				Count -= vanished.Count;

				Engine.IdleSession?.OnEvent (new CountChangedIdleEvent (this, previous, Count));

				OnCountChanged ();
			}
		}

		internal void OnVanished (ImapEngine engine, CancellationToken cancellationToken)
		{
			var token = engine.ReadToken (cancellationToken);
			bool earlier = false;

			if (token.Type == ImapTokenType.OpenParen) {
				do {
					token = engine.ReadToken (cancellationToken);

					if (token.Type == ImapTokenType.CloseParen)
						break;

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "VANISHED", token);

					var atom = (string) token.Value;

					if (atom.Equals ("EARLIER", StringComparison.OrdinalIgnoreCase))
						earlier = true;
				} while (true);

				token = engine.ReadToken (cancellationToken);
			}

			OnVanished (earlier, token);
		}

		internal async Task OnVanishedAsync (ImapEngine engine, CancellationToken cancellationToken)
		{
			var token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);
			bool earlier = false;

			if (token.Type == ImapTokenType.OpenParen) {
				do {
					token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);

					if (token.Type == ImapTokenType.CloseParen)
						break;

					ImapEngine.AssertToken (token, ImapTokenType.Atom, ImapEngine.GenericUntaggedResponseSyntaxErrorFormat, "VANISHED", token);

					var atom = (string) token.Value;

					if (atom.Equals ("EARLIER", StringComparison.OrdinalIgnoreCase))
						earlier = true;
				} while (true);

				token = await engine.ReadTokenAsync (cancellationToken).ConfigureAwait (false);
			}

			OnVanished (earlier, token);
		}

		internal void UpdateAttributes (FolderAttributes attrs)
		{
			var unsubscribed = false;
			var subscribed = false;

			if ((attrs & FolderAttributes.Subscribed) == 0)
				unsubscribed = (Attributes & FolderAttributes.Subscribed) != 0;
			else
				subscribed = (Attributes & FolderAttributes.Subscribed) == 0;

			var deleted = ((attrs & FolderAttributes.NonExistent) != 0) &&
				(Attributes & FolderAttributes.NonExistent) == 0;

			Attributes = attrs;

			if (unsubscribed)
				OnUnsubscribed ();

			if (subscribed)
				OnSubscribed ();

			if (deleted)
				OnDeleted ();
		}

		internal void UpdateAcceptedFlags (MessageFlags flags, IReadOnlySetOfStrings keywords)
		{
			AcceptedKeywords = keywords;
			AcceptedFlags = flags;
		}

		internal void UnsetAcceptedFlags ()
		{
			((HashSet<string>) AcceptedKeywords).Clear ();
			AcceptedFlags = MessageFlags.None;
		}

		internal void UnsetPermanentFlags ()
		{
			((HashSet<string>) PermanentKeywords).Clear ();
			PermanentFlags = MessageFlags.None;
		}

		internal void UpdateIsNamespace (bool value)
		{
			IsNamespace = value;
		}

		internal void UpdateUnread (int count)
		{
			if (Unread == count)
				return;

			Unread = count;

			Engine.IdleSession?.OnEvent (new FolderStatusChangedIdleEvent (this, StatusItems.Unread));

			OnUnreadChanged ();
		}

		internal void UpdateUidNext (UniqueId uid)
		{
			if (UidNext.HasValue && UidNext.Value == uid)
				return;

			UidNext = uid;

			Engine.IdleSession?.OnEvent (new FolderStatusChangedIdleEvent (this, StatusItems.UidNext));

			OnUidNextChanged ();
		}

		internal void UpdateAppendLimit (uint? limit)
		{
			AppendLimit = limit;
		}

		internal void UpdateSize (long? size)
		{
			if (Size == size)
				return;

			Size = size;

			Engine.IdleSession?.OnEvent (new FolderStatusChangedIdleEvent (this, StatusItems.Size));

			OnSizeChanged ();
		}

		internal void UpdateDeletedCount (int? deleted)
		{
			if (DeletedCount == deleted)
				return;

			DeletedCount = deleted;

			Engine.IdleSession?.OnEvent (new FolderStatusChangedIdleEvent (this, StatusItems.Deleted));

			OnDeletedCountChanged ();
		}

		internal void UpdateDeletedStorageSize (long? size)
		{
			if (DeletedStorageSize == size)
				return;

			DeletedStorageSize = size;

			Engine.IdleSession?.OnEvent (new FolderStatusChangedIdleEvent (this, StatusItems.DeletedStorage));

			OnDeletedStorageSizeChanged ();
		}

		internal void UpdateId (string id)
		{
			if (Id == id)
				return;

			Id = id;

			Engine.IdleSession?.OnEvent (new FolderStatusChangedIdleEvent (this, StatusItems.MailboxId));

			OnIdChanged ();
		}

		internal void UpdateHighestModSeq (ulong modseq)
		{
			if (HighestModSeq == modseq)
				return;

			HighestModSeq = modseq;

			Engine.IdleSession?.OnEvent (new FolderStatusChangedIdleEvent (this, StatusItems.HighestModSeq));

			OnHighestModSeqChanged ();
		}

		internal void UpdateUidValidity (uint validity)
		{
			if (UidValidity == validity)
				return;

			UidValidity = validity;

			Engine.IdleSession?.OnEvent (new FolderStatusChangedIdleEvent (this, StatusItems.UidValidity));

			OnUidValidityChanged ();
		}

		internal void OnRenamed (string encodedName, char delim, FolderAttributes attrs)
		{
			var oldFullName = FullName;

			EncodedName = encodedName;
			FullName = Engine.DecodeMailboxName (encodedName);
			Name = GetBaseName (FullName, delim);
			DirectorySeparator = delim;
			Attributes = attrs;

			OnRenamed (oldFullName, FullName);
		}

		#endregion

		#endregion
	}
}
