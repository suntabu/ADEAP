# ADEAP 0.1.0-preview.10 · 下载与校验 / Downloads

　　**第一次使用只需 Windows x64 编辑器。** 这是开发者预览版，适用 ADEAP 0.7 修订 `2026-12-20.1`。发布后从项目的 **Releases → v0.1.0-preview.10 → Assets** 选择文件。本地构建的同一套材料在 `artifacts/0.1.0-preview.10/`。若仓库还没有此版，请按仓库 README 的源码说明构建。

| 选择 / Asset | 适用场景 / Use |
|---|---|
| `ADEAP-Editor-win-x64-0.1.0-preview.10.zip` | **推荐 / Start here.** 独立编辑器、运行环境、示例和中英文帮助。Includes runtimes and examples. |
| `ADEAP-source-0.1.0-preview.10.zip` | 源码、协议、测试和集成说明，不含 Git 历史。Source and tests for .NET 10 SDK and Python 3.14. |
| `ADEAP-Offline-Evidence-0.1.0-preview.10.zip` | 可选数据。四份订单模拟记录，可配合同版源码复算。Synthetic evidence only. |
| `ADEAP-Team-Templates-0.1.0-preview.10.zip` | 可选数据。全栈与 Unity 团队定义、快照和用例。Team templates only. |

## 首次体验 / First run

　　将编辑器完整解压到空目录，双击 `ADEAPEditor.exe`，保留旁边的 `Engine` 和 `Examples`。点「创建我的第一个 Agent」→「需求分流」→「创建并打开」。打开「开发集评测」，保留离线模拟，点击「评测当前源稿」。首次预期两侧均为 8/10。按 `START-HERE.txt` 修改选项后再测，预期 8/10 对 10/10。

Extract the entire **Editor** ZIP to an empty folder. Open `ADEAPEditor.exe` and follow `START-HERE.txt`. Choose **Create my first agent → Request triage → Create and open**. In **Development evaluation**, keep offline mode enabled and click **Evaluate draft**. Expect 8/10 on both sides. Edit two keywords as shown in the guide and rerun for 8/10 vs 10/10. Neither data ZIP is needed.

　　离线练习仅验证关键词规则。真实评测需自行提供可信的本地模型服务。团队模板交付的是方案和片段。Unity 冷却回归另需 Unity 和 PowerShell 7。不要公开含有请求、源代码或本机路径的原始运行记录。

The offline exercise measures keyword rules. Live runs require a trusted local model service. Team templates produce plans and snippets. Only the separate cooldown regression requires Unity and PowerShell 7. Keep raw runs private.

## 校验 / Verify before use

　　此预览版未签名。下载前核对发布者与版本。将 `SHA256SUMS` 和选定的 ZIP 存在同一目录，使用 PowerShell 核对。全部下载时可另用源码中的 `tools/verify_release.py` 检查整套材料。

This preview is unsigned. Verify the publisher and release first. Save `SHA256SUMS` beside your chosen ZIP and compare the digest in PowerShell. Replace the file name below to check another download.

```powershell
$file = 'ADEAP-Editor-win-x64-0.1.0-preview.10.zip'
$rows = @(Get-Content -LiteralPath SHA256SUMS | Where-Object { $_.EndsWith("  $file") })
if ($rows.Count -ne 1 -or $rows[0] -ne "$((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash)  $file") {
    throw 'Release checksum mismatch'
}
```

　　`release.json` 给出源码提交、预期标签、工具版本和协议修订。校验和可以发现文件变化，不能单独证明发布者身份。不要绕过系统安全提示运行来历不明的包。

Compare the commit in `release.json` with the intended tag in a trusted repository. A checksum alone does not authenticate a publisher. Do not bypass operating system security warnings.
