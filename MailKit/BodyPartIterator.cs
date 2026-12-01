//
// BodyPartIterator.cs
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
using System.Collections;
using System.Globalization;
using System.Collections.Generic;

namespace MailKit {
	/// <summary>
	/// A depth-first iterator over an IMAP body structure.
	/// </summary>
	/// <remarks>
	/// Visits the root before its descendants, including multipart containers and the bodies
	/// of encapsulated messages. Traversal uses an explicit stack proportional to the nesting
	/// depth and does not fetch message content. Do not modify the tree while traversing it.
	/// </remarks>
	public sealed class BodyPartIterator : IEnumerator<BodyPart>
	{
		readonly List<(BodyPart Part, int Index)> path = new List<(BodyPart, int)> ();
		bool beforeRoot = true;
		bool skipChildren;

		/// <summary>
		/// Create an iterator for a body structure.
		/// </summary>
		/// <remarks>
		/// The iterator starts before the root. Call <see cref="MoveNext"/> to visit it.
		/// </remarks>
		/// <param name="root">The root body part, typically <see cref="IMessageSummary.Body"/>.</param>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="root"/> is <see langword="null"/>.
		/// </exception>
		public BodyPartIterator (BodyPart root)
		{
			Root = root ?? throw new ArgumentNullException (nameof (root));
		}

		/// <summary>
		/// Get the root of the traversal.
		/// </summary>
		/// <value>The body part supplied to the constructor.</value>
		public BodyPart Root { get; }

		/// <summary>
		/// Get the depth of the current part.
		/// </summary>
		/// <value>The number of ancestors, or zero at the root.</value>
		/// <exception cref="InvalidOperationException">
		/// The iterator is not positioned on a part.
		/// </exception>
		public int Depth {
			get {
				if (path.Count == 0)
					throw new InvalidOperationException ();

				return path.Count - 1;
			}
		}

		/// <summary>
		/// Get the current body part.
		/// </summary>
		/// <value>The original part, with its IMAP part specifier unchanged.</value>
		/// <exception cref="InvalidOperationException">
		/// The iterator is not positioned on a part.
		/// </exception>
		public BodyPart Current {
			get { return path[Depth].Part; }
		}

		object IEnumerator.Current {
			get { return Current; }
		}

		/// <summary>
		/// Get the parent of the current part.
		/// </summary>
		/// <value>The enclosing multipart or message part, or <see langword="null"/> at the root.</value>
		/// <exception cref="InvalidOperationException">
		/// The iterator is not positioned on a part.
		/// </exception>
		public BodyPart? Parent {
			get { return Depth > 0 ? path[path.Count - 2].Part : null; }
		}

		/// <summary>
		/// Get the sibling index of the current part.
		/// </summary>
		/// <value>The zero-based index in the parent's multipart collection, or -1 if there is no multipart parent.</value>
		/// <exception cref="InvalidOperationException">
		/// The iterator is not positioned on a part.
		/// </exception>
		public int Index {
			get { return path[Depth].Index; }
		}

		/// <summary>
		/// Get the nearest enclosing message part.
		/// </summary>
		/// <value>The enclosing <see cref="BodyPartMessage"/>, or <see langword="null"/> in the outer message.</value>
		/// <exception cref="InvalidOperationException">
		/// The iterator is not positioned on a part.
		/// </exception>
		public BodyPartMessage? CurrentMessage {
			get {
				for (int i = Depth - 1; i >= 0; i--) {
					if (path[i].Part is BodyPartMessage message)
						return message;
				}

				return null;
			}
		}

		/// <summary>
		/// Get an ancestor of the current part.
		/// </summary>
		/// <param name="generation">The number of levels to ascend; one denotes the parent.</param>
		/// <returns>The ancestor at the requested generation.</returns>
		/// <exception cref="InvalidOperationException">
		/// The iterator is not positioned on a part.
		/// </exception>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="generation"/> is less than one or greater than <see cref="Depth"/>.
		/// </exception>
		public BodyPart GetAncestor (int generation)
		{
			int depth = Depth;

			if (generation < 1 || generation > depth)
				throw new ArgumentOutOfRangeException (nameof (generation));

			return path[depth - generation].Part;
		}

		/// <summary>
		/// Get the navigation path of the current part.
		/// </summary>
		/// <remarks>
		/// As in <see cref="MimeKit.MimeIterator"/>, a multipart message body is addressed
		/// by a terminal zero, and its children are numbered starting at one. Use the
		/// current part's <see cref="BodyPart.PartSpecifier"/> instead for IMAP fetches.
		/// </remarks>
		/// <value>The dot-separated path accepted by <see cref="MoveTo"/>.</value>
		/// <exception cref="InvalidOperationException">
		/// The iterator is not positioned on a part.
		/// </exception>
		public string PathSpecifier {
			get {
				var builder = new StringBuilder ();
				int last = Depth;

				for (int i = 0; i <= last; i++) {
					var (part, index) = path[i];
					bool multipartBody = index == -1 && part is BodyPartMultipart;

					if (multipartBody && i != last)
						continue;

					if (builder.Length > 0)
						builder.Append ('.');

					int number = index >= 0 ? index + 1 : multipartBody ? 0 : 1;

					builder.Append (number.ToString (CultureInfo.InvariantCulture));
				}

				return builder.ToString ();
			}
		}

		/// <summary>
		/// Position the iterator at a navigation path.
		/// </summary>
		/// <remarks>
		/// A well-formed path that does not exist positions the iterator past the end.
		/// </remarks>
		/// <param name="pathSpecifier">A path in the format returned by <see cref="PathSpecifier"/>.</param>
		/// <returns><see langword="true"/> if the specified part exists; otherwise, <see langword="false"/>.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="pathSpecifier"/> is <see langword="null"/>.
		/// </exception>
		/// <exception cref="ArgumentException">
		/// <paramref name="pathSpecifier"/> is empty.
		/// </exception>
		/// <exception cref="FormatException">
		/// A path component is not a non-negative integer.
		/// </exception>
		public bool MoveTo (string pathSpecifier)
		{
			if (pathSpecifier == null)
				throw new ArgumentNullException (nameof (pathSpecifier));

			if (pathSpecifier.Length == 0)
				throw new ArgumentException ("The path cannot be empty.", nameof (pathSpecifier));

			var components = pathSpecifier.Split ('.');
			var numbers = new int[components.Length];

			for (int i = 0; i < components.Length; i++) {
				if (!int.TryParse (components[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
					throw new FormatException ("Invalid path specifier.");
			}

			Reset ();
			MoveNext ();

			int n = 0;

			while (n < numbers.Length) {
				var (part, index) = path[path.Count - 1];

				if (index == -1) {
					if (part is not BodyPartMultipart) {
						if (numbers[n++] != 1)
							break;

						if (n == numbers.Length)
							return true;
					} else if (numbers[n] == 0) {
						if (n + 1 == numbers.Length)
							return true;
						break;
					}
				}

				if (part is BodyPartMessage message && message.Body != null) {
					path.Add ((message.Body, -1));
				} else if (part is BodyPartMultipart multipart && numbers[n] > 0 && numbers[n] <= multipart.BodyParts.Count) {
					int child = numbers[n++] - 1;

					path.Add ((multipart.BodyParts[child], child));

					if (n == numbers.Length)
						return true;
				} else {
					break;
				}
			}

			path.Clear ();

			return false;
		}

		/// <summary>
		/// Advance to the next part in depth-first order.
		/// </summary>
		/// <returns><see langword="true"/> if a part was reached; otherwise, <see langword="false"/>.</returns>
		public bool MoveNext ()
		{
			if (beforeRoot) {
				beforeRoot = false;
				path.Add ((Root, -1));
				return true;
			}

			if (path.Count == 0)
				return false;

			if (!skipChildren) {
				if (Current is BodyPartMessage message && message.Body != null) {
					path.Add ((message.Body, -1));
					return true;
				}

				if (Current is BodyPartMultipart multipart && multipart.BodyParts.Count > 0) {
					path.Add ((multipart.BodyParts[0], 0));
					return true;
				}
			}

			skipChildren = false;

			while (path.Count > 0) {
				int next = Index + 1;

				path.RemoveAt (path.Count - 1);

				if (path.Count > 0 && Current is BodyPartMultipart parent && next < parent.BodyParts.Count) {
					path.Add ((parent.BodyParts[next], next));
					return true;
				}
			}

			return false;
		}

		/// <summary>
		/// Skip the descendants of the current part on the next move.
		/// </summary>
		/// <remarks>
		/// This skips an entire multipart or encapsulated message and has no effect on a leaf.
		/// </remarks>
		/// <exception cref="InvalidOperationException">
		/// The iterator is not positioned on a part.
		/// </exception>
		public void SkipChildren ()
		{
			if (path.Count == 0)
				throw new InvalidOperationException ();

			skipChildren = true;
		}

		/// <summary>
		/// Position the iterator before the root.
		/// </summary>
		public void Reset ()
		{
			path.Clear ();
			beforeRoot = true;
			skipChildren = false;
		}

		/// <summary>
		/// Get the cursor used for enumeration.
		/// </summary>
		/// <remarks>
		/// A foreach loop continues from the current position. Call <see cref="Reset"/> to restart.
		/// </remarks>
		/// <returns>This iterator.</returns>
		public BodyPartIterator GetEnumerator ()
		{
			return this;
		}

		/// <summary>
		/// Release resources used by the iterator.
		/// </summary>
		/// <remarks>
		/// The iterator does not own the body parts or any disposable resources.
		/// </remarks>
		public void Dispose ()
		{
		}
	}
}
