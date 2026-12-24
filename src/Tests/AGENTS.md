# AGENTS Instructions — Tests 目录

本目录是 AppBox 解决方案的 NUnit 测试工程（Tests.csproj）。代码改动后可运行本目录相关测试做验收。

## 红线：真机集成测试不作为验收标准

`AI/AILiveIntegrationTest.cs`（`[Category("LLM")]`、`[NonParallelizable]`）是 L1 真 LLM 集成测试：

- 依赖：真实 LLM 端点（APPBOX_AI_URL/APPBOX_AI_MODEL 环境变量，可选 KEY）与本机 PostgreSQL（127.0.0.1:5432），以及设计树底座（MockDesignContext）。
- 行为：真实调用模型跑完整设计编排链路（建卡/规划/专家执行/失败重试/中断恢复），耗时长、有费用、输出有随机性。

**规约：除非用户明确要求手工运行该真机集成测试，否则不要执行该测试作为验收标准。** 即使本机恰好满足双闸门（环境变量已配置 + PG 可达）也不要主动触发——测试内置闸门会自动 `Assert.Ignore` 跳过，但“自动跳过”不等于代理可以运行它。

- 用户明确要求手工运行时（如发版前/夜间执行）：`dotnet test Tests --filter "TestCategory=LLM"`；凭据仅经环境变量传入，严禁写入代码或入库。
- 用例失败会保留 temp 现场目录（AppBoxAILive-*），排障时利用该现场，勿擅自反复重跑整套。
- 代理做验收而运行本目录测试时，应排除 LLM 类别，如 `dotnet test Tests --filter "TestCategory!=LLM"`，或只运行与改动相关的测试文件。
