# 交付评审组 · Delivery teams

　　团队模板包只提供定义、快照和用例。打开下表的清单即可查看。要试跑，请另行下载同版本的 Windows 编辑器，使用首页提供的工作副本。

　　独立编辑器首页的「开发集评测」提供两套可改需求的团队。选择项目，修改成员职责并保存，生成候选，展开「运行环境」填写需求与模型信息。运行后点击「核验并对比交付物」，查看基线和候选的实际成果。继续修改请从「最近打开」返回同一个项目。

| 项目 | 建议输入 | 工作顺序 |
|---|---|---|
| [全栈开发](full-stack/agent.manifest.json) | 业务规则、技术栈、权限、现有接口、边界条件 | 需求契约 → 后端与前端并行 → 集成测试 → 部署回退 → 负责人复核 |
| [Unity 全流程](unity-studio/agent.manifest.json) | 玩法目标、已有系统、平台、资源预算、兼容要求 | 玩法设计 → C# 工程 → 场景资源与交互音效并行 → 功能及性能测试 → 构建发行 → 负责人复核 |

## 换一个需求

**全栈开发**
> 为现有 Vue 3、Go、PostgreSQL 项目增加团队邀请。邀请 24 小时过期，重复接受不会创建重复成员，管理员可以撤回。给出接口、迁移、界面、并发测试和回退步骤。

**Unity 全流程**
> 为现有单机项目加入可跳过的新手引导。支持中断后继续、切换语言和手柄操作。列出状态机、核心脚本、场景挂接、资源清单、测试及发布前阻塞项。

　　用户填写的需求只替换本批输入中的 `brief`，不会改变权限、用例编号、工具和验收规则。两侧采用同一个输入。变更需求、模型绑定或套件的批次不进入相同条件的历史对比。

## 如何审核输出

　　每位工作成员只能向自己的逻辑文件写入 `featureId`、`content` 和 `verification`。例如全栈组的 `backend.json` 应包含接口实现与数据迁移建议，`qa.json` 应列出测试步骤和预期结果。实际内容以模型输出为准。负责人只复核，不能代写。模板没有权限读写用户代码库、运行生成的代码、购买资源或对外发布。

　　两种复算器分别核对原始回执、写入范围、交付物编号、提交、组长结论和预算。通过代表本次交付记录符合这些条件。请另行审阅方案是否可行、实现是否正确、测试是否充分。需要真实编译与 EditMode 结果时请运行独立的 Unity 冷却回归。

　　编辑器包内原始数据位于 `Engine/examples`，请勿原地修改。独立分享时可以复制整个团队目录。宿主工具与观察规则由发行包提供，单独的 JSON 不能授权执行外部程序。模型输入、输出和证据由用户自行保管。

## English

Open **Full stack** or **Unity production** in the editor. Save a draft, prepare a candidate, enter a brief in Runtime and run both arms against a local model. **Verify and compare outputs** rechecks each arm before showing stage artifacts. The teams generate plans, code snippets and verification instructions. Passing means the handoff checks and lead review succeeded. Review the proposed content before adapting it to any project. The separate Unity cooldown suite runs actual EditMode tests.
