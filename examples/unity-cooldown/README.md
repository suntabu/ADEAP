# Unity 冷却示例

　　[项目模板](project/)提供运行所需的 Unity 资源、程序集和公开 EditMode 测试。运行器在隔离副本中用[初始候选](candidate.cs)替换 `Assets/Scripts/InteractionCooldown.cs`。初始候选是带缺陷的输入，必须按原字节保留，避免改变配置里的摘要。不要在原模板目录中直接运行编辑器。

　　[写入限制](guard.py)仅允许此示例规定的 C# 子集。[测试启动脚本](check.ps1)接收 Unity 可执行文件及工作目录并生成进程记录和 NUnit XML。提交后的[附加测试](../../runtime/python/holdout.cs)只给独立验收使用。示例为演示而公开，不能把它当成对外保密的留出题。

　　参阅[运行器说明](../../runtime/python/README.md)。同一任务窗口中还有只读行程委托，输入、评分和预算均由对应的 JSON 指定。
