# Unity 与行程窗口的离线回归

　　从仓库根目录运行以下命令。两个复算器独立核对 11 个控制，包括行程错误、超额、证据缺失和 Unity 失败。

```powershell
dotnet build evaluation/window/CSharp
python -B evaluation/window/regress.py
```

　　[seed](seed/) 是从历史窗口提取的合成回归材料。保留用例所需的任务消息、示例源码与进程事实，以本地样例编号替换服务商请求 ID，去掉机器绑定及 XML 环境信息，以标明删减的文本替代编辑器日志，并重算关联摘要。回归程序在临时副本中套用当前修订并构造反例，不调用模型或 Unity。该数据仅用于检查复算逻辑，不是可签发正式验收的原始证据。

　　旧原始计划的 SHA-256 为 `4c115e8c1940f30fdfe91a7cbb8c08e85b1e113d1e52ae07eba22c1a38b98d6b`。历史[复算器](../../tests/fixtures/archive/adeap-live-window-2026-11-27.3/)只用于相应修订的原始窗口。
