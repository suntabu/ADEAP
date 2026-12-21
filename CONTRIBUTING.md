# Contributing

English and Chinese reports are welcome. For security concerns use [private disclosure](SECURITY.md). For a bug, include the tool, specification revision, expected and actual result and a minimal synthetic fixture. Avoid raw provider conversations and absolute paths.

1. Use Git, .NET 10 SDK and Python 3.14 on Windows. Follow [setup](docs/getting-started/README.md). Use a branch and keep changes focused.
2. For a behavior change, add a positive and a negative case. For scoring, also cover unavailable evidence. Keep Python and C# independent. Do not give one implementation the other's verdict as an input.
3. Keep normative text, Schema, examples, revision digests and compatibility notes consistent. A changed rule needs a new revision and an explanation of how older results should be read. Preserve immutable historical fixtures.
4. Run `dotnet restore ADEAP.slnx --locked-mode` and `python -B verify.py --checkout`. Describe platform, results and skipped tests. CI has no Unity installation, live models or provider credentials. For UI changes include a sanitized screenshot and both language packs.
5. Include notices for new dependencies. Review lock changes, license terms and the [vendor procedure](third_party/json-everything/README.md). Submit only work you have permission to contribute under [Apache-2.0](LICENSE), alongside any separate third-party notices.

　　欢迎用中文提交问题和改动。请说明规范修订、最小复现、期望与实际结果。参与评测规则修改时，同时提供正例、反例和缺证用例。界面改动需同步双语资源。不要附带密钥或真实业务数据。

## Check a local candidate on Windows x64

Install the locked dependencies in the [source instructions](docs/getting-started/README.md#source) before running the editor integration tests. From a reviewed clean checkout, run:

```powershell
dotnet restore ADEAP.slnx --locked-mode "-warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904"
.\.venv\Scripts\python -B verify.py --checkout
.\.venv\Scripts\python -B tools/package_release.py
```

Packaging requires a clean commit, exports its source without history, builds the self-contained app from that export, then checks a fresh extraction with external Python and .NET removed from PATH. Inspect `artifacts/<version>/SHA256SUMS` and the four matching ZIPs. Follow the [release checklist](docs/reference/publication.md). The editor works on its own. The additional evidence and templates are data only. The manual workflow uploads temporary build artifacts only. No GitHub release or tag is created. Before any public release, review the account and rights, run the workflows on the intended commit, and confirm first launch on a clean Windows machine. The preview is unsigned.
