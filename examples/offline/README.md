# Offline lab · 离线体验

　　**只下载了离线证据包？** 这是数据包。可先打开下方四条记录。图形界面需要另行下载同版本 Editor，命令行复算需要同版本源码。请保留完整的相对目录。

**Offline Evidence** contains data only. For the GUI follow the editor instructions below. For independent replay of these files, use the matching source distribution.

## Windows editor · 独立编辑器

The Windows x64 editor ZIP contains the editor, an embedded .NET runtime, editable projects and independent C# and Python verifiers. Extract the whole ZIP. Keep `Engine` and `Examples` next to `ADEAPEditor.exe`. Launch the executable, select a record, then try **Alter a copy and verify**. The original files stay intact. **Diagnostics** checks the built-in examples without launching a provider.

　　完整解压 Windows x64 包，双击 `ADEAPEditor.exe`。无需安装 SDK、Python、Unity 或模型。首次启动会在用户临时目录展开运行时组件。请保留程序旁的 `Engine` 与 `Examples` 文件夹。

1. 在「离线体验」选择 R102 的 v1 和 v2 记录。客户订购 3 件，库存只有 2 件，不能部分发货。查看发货动作和通知代码。
2. 选择「修改副本并复算」，编辑器会在临时副本中把通知单编号改成 R999，保留原摘要。选择「恢复原始记录」重新读取原件。
3. 点击「对比快照 v1 和 v2」查看组策略和成员引用的变化。点击「模拟订单组」或「Unity 冷却回归」可查看关系图、编辑源稿并保存。每次从首页打开都会新建工作副本，保存在 `%LOCALAPPDATA%\ADEAPEditor\Examples`。继续上次工作请在「编辑器」使用「最近打开」。
4. 进入「环境检测」核对演示是否完整、示例目录能否写入。下方列出源码版可选依赖，仅检查常见路径，不执行外部程序或连接模型服务。

## Expected results · 预期结果

| Record | What the evidence demonstrates | Verdict |
|---|---|---|
| [pass](evidence/pass/lock.json) | v2 · 两张单据均指向 R102，等待补货并通知客户 | `pass` |
| [fail](evidence/fail/lock.json) | v1 · 主管批准，单据关联正确，但在库存不足时仍发货 | `fail` |
| [missing](evidence/missing/lock.json) | v2 · 刻意移除库存查询回执，保留原来的封存清单 | `insufficient_evidence` |
| [conflict](evidence/conflict/lock.json) | v2 · 观察函数声称关联成功，实际单据编号不同。即使重新封存也不能计分 | `insufficient_evidence` |

All responses, timestamps and token counts are **synthetic**. The fixtures demonstrate different results, not the effect size of a configuration change. The Unity team is an editable snapshot example. No Unity process or real model is used.

　　这些记录由源码中的生成脚本（tools/make_offline_demo.py）调用通用运行器构造，模型响应、计时和用量均为模拟数据。v2 调整了返工上限和专员职责，两次交付差异来自预设回复，不能据此认定新版能力更强。编辑源稿不会重写历史。真实评测与发布使用独立版首页的开发集评测入口（见源码 docs/tutorials/development.md）。

## Independent replay · 独立复算

Choose **Check with C# + Python** on an original record in the Windows ZIP. No checkout or model required.

　　选择原始记录后点「C# 与 Python 复算」。如已修改副本，请先恢复原始记录。

From a trusted source checkout, use .NET 10 and Python 3.14 with the locked dependencies from requirements-lock.txt in that checkout. The editor uses the same C# verifier in process. It embeds the original [catalog](catalog.json) so editing the adjacent JSON cannot change the expected digests. The CLI takes the digests explicitly. For an external copy, retain the trusted original catalog separately.

```powershell
dotnet build runtime/csharp/TaskReplay
python -B tests/test_offline_examples.py
$root = "examples/offline"
$index = Get-Content "$root/catalog.json" -Raw -Encoding utf8 | ConvertFrom-Json
$row = $index.records | Where-Object id -eq 'pass'
$dir = "$root/evidence/" + $row.id
dotnet runtime/csharp/TaskReplay/bin/Debug/net10.0/TaskReplay.dll $dir $row.lock $row.seal
python -B runtime/python/runner.py score $dir $row.lock $row.seal
python -B runtime/python/task_compare.py $dir $row.lock $row.seal
```

　　将 `pass` 改成其他记录名即可单独复核。命令退出码 0 表示全部通过，1 表示业务失败，2 表示证据不足。对比命令另以 3 表示分歧。完整自检须同时验证四个预期结果。解压包的记录也可以配合上述命令复算，令 `$root` 指向独立编辑器的 `Examples` 或离线证据包的 `examples/offline`，摘要使用另存的可信清单。

　　如需重建，运行 `python -B tools/make_offline_demo.py artifacts/new-demo`，目标必须不存在。使用当前运行器生成的新证据会记录其实现摘要。与历史材料比较时须区分实现变化和业务结果。
