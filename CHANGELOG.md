# Changelog

## 0.1.0-preview.10 · Windows developer preview

- Build a complete local release from a clean Git commit. Bind the commit, intended tag and specification revision in release.json.
- Start with the standalone editor. Offline Evidence and Team Templates are optional data-only downloads with their own instructions.
- Check relative links in each ZIP, compare example files against the source archive and verify the release inventory. Include the Python dependency lock referenced by the editor notices.

## 0.1.0-preview.9

- Flatten the accessibility hierarchy around the editor and decision table to reduce automation delays when writing fields.
- Keep the selected module visible after resizing. Expose module names to assistive technology.
- Explain raw evidence coverage, scorer agreement and answer accuracy in the results view and offline guide.

## 0.1.0-preview.8

- Evaluate a saved draft in one step. Separate history, candidate replays and default management. Reuse a specific result as a baseline without changing the default.
- Edit decision choices in a reorderable table or as JSON. Reduce redundant UI updates during typing.

## 0.1.0-preview.7

- Fix a desktop crash when the case picker clears its selection while switching the failure filter. Synchronize the two text viewports directly. Await the UI tests for both single and paired deliveries.

## 0.1.0-preview.6 · superseded

- Distinguish model parameters from Agent type parameters in the outline.
- Navigate verified deliveries by case and filter to failures from either side.
- Run only the candidate when decision choice IDs differ, with a separate first score and no template baseline cost.

## 0.1.0-preview.5

- Guard evaluation against changed or missing drafts. Replaying a saved snapshot requires an explicit choice when drafts differ.
- Keep selected scores visible and validate case counts and rows during JSON editing.
- Summarize delivery changes by case and synchronize scrolling across both comparison panes.

## 0.1.0-preview.4

- Added a first-project shortcut, standalone guide and bilingual help for offline evaluation.
- Added table and JSON case editing, including choice selection from the saved draft.
- Show project names, optional candidate names and notes, the locked pair and offline simulation counts.

## 0.1.0-preview.3

- Added creation of decision projects, editable test cases, order teams and four draft templates. Offline rules use only the request. Both scorers replay the real recorded outputs.
- Bound the official decision and research output references locally. Invalid calendar dates fail validation. Added C# and Python regression tests.
- Aligned editor and runtime versions. A manual build prepares four verified ZIPs and SHA-256 checksums without publishing.

## Earlier preview work

- Bundled a pinned Python runtime, development runner and dual verification in the Windows editor. Live model binding, local publication, default switching, rollback and output comparison work without a checkout.
- Added full-stack and Unity production team examples with editable briefs and scoped JSON deliverables.

- Added a standalone Windows x64 editor package with editable examples, local diagnostics and four public synthetic order records. The desktop app replays these records in C# without a provider or Python.
- Added a portable task runner, order fulfillment and Unity development suites. C# and Python independently check order artifacts and Unity EditMode results.

- Publish Unity group candidates locally, switch the default and restore the previous snapshot with a recorded change. Use `freeze.py --manifest` to plan against the selected default.

- Generate portable Unity team candidates from saved member and group drafts, compare expanded behavior, evaluate locally and recheck historical batches inside the editor.

- Protocol 0.7 revision 2026-12-20.1, JSON Schema and local examples. Earlier fixture sets remain in the archive.
- Desktop editor for JSON, structured fields, file relationships, workflows and snapshot comparison.
- Reference Python runner for a bounded Unity and itinerary development comparison. Independent Python and C# evidence checks.
- Default replay uses local verifier code. Historical program execution now requires `--trust-frozen-code`. Remove the old `--current` flag from scripts. Added read-only counts and summary export.
- Added Apache-2.0 licensing for project work, MIT source builds for the .NET Schema stack, dependency locks, release checks and Windows automation.

No public release has been made. See the [support matrix](docs/reference/support.md) for component versions and limitations.
