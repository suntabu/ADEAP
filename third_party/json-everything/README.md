# Building the JSON Schema validator

ADEAP uses the [json-everything](https://github.com/json-everything/json-everything) source under its [MIT license](LICENSE). The editor, replay tool and independent evaluator reference local projects. JsonSchema.Net 9.4.1, JsonPointer.Net 7.0.3 and Json.More.Net 3.0.1 are built from source on .NET 10. Their assembly names remain visible in build output. No upstream prebuilt validator is redistributed. See [upstream section 4](https://raw.githubusercontent.com/json-everything/json-everything/de5ef333009b20db9a7437b9e6433dfa9bb88d44/OSMFEULA.txt).

## Update procedure

1. Match each version to its NuGet repository commit. [sources.json](sources.json) records those commits and the source ZIP checksums. Fetch the corresponding repository archives at `https://codeload.github.com/json-everything/json-everything/zip/<commit>`. If GitHub repacks an archive, review the git tree before accepting a new hash.
2. Copy the unmodified C# and resource files from `src/JsonSchema`, `src/JsonPointer` and `src/Json.More` from their respective commits. Use the Schema commit for `Meta-Schemas`. Keep the upstream license. Our project files are local build definitions. They omit packaging, other targets, tests, OpenAPI resources, array-ext.json, data-2023.json and the two property dependency sources excluded from the upstream build. Humanizer.Core stays a locked NuGet dependency.
3. Compare imported bytes against the upstream archives. Update [source-hashes.json](source-hashes.json) after review. Run `python -B tools/release_check.py` against the candidate index and `python -B verify.py --checkout`. Check diagnostics, local references, numeric equality, agreement on counterexamples and the published package list.
4. Monitor upstream security releases separately. Package audits do not scan vendored code. Do not replace project references with official binary packages without a fresh license review.
