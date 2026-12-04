// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding;
using Microsoft.VisualStudio.Threading;

using MonoDevelop.Xml.Logging;
using MonoDevelop.Xml.Parser;

namespace MonoDevelop.Xml.Editor.Completion;

/// <summary>
/// Abstract implementation of <see cref="IAsyncCompletionCommitManager"/> that codifies the pattern of handling sessions and items annotated
/// with <see cref="TSessionTriggerKind"/> and <see cref="TItemKind"/> values on the session and item `Properties`, keyed by that type.
/// </summary>
/// <typeparam name="TSessionTriggerKind">Sessions annotated with this type will be handled.</typeparam>
/// <typeparam name="TItemKind">Within sessions annotated by <see cref="TSessionTriggerKind"/>, items annotated this type will receive special handling.</typeparam>
public abstract class AbstractCompletionCommitManager<TSessionTriggerKind, TItemKind> (
		ILogger logger, JoinableTaskContext joinableTaskContext, IEditorCommandHandlerServiceFactory commandServiceFactory
	) : IAsyncCompletionCommitManager
{
	readonly ILogger logger = logger;
	readonly JoinableTaskContext joinableTaskContext = joinableTaskContext;
	readonly IEditorCommandHandlerServiceFactory commandServiceFactory = commandServiceFactory;

	public abstract IEnumerable<char> PotentialCommitCharacters { get; }

	/// <summary>
	/// For any session with a <see cref="TSessionTriggerKind"/> value, completion will be cancelled if this returns false for that value.
	/// </summary>
	protected abstract bool IsCommitCharForTriggerKind (TSessionTriggerKind trigger, IAsyncCompletionSession session, ITextSnapshot snapshot, char typedChar);

	/// <summary>
	/// Whether the typed char dismisses the session without committing an item. The char can then trigger a new session. If the char
	/// does not dismiss or commit the session, it is added to the text by which the items of the existing session are filtered.
	/// The char must be one of the <see cref="PotentialCommitCharacters"/>.
	/// </summary>
	/// <param name="item">The item that would be committed, or <c>null</c> if it is not known yet.</param>
	protected virtual bool IsDismissChar (TSessionTriggerKind trigger, IAsyncCompletionSession session, CompletionItem? item, ITextSnapshot snapshot, char typedChar) => false;

	/// <summary>
	/// When committing an item with a <see cref="TSessionTriggerKind"/> value on a session with a <see cref="TSessionTriggerKind"/> value,
	/// this will be called to commit that item.
	/// </summary>
	protected abstract CommitResult TryCommitItemKind (TItemKind itemKind, IAsyncCompletionSession session, ITextBuffer buffer, CompletionItem item, char typedChar, CancellationToken token);

	public bool ShouldCommitCompletion (IAsyncCompletionSession session, SnapshotPoint location, char typedChar, CancellationToken token)
		=> logger.InvokeAndLogExceptions (() => ShouldCommitCompletionInternal (session, location, typedChar, token));

	bool ShouldCommitCompletionInternal (IAsyncCompletionSession session, SnapshotPoint location, char typedChar, CancellationToken token)
	{
		// Only handle sessions that are annotated with TTriggerKind.
		//
		// Although we aren't told what exact item we might be committing yet, the trigger tells us enough
		// about the kind of item to allow us to specialize the commit chars.
		//
		// NOTE: Returning false will not actually prevent the item from getting committed as another commit manager might handle it.
		// We must also explicitly cancel the commit in TryCommit.
		if (session.Properties.TryGetProperty (typeof (TSessionTriggerKind), out TSessionTriggerKind trigger)) {
			return IsDismissChar (trigger, session, null, location.Snapshot, typedChar) || IsCommitCharForTriggerKind (trigger, session, location.Snapshot, typedChar);
		};

		return false;
	}

	protected static readonly CommitResult CommitSwallowChar = new (true, CommitBehavior.SuppressFurtherTypeCharCommandHandlers);

	protected static readonly CommitResult CommitCancel = new (true, CommitBehavior.CancelCommit);

	public CommitResult TryCommit (IAsyncCompletionSession session, ITextBuffer buffer, CompletionItem item, char typedChar, CancellationToken token)
		=> logger.InvokeAndLogExceptions (() => TryCommitInternal (session, buffer, item, typedChar, token));

	CommitResult TryCommitInternal (IAsyncCompletionSession session, ITextBuffer buffer, CompletionItem item, char typedChar, CancellationToken token)
	{
		// This seems to get called if some other commit manager returned true from ShouldCommitCompletion even if we returned false.
		// So, we have to check again whether this is a session that we participated in and whether it is a valid commit char.

		// If we didn't participate in this session, let it fall through to other commit managers.
		if (!session.Properties.TryGetProperty (typeof (TSessionTriggerKind), out TSessionTriggerKind trigger)) {
			return CommitResult.Unhandled;
		};

		// Claim to have committed the item without changing anything. This is what dismisses the session before the char is inserted.
		if (IsDismissChar (trigger, session, item, buffer.CurrentSnapshot, typedChar)) {
			return CommitResult.Handled;
		}

		// If we did participate in the session and we don't consider the typed char to be a commit char for this trigger, cancel the commit.
		// This prevents lower-priority generic commit manager from committing items with chars that could have matched our items.
		// '\0' is an explicit commit with no typed char (Ctrl+Space commit-if-unique, mouse click) and must go through like Enter/Tab.
		if (typedChar != '\n' && typedChar != '\t' && typedChar != '\0') {
			// per-item CommitCharacters overrides the default commit chars
			if (item.CommitCharacters.IsDefaultOrEmpty) {
				if (!IsCommitCharForTriggerKind (trigger, session, buffer.CurrentSnapshot, typedChar)) {
					return CommitCancel;
				}
			} else if (!item.CommitCharacters.Contains (typedChar)) {
				return CommitCancel;
			}
		}

		// If we didn't set an item kind, let it fall through to the default commit manager.
		// Note that this means that if we add any items and don't set an item kind, they will be handled by the
		// default manager, which may not commit on all of our commit chars.
		if (!item.Properties.TryGetProperty (typeof (TItemKind), out TItemKind itemKind)) {
			return TryCommitItemWithoutKind (session, buffer, item, typedChar, token);
		}

		return TryCommitItemKind (itemKind, session, buffer, item, typedChar, token);
	}

	/// <summary>
	/// Commit an item that has no <see cref="TItemKind"/> value. By default, it falls through to other commit managers.
	/// </summary>
	protected virtual CommitResult TryCommitItemWithoutKind (IAsyncCompletionSession session, ITextBuffer buffer, CompletionItem item, char typedChar, CancellationToken token)
		=> CommitResult.Unhandled;

	/// <summary>
	/// When the caret is in the middle of a name ("Vert|ical"), the span only reaches the caret. Extend it to the rest of the name,
	/// so that the commit replaces the whole name, but only if the text after the caret is the rest of the item, or the whole name is
	/// a prefix of the item. Otherwise unrelated text right after the caret ("Type|IMAGE_FILE_HEADER") would be deleted by the commit.
	/// </summary>
	protected static bool TryExtendSpanToWholeName (ref SnapshotSpan span, string insertText)
	{
		var snapshot = span.Snapshot;

		// this does not depend on where names end: "Read| Me.txt" is a filename with a space, "Config|uration.ToUpper()" is a property name
		if (insertText.Length > span.Length && span.Start.Position + insertText.Length <= snapshot.Length
			&& string.Equals (snapshot.GetText (span.Start, insertText.Length), insertText, StringComparison.OrdinalIgnoreCase)) {
			span = new SnapshotSpan (snapshot, span.Start, insertText.Length);
			return true;
		}

		int nameEnd = span.End;
		while (nameEnd < snapshot.Length && XmlChar.IsNameChar (snapshot[nameEnd])) {
			nameEnd++;
		}

		if (nameEnd == span.End) {
			return false;
		}

		var wholeName = snapshot.GetText (span.Start, nameEnd - span.Start);

		// when the first part of a name was replaced ("dat|.txt"), the item includes the extension that is already there
		bool isFollowedByExtension = snapshot[span.End] == '.'
			&& insertText.EndsWith (wholeName.Substring (span.Length), StringComparison.OrdinalIgnoreCase);

		if (!isFollowedByExtension && !insertText.StartsWith (wholeName, StringComparison.OrdinalIgnoreCase)) {
			return false;
		}

		span = new SnapshotSpan (snapshot, span.Start, wholeName.Length);
		return true;
	}

	/// <summary>
	/// Re-invoke completion after the commit is complete.
	/// </summary>
	protected void RetriggerCompletion (ITextView textView)
	{
		var task = Task.Run (async () => {
			await joinableTaskContext.Factory.SwitchToMainThreadAsync ();
			commandServiceFactory.GetService (textView).Execute ((v, b) => new Microsoft.VisualStudio.Text.Editor.Commanding.Commands.InvokeCompletionListCommandArgs (v, b), null);
		});
		task.LogTaskExceptionsAndForget (logger);
	}

	/// <summary>
	/// Extend the span forwards to also include the specified character, if present.
	/// </summary>
	protected static void ExtendSpanToConsume (ref SnapshotSpan span, char charToConsume)
	{
		var snapshot = span.Snapshot;
		if (snapshot.Length > span.End && snapshot[span.End] == charToConsume) {
			span = new SnapshotSpan (snapshot, span.Start, span.Length + 1);
		}
	}

	/// <summary>
	/// Replace the span with the provided text and move the caret to the specified offset within that text.
	/// </summary>
	protected static void ReplaceSpanAndMoveCaret (IAsyncCompletionSession session, ITextBuffer buffer, SnapshotSpan spanToReplace, string insertionText, int caretOffsetWithinInsertedText)
	{
		ReplaceSpan (buffer, spanToReplace, insertionText);
		session.TextView.Caret.MoveTo (new SnapshotPoint (buffer.CurrentSnapshot, spanToReplace.Start.Position + caretOffsetWithinInsertedText));
	}

	/// <summary>
	/// Replace the span with the provided text.
	/// </summary>
	/// <param name="session"></param>
	protected static void ReplaceSpan (ITextBuffer buffer, SnapshotSpan spanToReplace, string insertionText)
	{
		var bufferEdit = buffer.CreateEdit ();
		bufferEdit.Replace (spanToReplace, insertionText);
		bufferEdit.Apply ();
	}

	/// <summary>
	/// Replace the session's ApplicableToSpan with the provided text.
	/// </summary>
	protected static void ReplaceApplicableToSpan (IAsyncCompletionSession session, ITextBuffer buffer, string text)
	{
		var span = session.ApplicableToSpan.GetSpan (buffer.CurrentSnapshot);
		ReplaceSpan (buffer, span, text);
	}
}