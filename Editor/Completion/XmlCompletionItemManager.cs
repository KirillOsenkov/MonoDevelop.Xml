// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

// originally imported from https://raw.githubusercontent.com/microsoft/vs-editor-api/master/src/Editor/Language/Impl/Language/AsyncCompletion/DefaultCompletionItemManager.cs
// at commit cc54ccf435221210660b51f0f9ca49c0c99407fa

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.PatternMatching;
using Microsoft.VisualStudio.Utilities;

using MonoDevelop.Xml.Editor.Logging;
using MonoDevelop.Xml.Logging;

namespace MonoDevelop.Xml.Editor.Completion
{
	[Export (typeof (IAsyncCompletionItemManagerProvider))]
	[Name (XmlCompletionItemManager.ProviderName)]
	[ContentType (XmlContentTypeNames.XmlCore)]
	[TextViewRole (PredefinedTextViewRoles.Editable)]
	[Order(Before = PredefinedCompletionNames.DefaultCompletionItemManager)]
	internal sealed class XmlCompletionItemManagerProvider : IAsyncCompletionItemManagerProvider
	{
		readonly IPatternMatcherFactory patternMatcherFactory;
		readonly IEditorLoggerFactory loggerFactory;

		[ImportingConstructor]
		public XmlCompletionItemManagerProvider (IPatternMatcherFactory patternMatcherFactory, IEditorLoggerFactory loggerFactory)
		{
			this.patternMatcherFactory = patternMatcherFactory;
			this.loggerFactory = loggerFactory;
		}

		public IAsyncCompletionItemManager GetOrCreate (ITextView textView)
		{
			return textView.Properties.GetOrCreateSingletonProperty (() =>
				new XmlCompletionItemManager (patternMatcherFactory, loggerFactory.CreateLogger<XmlCompletionItemManager> (textView))
			);
		}
	}

	public class XmlCompletionItemManager : IAsyncCompletionItemManager
	{
		/// <summary>
		/// Allows derived classes to insert their <see cref="IAsyncCompletionItemManagerProvider"/> before this manager's provider.
		/// </summary>
		public const string ProviderName = nameof (XmlCompletionItemManager);

		const string ClosingTagPrefix = "</";

		protected IPatternMatcherFactory PatternMatcherFactory;
		protected ILogger Logger { get; }

		public XmlCompletionItemManager (IPatternMatcherFactory patternMatcherFactory, ILogger logger)
		{
			PatternMatcherFactory = patternMatcherFactory;
			Logger = logger;
		}

		Task<FilteredCompletionModel> IAsyncCompletionItemManager.UpdateCompletionListAsync (IAsyncCompletionSession session, AsyncCompletionSessionDataSnapshot data, CancellationToken token)
			=> UpdateCompletionListAsync (session, data, token).WithTaskExceptionLogger (Logger);

		protected virtual Task<FilteredCompletionModel> UpdateCompletionListAsync (IAsyncCompletionSession session, AsyncCompletionSessionDataSnapshot data, CancellationToken token)
			=> Task.Run (() => UpdateCompletionList (session, data, token), token);

		protected virtual FilteredCompletionModel UpdateCompletionList (IAsyncCompletionSession session, AsyncCompletionSessionDataSnapshot data, CancellationToken token)
		{
			// Filter by text
			var filterText = session.ApplicableToSpan.GetText (data.Snapshot);

			// Tag / declaration / entity sessions have their trigger punctuation ("<", "<!", "&") inside the span.
			// Once a deletion removes it the session is stale: the caret sits at the start of an empty span, which the
			// editor treats as "keep open, soft-selected", so the next "<" would update this session instead of
			// starting a fresh one (and other exclusive sources, e.g. the XAML language service, never get asked).
			if (filterText.Length == 0
				&& data.Trigger.Reason is CompletionTriggerReason.Backspace or CompletionTriggerReason.Deletion
				&& session.Properties.TryGetProperty (typeof (XmlCompletionTrigger), out XmlCompletionTrigger triggerKind)
				&& triggerKind is XmlCompletionTrigger.Tag or XmlCompletionTrigger.DeclarationOrCDataOrComment or XmlCompletionTrigger.Entity) {
				return null;
			}

			if (string.IsNullOrWhiteSpace (filterText)) {
				// There is no text filtering. Just apply user filters, sort alphabetically and return.
				IEnumerable<CompletionItem> listFiltered = data.InitialSortedItemList;
				var selectedFilters = data.SelectedFilters.Select(f => f.WithAvailability(isAvailable: true)).ToImmutableArray();

				if (data.SelectedFilters.Any (n => n.IsSelected)) {
					listFiltered = listFiltered.Where (n => ShouldBeInCompletionList (n, selectedFilters));
				}
				var listSorted = listFiltered.OrderBy (n => n.SortText);
				var listHighlighted = listSorted.Select (n => new CompletionItemWithHighlight (n)).ToImmutableArray ();
				return new FilteredCompletionModel (listHighlighted, 0, selectedFilters);
			}

			token.ThrowIfCancellationRequested ();

			// Once the user has typed "</" they are writing a closing tag, so only closing tag items apply.
			// Without this, the pattern matcher scores an element named "p" as an exact match for "</p"
			// and it wins over the "</publisher" closing tag item.
			IEnumerable<CompletionItem> candidates = data.InitialSortedItemList;
			bool isClosingTag = filterText.StartsWith (ClosingTagPrefix, StringComparison.Ordinal);
			if (isClosingTag) {
				candidates = candidates.Where (item => item.FilterText.StartsWith (ClosingTagPrefix, StringComparison.Ordinal));
			}

			// Pattern matcher not only filters, but also provides a way to order the results by their match quality.
			// The relevant CompletionItem is match.Item1, its PatternMatch is match.Item2
			// '.' is an ordinary XML name character but a container separator for the pattern matcher, see NormalizeNameChars.
			var patternMatcher = PatternMatcherFactory.CreatePatternMatcher (
				NormalizeNameChars (filterText),
				new PatternMatcherCreationOptions (System.Globalization.CultureInfo.CurrentCulture, PatternMatcherCreationFlags.IncludeMatchedSpans));

			var matches = candidates
				// Perform pattern matching
				.Select (completionItem => (completionItem, patternMatcher.TryMatch (NormalizeNameChars (completionItem.FilterText))))
				// Pick only items that were matched, unless length of filter text is 1
				.Where (n => (filterText.Length == 1 || patternMatcher.HasInvalidPattern || n.Item2.HasValue))
				.ToList ();

			// In a closing tag nothing but the open elements is valid, so when the typed name ("</bla") matches none of
			// them, keep offering all of them (soft-selected) rather than an empty list.
			bool softSelection = false;
			if (isClosingTag && matches.Count == 0) {
				matches = candidates.Select (completionItem => (completionItem, (PatternMatch?)null)).ToList ();
				softSelection = matches.Count > 0;
			}

			// See which filters might be enabled based on the typed code
			var textFilteredFilters = matches.SelectMany (n => n.completionItem.Filters).Distinct ();

			token.ThrowIfCancellationRequested ();

			// When no items are available for a given filter, it becomes unavailable. Expanders always appear available.
			var updatedFilters = ImmutableArray.CreateRange (data.SelectedFilters.Select (n => n.WithAvailability (
				  n.Filter is CompletionExpander ? true : textFilteredFilters.Contains (n.Filter))));

			// Filter by user-selected filters. The value on availableFiltersWithSelectionState conveys whether the filter is selected.
			IEnumerable<(CompletionItem completionItem, PatternMatch? patternMatch)> filterFilteredList = matches;
			if (data.SelectedFilters.Any (n => (n.Filter is CompletionExpander))) {
				filterFilteredList = matches.Where (n => ShouldBeInExpandedCompletionList (n.completionItem, data.SelectedFilters));
			}
			if (data.SelectedFilters.Any (n => !(n.Filter is CompletionExpander) && n.IsSelected)) {
				filterFilteredList = filterFilteredList.Where (n => ShouldBeInCompletionList (n.completionItem, data.SelectedFilters));
			}


			(CompletionItem completionItem, PatternMatch? patternMatch) bestMatch;
			if (patternMatcher.HasInvalidPattern) {
				// In a rare edge case where the pattern is invalid (e.g. it is just punctuation), see if any items contain what user typed.
				bestMatch = filterFilteredList.FirstOrDefault (n => n.completionItem.FilterText.IndexOf (filterText, 0, StringComparison.OrdinalIgnoreCase) > -1);
			} else {
				// 99.% cases fall here
				// the pattern matcher only compares words, so "data (" would match "data.txt" as well as "data (1).txt"
				bestMatch = filterFilteredList
					.OrderByDescending (n => n.Item2.HasValue)
					.ThenByDescending (n => n.completionItem.FilterText.StartsWith (filterText, StringComparison.OrdinalIgnoreCase))
					.ThenBy (n => n.Item2)
					.ThenBy (n => GetSelectionOrder (n.completionItem))
					.FirstOrDefault ();
			}

			// Only an exact or prefix match earns hard selection. A substring/fuzzy best match ("a" in "<![CDATA[",
			// or the first item when a single typed char matches nothing) stays soft-selected so a commit char
			// like > types normally instead of committing something the user never meant (Tab still commits).
			if (!softSelection && bestMatch.completionItem != null && !IsHardSelectionMatch (bestMatch.patternMatch)) {
				softSelection = true;
			}

			// Ctrl+Space (commit-if-unique) commits when exactly one item is a hard match, even if fuzzy
			// matches are still listed — same as C#: "<a" with element "ab" and "<![CDATA[" listed commits ab.
			// A single exact match is unique too, even next to longer prefix matches ("a" beside "ab").
			CompletionItem uniqueItem = null;
			if (!softSelection) {
				var hardMatches = filterFilteredList.Where (n => IsHardSelectionMatch (n.patternMatch)).ToList ();
				var exactMatches = hardMatches.Where (n => n.patternMatch.Value.Kind == PatternMatchKind.Exact).ToList ();
				if (exactMatches.Count == 1) {
					uniqueItem = exactMatches[0].completionItem;
				} else if (hardMatches.Count == 1) {
					uniqueItem = hardMatches[0].completionItem;
				}
			}

			token.ThrowIfCancellationRequested ();

			var listWithHighlights = filterFilteredList.Select (n => {
				ImmutableArray<Span> safeMatchedSpans = ImmutableArray<Span>.Empty;
				if (n.completionItem.DisplayText.Equals (n.completionItem.FilterText, StringComparison.Ordinal)) {
					if (n.Item2.HasValue) {
						safeMatchedSpans = n.Item2.Value.MatchedSpans;
					}
				} else {
					// Matches were made against FilterText. We are displaying DisplayText. To avoid issues, re-apply matches for these items
					var newMatchedSpans = patternMatcher.TryMatch (NormalizeNameChars (n.completionItem.DisplayText));
					if (newMatchedSpans.HasValue) {
						safeMatchedSpans = newMatchedSpans.Value.MatchedSpans;
					}
				}

				if (safeMatchedSpans.IsDefaultOrEmpty) {
					return new CompletionItemWithHighlight (n.completionItem);
				} else {
					return new CompletionItemWithHighlight (n.completionItem, safeMatchedSpans);
				}
			}).ToImmutableArray ();

			token.ThrowIfCancellationRequested ();

			int selectedItemIndex = 0;
			var selectionHint = UpdateSelectionHint.NoChange;
			if (data.DisplaySuggestionItem) {
				selectedItemIndex = -1;
			} else {
				for (int i = 0; i < listWithHighlights.Length; i++) {
					if (listWithHighlights[i].CompletionItem == bestMatch.completionItem) {
						selectedItemIndex = i;
						selectionHint = softSelection ? UpdateSelectionHint.SoftSelected : UpdateSelectionHint.Selected;
						break;
					}
				}
			}

			return new FilteredCompletionModel (listWithHighlights, selectedItemIndex, updatedFilters, selectionHint, centerSelection: true, uniqueItem: uniqueItem);
		}

		/// <summary>
		/// Of the items that match the typed text equally well, the one with the lowest value is selected
		/// </summary>
		protected virtual int GetSelectionOrder (CompletionItem item) => 0;

		// The pattern matcher splits "A.B" into container "A" and name "B" and matches candidates against "B" only,
		// so "Menu." matches every "Menu*" item. In XML a dot is just part of the name ("Menu.Items"), so it is
		// replaced on both sides by U+01C0, a letter that is neither upper nor lower case: it neither breaks
		// words nor starts a camel hump ("Menu.Items" typed as "MI" still matches), and being the same length
		// the matched spans stay valid for the original text. ':' and '-' are left alone: treating them as word
		// breaks is what we want there ("<xs:" keeps offering all xs:* items).
		const char DotPlaceholder = 'ǀ';

		static string NormalizeNameChars (string text) => text.IndexOf ('.') < 0 ? text : text.Replace ('.', DotPlaceholder);

		static bool IsHardSelectionMatch (PatternMatch? patternMatch)
		{
			if (!patternMatch.HasValue) {
				return false;
			}

			switch (patternMatch.Value.Kind) {
			case PatternMatchKind.Exact:
			case PatternMatchKind.Prefix:
			case PatternMatchKind.CamelCaseExact:
			case PatternMatchKind.CamelCasePrefix:
			case PatternMatchKind.CamelCaseNonContiguousPrefix:
				return true;
			default:
				return false;
			}
		}

		Task<ImmutableArray<CompletionItem>> IAsyncCompletionItemManager.SortCompletionListAsync (IAsyncCompletionSession session, AsyncCompletionSessionInitialDataSnapshot data, CancellationToken token)
			=> SortCompletionListAsync (session, data, token).WithTaskExceptionLogger (Logger);

		/// <summary>
		/// Asynchronously sorts the completion list. The default implementation starts a task to run <see cref="SortCompletionList"/> on a background thread.
		/// </summary>
		/// <remarks>Exceptions from this method are caught and logged to <see cref="Logger"/></remarks>
		protected virtual Task<ImmutableArray<CompletionItem>> SortCompletionListAsync (IAsyncCompletionSession session, AsyncCompletionSessionInitialDataSnapshot data, CancellationToken token)
			=> Task.Run (() => SortCompletionList (session, data, token), token);

		/// <summary>
		/// Synchronously sorts the completion list. This is called by the default implementation of <see cref="SortCompletionListAsync"/> and otherwise ignored.
		/// </summary>
		/// <remarks>Exceptions from this method are caught and logged to <see cref="Logger"/></remarks>
		protected virtual ImmutableArray<CompletionItem> SortCompletionList (IAsyncCompletionSession session, AsyncCompletionSessionInitialDataSnapshot data, CancellationToken token)
		{
			var sortComparer = new CompletionItemComparer (token);
			return data.InitialItemList.OrderBy (item => item, sortComparer).ToImmutableArray ();
		}

		class CompletionItemComparer (CancellationToken token) : IComparer<CompletionItem>
		{
			public int Compare (CompletionItem x, CompletionItem y)
			{
				int cancelCount = 0;
				if (++cancelCount == 1000) {
					token.ThrowIfCancellationRequested ();
					cancelCount = 0;
				}

				return string.Compare (x.SortText, y.SortText, StringComparison.Ordinal);
			}
		}

		#region Filtering

		static bool ShouldBeInCompletionList (CompletionItem item, ImmutableArray<CompletionFilterWithState> filtersWithState)
		{
			// Filter out items which don't have a filter which matches selected Filter Button
			foreach (var filterWithState in filtersWithState.Where (n => !(n.Filter is CompletionExpander) && n.IsSelected)) {
				if (item.Filters.Any (n => n == filterWithState.Filter)) {
					return true;
				}
			}
			return false;
		}

		static bool ShouldBeInExpandedCompletionList (CompletionItem item, ImmutableArray<CompletionFilterWithState> filtersWithState)
		{
			// Remove items which have a filter which matches deselected Expander Button
			foreach (var filterWithState in filtersWithState.Where (n => n.Filter is CompletionExpander && !(n.IsSelected))) {
				if (item.Filters.Any (n => n is CompletionExpander && n == filterWithState.Filter)) {
					return false;
				}
			}
			return true;
		}

		#endregion
	}
}