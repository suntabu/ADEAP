# Contributing

English and Chinese reports are welcome. For security concerns use [private disclosure](SECURITY.md). For a bug, include the tool, specification revision, expected and actual result and a minimal synthetic fixture. Avoid raw provider conversations and absolute paths.

1. Use Git, .NET 10 SDK and Python 3.14 on Windows. Follow [setup](docs/getting-started/README.md). Use a branch and keep changes focused.
2. For a behavior change, add a positive and a negative case. For scoring, also cover unavailable evidence. Keep Python and C# independent. Do not give one implementation the other's verdict as an input.
3. Keep normative text, Schema, examples, revision digests and compatibility notes consistent. A changed rule needs a new revision and an explanation of how older results should be read. Preserve immutable historical fixtures.
4. Run `dotnet restore ADEAP.slnx --locked-mode` and `python -B verify.py --checkout`. Describe platform, results and skipped tests. CI has no Unity installation, live models or provider credentials. For UI changes include a sanitized screenshot and both language packs.
5. Include notices for new dependencies. Review lock changes, license terms and the [vendor procedure](third_party/json-everything/README.md). Submit only work you have permission to contribute under [Apache-2.0](LICENSE), alongside any separate third-party notices.

　　欢迎用中文提交问题和改动。请说明规范修订、最小复现、期望与实际结果。参与评测规则修改时，同时提供正例、反例和缺证用例。界面改动需同步双语资源。不要附带密钥或真实业务数据。
