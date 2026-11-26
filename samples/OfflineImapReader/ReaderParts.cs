//
// ReaderParts.cs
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

using System.Globalization;
using MailKit;
using MailKit.Net.Imap.Offline;
using MimeKit;
using MimeKit.Text;

namespace OfflineImapReader;

static class ReaderParts
{
	internal static async Task<string> ReadTextAsync (OfflineImapAccount account, OfflineImapMessageSummary summary, CancellationToken token)
	{
		var part = summary.TextBody ?? summary.HtmlBody;
		if (part == null)
			return summary.Body == null ? "[Body structure not cached.]" : "[No displayable text body.]";
		using var entity = await account.GetBodyPartAsync (summary.Key, part, token);
		if (entity is not TextPart text || !(text.IsPlain || text.IsHtml))
			throw new InvalidDataException ("The downloaded section is not a plain-text or HTML body.");
		return text.IsHtml ? new HtmlToText ().Convert (text.Text) : text.Text;
	}

	internal static IEnumerable<(BodyPart Part, string Name)> ListAttachments (BodyPart root)
	{
		var stack = new Stack<(BodyPart Part, string Section)> ();
		stack.Push ((root, root is BodyPartMultipart ? "" : "1"));
		while (stack.Count > 0) {
			var (part, section) = stack.Pop ();
			if (part is BodyPartMultipart multipart) {
				if (section.Length > 0 && multipart.ContentDisposition?.IsAttachment == true && multipart.PartSpecifier == section)
					yield return (multipart, multipart.ContentDisposition.FileName ?? multipart.ContentType.MimeType);
				for (int i = multipart.BodyParts.Count - 1; i >= 0; i--) {
					var number = (i + 1).ToString (CultureInfo.InvariantCulture);
					stack.Push ((multipart.BodyParts[i], section.Length == 0 ? number : section + "." + number));
				}
			} else if (part is BodyPartBasic basic) {
				if (basic.IsAttachment || basic.FileName != null || basic is BodyPartMessage) {
					// The body of an attached message shares its parent's metadata path,
					// but a single-part embedded body is addressed as section N.1.
					var target = section == part.PartSpecifier ? part : new BodyPartBasic (part.ContentType, section);
					yield return (target, basic.FileName ?? basic.ContentType.MimeType);
				}
				if (basic is BodyPartMessage embedded && embedded.Body != null)
					stack.Push ((embedded.Body, embedded.Body is BodyPartMultipart ? section : section + ".1"));
			}
		}
	}

	internal static async Task SaveAsync (OfflineImapAccount account, Guid key, BodyPart part, string destination, CancellationToken token)
	{
		using var entity = await account.GetBodyPartAsync (key, part, token);
		// Never use a sender-supplied filename as a path or publish a partial file.
		var path = Path.GetFullPath (destination);
		var temp = Path.Combine (Path.GetDirectoryName (path)!, Path.GetRandomFileName ());
		var output = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
		try {
			using (output) {
				if (entity is MimePart leaf && leaf.Content != null)
					await leaf.Content.DecodeToAsync (output, token);
				else if (entity is MessagePart message && message.Message != null)
					await message.Message.WriteToAsync (output, token);
				else if (entity is Multipart)
					await entity.WriteToAsync (output, token);
				else
					throw new InvalidDataException ("The attachment has no decodable content.");
			}
			File.Move (temp, path);
		} catch {
			File.Delete (temp);
			throw;
		}
	}
}
