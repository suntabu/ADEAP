# 发布核查 / Release checklist

　　[下载说明](../distribution.md)面向使用者。以下步骤供维护者准备本地候选。所有打包和校验命令都在本地执行，不会创建远程仓库、发布 Release 或推送标签。首次安装、依赖审计和构建可能需要获取公开依赖。

## 1. 确认公开范围 / Review the exact revision

- Inspect `git status --short`, `git diff --cached`, commit messages, tags, names and emails. Check screenshots, examples, embedded files and distribution rights. Use an approved public Git identity. `--history` checks both author and committer email domains across local refs. It cannot confirm ownership or remove private information.
- Review [LICENSE](../../LICENSE), [third-party terms](../../THIRD-PARTY-NOTICES.md), vendored sources and all new assets. Confirm the release does not include machine-specific credentials, original business logs, local models or private drafts. Keep `runs/`, development settings and build outputs outside the commit.
- Submit a reviewed local commit before packaging. In a short path, check out the intended commit in a new worktree or a local clone with no shared build directories. A downloaded source ZIP can build and test the tools. Releasing from it requires a reviewed Git checkout.

## 2. 从干净检出构建 / Build from a clean checkout

　　在 Git 仓库根目录使用 Windows x64、PowerShell 7、.NET 10 SDK 和 Python 3.14。确认实际使用的是预期提交。下列命令分步执行，任一步返回非零都应停止。依赖审计使用单独的环境。

```powershell
$commit = git rev-parse HEAD
$version = (Get-Content runtime/python/VERSION -Raw).Trim()
$dist = "artifacts/$version"
git status --short
python -B tools/release_check.py --history
gitleaks git --redact --no-banner --log-opts="--all" .
python -m venv .venv
$py = ".\.venv\Scripts\python.exe"
& $py -m pip install -r requirements-lock.txt
& $py -m pip check
dotnet restore ADEAP.slnx --locked-mode "-warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904"
& $py -B verify.py --checkout
& $py -B tools/package_release.py
& $py -B tools/verify_release.py $dist --commit $commit
```

　　另在隔离的审计环境运行 `python -m pip_audit --no-deps --disable-pip -r requirements-lock.txt`。发布工作流的[具体版本与检查步骤](../../.github/workflows/release.yml)可供复核。用 `gitleaks dir --redact --no-banner` 扫描每个 ZIP 的独立解压副本。双击启动测试应另在干净的 Windows 标准用户环境进行。

## 3. 核对发布目录 / Verify the handoff

　　只分发 `artifacts/<version>/` 下的四个 ZIP、`README.md`、`release.json` 和 `SHA256SUMS`。根目录中的单项构建文件可能来自其他构建。源码归档不带 Git 元数据。`release.json` 记录提交、预期标签和协议修订。生成时尚未创建标签。重复构建时压缩时间等元数据可能变化，始终以实际准备分发的那次构建为准。

- The editor ZIP must run without system Python or .NET on PATH. Its package test checks missing evidence and an unexpected module. Manually check the five-minute exercise and confirm the recorded scores.
- The two optional data archives must each explain their contents, dependencies and entry point at the root. Verify payload equality with the source archive and local Markdown links inside each ZIP.
- Compare `git rev-parse HEAD` and the selected release tag with the commit in `release.json`. Create a local tag only after reviewing the output. Never move an existing release tag silently. A digest measures integrity, not authorship. The Windows preview is unsigned.

## 4. 首次公开时 / Only when publication is authorized

　　先核对仓库所有者和发布权限，安排可达的私密安全报告渠道，按[安全说明](../../SECURITY.md)验证入口。检查计划公开的分支和标签。远程 CI 应针对同一提交通过。`release.yml` 只制作临时制品，不创建正式 Release。发布时使用对应的 Git 标签并标为预览版，附上完整发行目录中的七个文件。最后从公开页面按中英文 README 实际下载并验证校验和。公开前不得将这些外部步骤标记为通过。

Confirm repository ownership, private disclosure, CI and the specific tag separately. The manual workflow has read-only repository permissions and stages a temporary artifact. After approval, attach the reviewed files to a pre-release and check the public download path from a fresh browser session.
