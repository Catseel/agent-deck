# 给 AP 添加项目插件

所有项目快捷方式可以指向同一个 AgentProducer.exe。AP 负责环境检测、模型设置、Agent 管理、工作树、接力开发、审核和任务记录。项目技能包定义团队和分工。项目插件提供业务页面、模板和步骤，两者分别启停。兼容的 AP 底层更新只要替换一次主程序，重开各项目窗口即可生效。

## 第一次使用

1. 从绑定项目的桌面快捷方式打开 AP。通用窗口不会加载项目插件。需要特定分工时先在「配置与迁移 → 项目技能包」启用团队。
2. 在「配置与迁移 → 项目插件」导入 [验收清单](../examples/review-notes.applugin.json)。核对来源、名称、ID、权限后确认。插件会出现在左侧，可以添加和勾选检查项。
3. 打开「管理插件」可停用和重新启用。停用保留资料。重新导入同 ID 包时，新版获得原有资料、附件及该插件的任务记录。变更数据结构时请在插件内实现版本迁移，并先备份项目资料。
4. 更新业务流程只需重新导入对应项目的包。AP 不会自动扫描、执行或更新仓库里的插件。维护者可将 HTML、CSS、脚本和业务目录拆开维护，由项目自身的构建脚本生成单文件包，业务仓库无需复制 AP。

![桌面版载入验收清单](screenshots/agent-console/desktop-plugin.png)

## 插件包格式

UTF-8 JSON 最大 1 MiB，每个项目最多安装 32 个。只接受下列字段。标识符由 2 至 48 个小写字母、数字和短横线组成，以字母开头。版本号指 AP 接口版本。下例只申请本地存储权限。

```json
{
  "kind": "agent-producer.plugin",
  "version": 1,
  "id": "project-notes",
  "name": "项目便笺",
  "description": "保存一条便笺",
  "capabilities": ["storage"],
  "html": "<textarea id='note'></textarea><button type='button'>保存</button><p></p>",
  "css": "textarea{display:block;width:90%;height:160px}",
  "script": "(async()=>{const box=document.querySelector('#note'),p=document.querySelector('p');box.value=(await AP.load()).note||'';document.querySelector('button').onclick=async()=>{try{await AP.save({note:box.value});p.textContent='已保存'}catch(e){p.textContent=e.message}}})()"
}
```

脚本在页面内容后加载。使用事件监听器、文本节点和普通按钮，避免内联事件、动态脚本、表单跳转和外部资源。来自用户、模型、附件及远端的内容应按不可信文本显示。不要直接拼接到 HTML 中。

## 接口与权限

以下方法均返回 Promise。捕获取消或失败时的错误并显示给用户。只有桌面版提供完整的插件页面和消息通道。

| 权限 | 方法 | 行为 |
| --- | --- | --- |
| 基础 | `AP.context()`、`AP.confirm(text)` | 返回项目名、忙碌状态和成员的 ID、名称、角色与启用状态，或请求一次确认 |
| storage | `AP.load()`、`AP.save(object)` | 首次返回空对象。先读再写，按版本核对整份 JSON，最多 8 MiB。出现冲突时重新打开并核对修改 |
| attachments | `AP.attach(file)`、`AP.download(id)`、`AP.extract(id)` | 保存常用文档、图片和媒体等，每份最多 16 MiB，返回 id、name、size。通过本插件的附件编号另存或本机提取文本 |
| tasks | `AP.task(request)`、`AP.runs()` | 确认后按本机配置派工，返回 id、key、status。可读取当前项目本插件最近 150 次运行摘要，每步正文最多 4000 字符 |
| board | `AP.board()` | 确认后通过已登录的 GitHub CLI 读取当前 origin 的未关闭 Issue 和 PR，各最多 100 条，正文最多 4096 字符 |
| checks | `AP.check(name)` | 确认后在独立的临时工作树执行指定 npm 脚本，返回 ok、exitCode、output。检查主线基线，不能替代具体任务的审核 |
| copy | `AP.copy(text)` | 用户确认后复制到本机剪贴板 |

正文预览支持 UTF-8 的 TXT、MD、CSV、JSON 以及 DOCX、XLSX。最多返回 6000 个 UTF-16 单元，不执行公式或宏，不提供 PDF 提取或 OCR。只把用户有权使用且核对过的内容放入任务描述。

脚本名称限于 `test`、`build` 及以小写英文、数字、短横线为前缀的 `:check`、`:balance`、`:test`。构建遇到 package-lock.json 时先用 npm 离线安装锁定依赖并跳过安装脚本。离线缓存及项目要求的其他工具须已就绪。仓库脚本会以本机权限运行，只在信任项目时确认。

## 派工示例

```js
const read = await AP.task({key:'ticket-7-plan', task:'列出验收要点', reader:'@lead'})
// 在后续用户操作中调用 AP.runs() 查看结果，核对后再发起开发
const job = await AP.task({key:'ticket-7', task:'根据已确认范围实现筛选并添加测试'})
```

- `key` 是业务标识，限 1 至 80 个英文字母、数字、下划线、点或短横线。任务描述最多 12000 字符。只读任务指定 `reader` 为 `@lead` 或已启用的成员 ID。开发任务可用 `workers` 限定候选开发成员。
- 一项开发任务内使用共享工作树，整合后验收和双审。下游用 `parents: [job.id]` 继承审核通过的开发成果，按执行编号去重、校验归档。上游冲突或缺失时先处理阻塞。只读报告不能作为前置代码。
- 续修使用相同业务标识和 `retry: job.id`，沿用原有依赖，不能另传前置任务。每次派工由用户确认。记录运行编号并核对结果，出现网络或程序中断时不要自动重复派工。插件不能直接指定仓库路径、命令行、密钥或发布参数。
- 数据位于本机项目数据目录的 `plugins/app-<id>/`。安装信息、业务记录和附件分别保存在 installed.json、records.json 和 attachments 目录。插件可以读写其权限范围内的数据，请仅导入可信来源的包。插件页通过受限消息通道与 AP 通信，不能直接访问父窗口或调用宿主原生对象。

## 回归

构建桌面程序后运行 `tests/desktop.ps1` 检查插件导入、停用、重开、页面稳定性及附件往返。运行 `tests/verify.ps1 -Browser` 复查权限、数据隔离、文本解析、前置任务与续修、模型配置及现有工作流。
