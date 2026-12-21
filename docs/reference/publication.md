# Local source release · 公开前检查

Use a dedicated checkout and review the exact index. For an existing local history, run `python -B tools/release_check.py --history` before even considering a push. This privacy check refuses non-GitHub-noreply author or committer addresses. A successful result still requires a review of public names, account choice, commit messages, tags and rights in contributed material.

## Prepare a source archive without publishing Git metadata

```powershell
dotnet restore ADEAP.slnx --locked-mode "-warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904"
python -B verify.py --checkout
python -m pip_audit --no-deps --disable-pip -r requirements-lock.txt
gitleaks git --redact --no-banner --log-opts="--all" .
python -B tools/release_check.py --source
```

Use an isolated environment for pip-audit. Stop if a command fails. Inspect `artifacts/ADEAP-source.zip` and compare its SHA-256 to `artifacts/SHA256SUMS`. Extract to a new empty directory, scan it with `gitleaks dir --redact` and verify a clean build. The archive contains the Git index, so review every staged file first. It excludes untracked files and has no Git commit or identity metadata. The release workflow builds an artifact only when manually dispatched and has no release publication permission.

　　原仓库的作者和提交者邮箱可能随历史公开。要保留原私有历史，可从上述无历史包另建公开仓库。在第一次公开提交前，选择公开身份并将新仓库的 `user.email` 设置为 [GitHub 设置中提供的 noreply 地址](https://docs.github.com/en/account-and-profile/how-tos/email-preferences/setting-your-commit-email-address)。确认显示名称和组织归属。不要直接推送含私人信息的旧分支或标签。对公开的每份源码、样例和素材，维护者还应确认有权分发。

　　发布前启用私密安全报告，检查依赖和许可证清单。对外只发布核准的材料，运行证据仅分享复核过的汇总。若额外分发桌面二进制，请重新核对目标平台的原生库、字体及运行时许可。本流程只制作源码包。
