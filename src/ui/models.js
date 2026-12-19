'use strict'
function sources() {
  const local = state.providers.find(p=>p.id==='local')
  const codex = {id:'codex',name:'Codex',model:'Codex 默认',suggestions:state.env.models,configured:state.env.ready}
  return [codex,local,...state.providers.filter(p=>p.id!=='local')].filter(Boolean)
}
function source(id) {
  return sources().find(p=>p.id===id) || sources()[0]
}
function serviceLabel(member) {
  const p=source(member.provider)
  return member.model || p.model || p.name
}
function providerMark(p) {
  const marks={local:icon('monitor',23),codex:'C',claude:'Cl',deepseek:'D',glm:'GL',kimi:'K',gemini:'G'}
  return `<span class="provider-mark ${p.id}">${marks[p.id]}</span>`
}
function modelCenter() {
  const list = sources()
  const quick = ['local','codex'].map(source)
  return `<div class="panel source-summary"><div>${icon('models',21)}
    <strong>${list.filter(p=>p.configured).length} / ${list.length}</strong> 已配置</div>
    <span>${icon('reviewer',16)}密钥由当前 Windows 账户加密保存，不随团队导出</span></div>
    ${state.performance.low?'<p class="notice">节省内存已开启。使用本地模型时，建议仅加载一个小型量化模型，缩短上下文，先用单成员只读任务测试。</p>':''}
    <div class="cards local-routes">${quick.map(modelCard).join('')}</div>
    <div class="cards sources">${list.filter(p=>!['local','codex'].includes(p.id)).map(modelCard).join('')}</div>
    <div class="panel next-step"><div class="grow"><h2>为团队分配模型</h2><small>可为全员切换默认模型，也可在成员设置中分别指定。实际派发任务需要本机 Codex CLI。</small></div>${button('nav:team','Agent 管理','arrow')}</div>`
}
function modelCard(p) {
  const {busy,env,team}=state
  const native=p.id==='codex', local=p.id==='local'
  const users=[...team.agents,team.initializer].filter(a=>a.provider===p.id && a.enabled)
  const status=native?(env.checking?'检查中':env.ready?'已连接':'需检查'):(p.configured?'已配置':'待配置')
  const subtitle=native?'本地 CLI':local?'Ollama · LM Studio':p.id==='claude'?'Anthropic Messages':'Chat Completions'
  const model=native?env.models.length+' 个可选模型':p.model||'选择或填写模型 ID'
  const applyAll=(local||native) && p.configured
  return `<section class="panel source">
    <div class="row">${providerMark(p)}<div class="grow"><h2>${p.name}</h2><small>${subtitle}</small></div>
    <span class="service-state ${p.configured?'on':''}"><i class="dot ${p.configured?'done':''}"></i>${status}</span></div>
    <div class="endpoint"><small>${native?'模型目录':'默认模型'}</small><strong class="truncate" title="${esc(model)}">${esc(model)}</strong>
    <small class="truncate">${native?'沿用本机 Codex 配置':esc(p.address)}</small></div>
    <footer><span title="${esc(users.map(a=>a.name).join('、'))}">${icon('team',15)}${users.length} 位成员</span>
    ${native?button('probe','重新检查','refresh','',env.checking):button('provider:'+p.id,p.configured?'管理连接':'配置连接','settings','',busy)}
    ${applyAll?button('apply-team:'+p.id,'全员使用',null,'route-all',busy):''}</footer>
  </section>`
}
function applyTeamSource(id) {
  if(!['local','codex'].includes(id) || !source(id).configured || state.busy) return
  const team=state.team, p=source(id)
  const updated=a=>({...a,provider:id,model:''})
  modal('切换全员模型',`<p class="notice">${team.agents.length} 位团队成员和初始化成员将改用 ${p.name} · ${esc(p.model)}。</p>
    <small>包括已停用成员。成员各自指定的模型 ID 将清空，规则、名称和预算保持不变。之后仍可在「Agent 管理」单独修改。</small>`,
    submit('确认切换'),'apply-team-form')
  $('apply-team-form').onsubmit=async e=>{
    e.preventDefault()
    await save({...team,agents:team.agents.map(updated),initializer:updated(team.initializer)})
  }
}
document.addEventListener('click',e=>{
  const action=e.target.closest('[data-do]')?.dataset.do||''
  if (action.startsWith('apply-team:')) applyTeamSource(action.split(':')[1])
})
function optionsFor(p) {
  return [...new Set([...(p.id==='codex'?[]:[p.model]),...p.suggestions])].filter(Boolean).map(m=>`<option value="${esc(m)}">`).join('')
}
const localServers = {Ollama:'http://127.0.0.1:11434/v1','LM Studio':'http://127.0.0.1:1234/v1'}
function providerEditor(id) {
  const p=source(id), local=id==='local'
  const hint = local?'请先在本机启动 OpenAI 兼容服务。模型需支持工具调用和结构化输出。':
    p.id==='kimi'?'国内站和国际站使用各自的地址与密钥。国际站可填 https://api.moonshot.ai/v1。':
    '可使用同一协议的可信服务地址。变更地址时必须重新输入密钥。'
  const presets = Object.keys(localServers).map(name=>`<button type="button" data-preset="${name}">${name}</button>`).join('')
  modal('配置 '+p.name, `${local?`<div class="server-presets"><small>快速填入地址</small>${presets}</div>`:''}
    <label>API 基础地址<input type="url" required name="address" maxlength="512" value="${esc(p.address)}" autocomplete="off" spellcheck="false"></label>
    <small>请求路径自动追加 ${p.route}。${hint}</small>
    <label>API Key${local?'（选填）':''}<input type="password" name="key" maxlength="4096" autocomplete="new-password" spellcheck="false"
      placeholder="${p.hasKey?'已保存，留空仅在地址不变时保留':local?'本机服务无需密钥时留空':'输入服务商签发的 API Key'}" ${p.hasKey||local?'':'required'}></label>
    ${local&&p.hasKey?'<label class="inline"><input type="checkbox" name="clearKey">移除已保存的密钥</label>':''}
    <label for="default-model">默认模型 ID</label>
    <div class="row model-choose"><input id="default-model" name="model" list="provider-list" value="${esc(p.model)}" maxlength="128" required autocomplete="off" placeholder="输入模型 ID">
      ${local?'<button type="button" id="list-models">读取模型</button>':''}</div>
    <datalist id="provider-list">${optionsFor(p)}</datalist>
    ${local?'<select aria-label="本机模型列表" id="available-models" hidden></select>':'<small>下拉建议可手动替换，以你的账户实际可用模型为准。</small>'}
    <div class="notice" id="connection-result" role="status">${local?'读取列表仅访问 /models。测试连接将发送一句问候，不会发送项目内容。':'测试只发送一条简短问候，可能产生少量 API 费用。保存不会自动调用服务。'}</div>`,
    (p.configured?button('forget:'+id,'清除配置',null,'remove'):'') + button('test:'+id,'测试连接','pulse') +
      '<button class="primary">保存连接</button>','connection-form')
  const form=$('connection-form')
  form.oninput=e=>{
    $('connection-result').textContent='配置已修改，可重新测试。'
    form.querySelector('[role=alert]')?.remove()
    if (local && e.target.name==='address') resetModels()
    if (local && e.target.name==='model') $('available-models').value=e.target.value
    if (local && form.elements.clearKey) {
      if (e.target.name==='clearKey' && e.target.checked) form.elements.key.value=''
      if (e.target.name==='key') form.elements.clearKey.checked=false
    }
  }
  if (local) {
    form.querySelectorAll('[data-preset]').forEach(b=>b.onclick=()=>{
      const input=form.elements.address
      const address=localServers[b.dataset.preset]
      if (input.value!==address) {
        input.value=address
        form.elements.model.value=''
        form.elements.key.value=''
        input.dispatchEvent(new Event('input',{bubbles:true}))
      }
    })
    $('list-models').onclick=()=>discoverModels(form)
    $('available-models').onchange=e=>{ if(e.target.value) form.elements.model.value=e.target.value }
  }
  form.onsubmit=async e=>{
    e.preventDefault()
    const payload=providerPayload(form,id)
    if (!confirmAddress(p,payload)) return
    await api('provider',payload)
    if (!form.isConnected) return
    dialog.close()
    await sync(true)
    info(p.name+' 连接已保存')
  }
}
function resetModels() {
  $('available-models').hidden=true
  $('available-models').replaceChildren()
  $('provider-list').replaceChildren()
}
function providerPayload(form,id) {
  return {...Object.fromEntries(new FormData(form)),id,clearKey:!!form.elements.clearKey?.checked}
}
function lockConnection(form,locked) {
  form.querySelectorAll('input,select,footer button,[data-preset],#list-models').forEach(el=>el.disabled=locked)
}
async function discoverModels(form) {
  if(!form.elements.address.reportValidity()) return
  const result=$('connection-result'), list=$('available-models')
  const payload={...providerPayload(form,'local'),model:'discovery'}
  form.querySelector('[role=alert]')?.remove()
  lockConnection(form,true)
  resetModels()
  result.textContent='正在读取本机模型…'
  try {
    const {models}=await api('list-models',payload)
    if (!form.isConnected) return
    if (!models.length) {
      result.textContent='服务未列出模型，请先加载模型或手动填写模型 ID。'
      return
    }
    const input=form.elements.model
    if (!input.value.trim()) input.value=models[0]
    list.replaceChildren(new Option('选择服务返回的模型',''),...models.map(m=>new Option(m,m)))
    list.value=models.includes(input.value)?input.value:''
    list.hidden=false
    result.textContent='已读取 '+models.length+' 个模型，请确认上方的默认模型 ID。'
  } catch(e) {
    result.textContent='读取失败 · '+e.message+'。也可手动填写模型 ID。'
  } finally { lockConnection(form,false) }
}
function confirmAddress(p,data) {
  const address=data.address.trim().replace(/\/+$/,'')
  return p.id==='local' || address===p.url || (p.configured && address===p.address) ||
    confirm('这是自定义地址。密钥和模型请求将发送至 '+address+'，确认信任此地址？')
}
async function connectionTest(id) {
  const form=$('connection-form')
  if(!form.reportValidity()) return
  const payload=providerPayload(form,id)
  if(!confirmAddress(source(id),payload)) return
  const result=$('connection-result')
  form.querySelector('[role=alert]')?.remove()
  lockConnection(form,true)
  result.textContent='正在测试模型连接…'
  try {
    const response=await api('test-provider',payload)
    result.textContent='连接成功 · '+response.model+' 已返回文本。'+
      (response.usage?'本次使用 '+count(response.usage.totalTokens)+' tokens。':'服务未上报用量。')
  } catch(e) {
    result.textContent='测试未通过 · '+e.message
  } finally { lockConnection(form,false) }
}
function memberModel(a) {
  const p=source(a.provider)
  return `<div class="fields"><label>服务商<select name="provider">${sources().map(s=>
    `<option value="${s.id}" ${s.id===p.id?'selected':''}>${s.name}${s.configured?'':' · 待配置'}</option>`).join('')}</select></label>
    <label>模型 ID<input name="model" maxlength="128" list="models" placeholder="${esc(p.model)}" value="${esc(a.model)}" autocomplete="off"></label></div>
    <datalist id="models">${optionsFor(p)}</datalist><small id="member-model-hint">${modelHint(p)}</small>`
}
function modelHint(p) {
  if(!p.configured && p.id!=='codex') return '请在模型中心配置 '+p.name+'，完成后才能启动任务。'
  return '留空跟随服务商默认模型，也可输入模型 ID 单独指定。'
}
const setupNames={idle:'待初始化',running:'初始化中',ready:'已就绪',failed:'初始化失败',stale:'需要更新',stopped:'已停止'}
function setupNotice() {
  const agent=state.team.initializer
  return `仅对可信仓库启用。由「${esc(agent.name)}」使用 ${esc(source(agent.provider).name)} 分析清单，消耗一轮模型额度。程序将在独立目录准备 SDK 和依赖。还原会读取项目构建配置，可能运行项目代码并联网下载。`
}
function setupPanel(compact=false) {
  const {setup:s,team,project,busy}=state
  const agent=team.initializer
  if(compact && (!project || s.status!=='running')) return ''
  if(!project) return `<section class="panel box setup"><div class="row"><h2>${icon('environment')}项目初始化</h2>${button('setup-agent','配置 AI','settings','',busy)}</div><small>导入项目时可使用 ${esc(serviceLabel(agent))} 分析依赖。可以提前设置模型、预算和规则。</small></section>`
  if(s.automatic) {
    if(compact) return installPanel(true)
    return `<section class="panel box setup">
      <div class="row"><h2>${icon('environment')}高级初始化 · 可选</h2>${button('setup-agent','配置 AI','settings','quiet',busy)}</div>
      <small>也可以让「${esc(agent.name)}」使用 ${esc(serviceLabel(agent))} 分析依赖，消耗一轮模型额度。</small>
      ${button('setup','使用 AI 初始化','refresh','',busy||!canRun([agent]))}</section>`
  }
  const active=s.status==='running'
  const status=s.status==='ready'?'done':active?'running':s.status==='idle'?'queued':'failed'
  const tools=[s.sdk&&'.NET SDK '+s.sdk,s.node&&'Node '+s.node,s.pnpm&&'pnpm '+s.pnpm,
    s.projects.length&&s.projects.length+' 个还原入口',...(s.commands||[])].filter(Boolean)
  return `<section class="panel box setup">
    <div class="row"><h2>${icon('environment')}高级初始化 · 可选</h2><span class="badge ${status}"><i></i>${setupNames[s.status]}</span></div>
    <p role="status">${esc(s.detail||'按需让 AI 分析 .NET 10 和 pnpm 项目，准备可重复使用的依赖缓存。其他项目可直接发起任务。')}</p>
    ${tools.length?`<div class="tags">${tools.map(x=>`<span>${esc(x)}</span>`).join('')}</div>`:''}
    <div class="row setup-member"><span class="avatar environment">${icon('environment')}</span>
    <div class="grow"><strong>${esc(agent.name)}</strong><small>${esc(s.model||serviceLabel(agent))} · 上次分析 ${count(s.tokens)} tokens${s.revision?' · '+esc(s.revision.slice(0,8)):''}${s.finished?' · '+new Date(s.finished).toLocaleString():''}</small></div>
    ${button('setup-agent','配置 AI','settings','quiet',busy)}</div>
    ${s.log.length?`<details id="setup-log" ${active?'open':''}><summary>初始化记录</summary>
      <p>${esc(s.summary)}</p>${s.log.map(x=>`<small>${esc(x)}</small>`).join('')}</details>`:''}
    ${active?button('stop','停止初始化','stop','danger'):button('setup',s.status==='idle'?'初始化项目环境':s.status==='ready'||s.planned?'重新分析':'重试初始化','refresh',s.status==='ready'?'':'primary',busy||!canRun([agent]))}
  ${!active&&s.planned?button('repair','修复依赖 · 不调用 AI',null,'quiet',busy):''}
  </section>`
}
function confirmSetup(reuse=false) {
  const project=state.project
  modal('初始化项目环境',`<p class="repo-name">${esc(project)}</p><div class="notice">${reuse?'复用本项目上次的初始化计划，不调用模型。仅对可信仓库执行依赖还原，可能联网或运行项目构建代码。':setupNotice()}</div>
    <small>后续工作树复用依赖包。初始化期间可以查看进度，也可以随时停止。</small>`,submit('开始初始化'),'setup-form')
  $('setup-form').onsubmit=async e=>{
    e.preventDefault()
    await api('initialize',{repo:project,reuse})
    dialog.close()
    view='settings'
    await sync(true)
  }
}
function projectPanel() {
  const {busy,project}=state
  return `<section class="panel box project-box"><div class="row"><h2>${icon('folder')}本地项目</h2>
    ${state.pinned?'<span class="ready">已绑定此项目</span>':button('project',project?'更换目录':'导入目录','folder',project?'':'primary',busy)}</div>
    <p class="repo-name">${esc(project || '尚未导入项目')}</p>
    <small>保存后自动检查项目环境。只在本机读取目录和依赖清单，不会自动调用模型、联网或安装软件。</small>
    </section>`
}
function projectEditor(returnToLaunch=false, draft='', reader='', saved={}) {
  modal('导入本地项目', `<label>项目文件夹或 Git 仓库根目录<div class="row repo-input">
    <input name="repo" required value="${esc(state.project)}" placeholder="D:\\Projects\\my-project">
    ${button('browse','选择文件夹','folder')}</div></label>
    <div class="notice">保存时自动检查语言、工具版本和依赖清单。这个步骤在本机完成，不消耗 Token。</div>
    <small>仓库在执行任务时使用 origin/main，无 origin 时使用本地 main 或当前提交。普通文件夹会在工作区生成隔离的源码快照。</small>`,
    submit('保存并检查环境'),'project-form')
  $('project-form').onsubmit=async e=>{
    e.preventDefault()
    const repo=e.target.elements.repo.value
    await api('project',{repo})
    dialog.close()
    view='settings'
    selected=null
    window.scrollTo(0,0)
    await sync(true)
    if(returnToLaunch) {
      const same=saved.repo===state.project
      newTask(draft,reader,same?saved.id:'',null,'','',saved.publish,same?saved.targetPr:0)
    }
  }
}

let savedDraft=''
function canRun(agents) {
  return state.env.sandbox && (state.env.ready || agents.every(a=>a.provider!=='codex'))
}

function trustScope(form) {
  const pr=form.elements.targetPr
  if(pr.disabled || !pr.validity.valid || (pr.value && !/^[1-9]\d*$/.test(pr.value))) return ''
  return 'agentdeck:trust:'+JSON.stringify([form.elements.repo.value,Number(pr.value||0)])
}
function rememberChecks(scope,enabled) {
  if(!scope) return
  try {
    if(enabled) localStorage.setItem(scope,'yes')
    else localStorage.removeItem(scope)
  } catch { /* The current launch can still use its explicit checkbox. */ }
}
function inheritedConflictScope(form) {
  const {targetPr:pr,preferInherited:choice,inherited:patch}=form.elements
  if(!choice || !patch?.value || patch.value==='none' || !pr.value || !trustScope(form)) return ''
  return pr.value+':'+patch.value
}
function setLaunchTarget(form,enabled) {
  const {targetPr:pr,trustChecks:trust}=form.elements
  $('development-options').hidden=!enabled
  pr.disabled=!enabled
  const choice=form.elements.preferInherited
  if(choice) {
    const selection=inheritedConflictScope(form)
    $('inherited-conflict').hidden=choice.disabled=!selection
    if(choice.dataset.selection!==selection) choice.checked=false
    choice.dataset.selection=selection
  }
  const scope=trustScope(form)
  trust.disabled=!scope
  if(scope!==form.dataset.trustScope) {
    form.dataset.trustScope=scope
    trust.checked=false
    try { trust.checked=!!scope && localStorage.getItem(scope)==='yes' } catch {}
  }
  const relaxed=state.team.allowNonBlocking
  $('publish-action').textContent=(relaxed?'':'双重审核通过后')+
    (pr.value?'自动提交并更新原 PR，保持审阅状态':'自动提交、推送并创建 PR')
  $('publish-policy-hint').hidden=!relaxed || !form.elements.autoPublish.checked
  const code=pr.value?'目标 PR':'项目'
  $('trust-scope').textContent=`可执行 Agent 和${code}代码。仅为此${code}记住选择。`+
    (trust.checked?'':'如需 critical，未授权将停止验收。')
}
function refreshLaunch() {
  const form=$('launch'), id=form.elements.reader.value
  const selection=form.elements.inherited
  if(selection) {
    for(const option of selection.options) option.disabled=!!id && option.value!=='none'
    if(id) selection.value='none'
  }
  const lead=id==='@lead'
  $('lead-opt').hidden=!lead
  if (!lead) form.elements.allowDevelopment.checked=false
  const canWrite=lead && form.elements.allowDevelopment.checked
  setLaunchTarget(form,!id || canWrite)
  const agents=state.team.agents.filter(a=>a.enabled && (lead ? canWrite || ['manager','developer'].includes(a.role) : !id || a.id===id))
  const providers=sources().filter(p=>p.id!=='codex' && agents.some(a=>a.provider===p.id))
  const missing=providers.filter(p=>!p.configured && (!lead || agents.some(a=>a.role==='manager' && a.provider===p.id)))
  const remote=providers.filter(p=>p.id!=='local')
  const ready=canRun(lead?agents.filter(a=>a.role==='manager'):agents)
  const route=remote.length?'任务和代码上下文可能发送到 '+remote.map(p=>p.name).join('、')+'。':
    agents.every(a=>a.provider==='local')?'团队使用本地模型，Codex CLI 提供工具和沙箱。':
    '由本机 Codex CLI 调度，按成员配置使用模型。'
  const shared=state.team.sharedWorkspace?'开发成员在同一任务工作树内依次接力，完成后统一验收。':''
  $('routing').textContent=route+(state.performance.low?'节省内存已开启，成员逐个执行。':'')+(lead?canWrite?'主控可选择进入独立工作树开发与双重审核。'+shared:'主控可直接答复，或请成员只读分析后汇总。':id?'本次只读分析，不写入项目。':shared||(state.performance.low?'结果保留在独立工作树。':'最多 '+state.performance.parallel+' 名开发成员并行，结果保留在独立工作树。'))
  $('launch-ready').textContent=!ready?(state.env.error||'正在检查本机环境…'):missing.length?
    '请先在模型中心配置 '+missing.map(p=>p.name).join('、'):state.busy?'当前任务结束后可启动新任务。':''
  if(!agents.length) $('launch-ready').textContent='请选择可用成员。'
  $('launch-button').disabled=!ready || !agents.length || state.busy || !!missing.length || !$('repo-result').classList.contains('ready')
  if ($('launch-scan')) $('launch-scan').textContent=scanSummary()
}

function revisionFields(prior,adjustment,inherited) {
  const products=prior.products||[]
  const options=products.map(p=>[p.key,p.label+' · '+count(p.count)+' 个文件'])
  if(products.length>1) options.unshift(['all','全部改动 · '+products.length+' 份补丁'])
  options.push(['none','只带入需求和反馈'])
  const choice=inherited||products.find(p=>p.key==='result')?.key||options[0][0]
  const review=prior.steps.filter(s=>['review','finish'].includes(s.phase)&&s.result && (!prior.round || s.round===prior.round)).map(s=>s.name+' · '+s.result).join('\n\n')||prior.reviewContext
  const feedback=[review,prior.stage==='finish'&&review?'':prior.outcome].filter(Boolean).join('\n\n')||'暂无最终报告'
  return `<input type="hidden" name="parentId" value="${esc(prior.id)}">
    <div class="revision"><small>接续 ${shortDate(prior.started)} 的任务 · 原工作区保持不变</small>
      <strong class="truncate">${esc(prior.originalTask||prior.task)}</strong>
      ${prior.originalTask && prior.originalTask!==prior.task?`<details><summary>查看原始需求</summary><pre>${esc(prior.originalTask)}</pre>${button('restore-original','填入原始需求','copy','quiet')}</details>`:''}
      ${findingsList(prior,'previous')}
      <details><summary>${review?'查看继承的审核与复核意见':'查看上轮反馈'}</summary><pre>${esc(feedback)}</pre></details></div>
    <label>本轮补充要求<textarea name="adjustment" maxlength="4000" rows="3" required placeholder="例如，保留现有改动，按审核意见修复权限校验并补充回归测试。">${esc(adjustment)}</textarea></label>
    <label>沿用上轮成果<select name="inherited">${options.map(([key,label])=>
      `<option value="${esc(key)}" ${choice===key?'selected':''}>${esc(label)}</option>`).join('')}</select></label>
    ${products.length?'<small>选择团队开发可沿用代码。补丁冲突时会停止，你可以回到原任务重新选择。</small>':''}`
}

function newTask(draft=savedDraft, reader='', draftId='', prior=null, adjustment='', inherited='', publish=true, targetPr=0) {
  if(!state.project) return projectEditor(true,draft,reader)
  const sources=state.history.filter(r=>r.repo===state.project && canRefine(r))
  if(prior && !sources.some(r=>r.id===prior.id)) sources.unshift(prior)
  const locked=prior?.targetPr>0
  if(locked) reader=''
  const people=state.team.agents.filter(a=>a.enabled)
  const missingReader=reader && reader!=='@lead' && !people.some(a=>a.id===reader)
  modal(prior?'继续修复':draftId?'编辑草稿':reader==='@lead'?'交给主控':'新建任务', `<div class="current-repo"><div class="row"><strong>${icon('folder',16)} 本地项目</strong>${state.pinned||prior?'':button('switch','更换目录',null,'quiet',state.busy)}</div>
    <p class="repo-name">${esc(state.project)}</p><small id="repo-result">正在验证项目目录…</small></div>
    <div class="launch-status"><small id="launch-scan">${esc(scanSummary())}</small>${button('nav:environment','环境详情','arrow','quiet')}</div>
    <input type="hidden" name="repo" value="${esc(state.project)}"><input type="hidden" name="id" value="${esc(draftId)}">
    ${sources.length?`<label>接续来源<select id="task-source"><option value="">独立新任务 · 从项目基线开始</option>
      ${sources.map(r=>`<option value="${esc(r.id)}" ${prior?.id===r.id?'selected':''}>${shortDate(r.started)} · ${r.files?r.files+' 个文件 · ':''}${esc(r.subject||r.task)}</option>`).join('')}
    </select></label>`:''}
    ${prior?revisionFields(prior,adjustment,inherited):''}
    <label>协作方式<select name="reader" ${locked?'disabled':''}><option value="">团队开发 · 分工、整合验收与双重审核</option>
      <option value="@lead" ${reader==='@lead'?'selected':''}>交给主控 · 直接答复或按需分工</option>
      ${missingReader?'<option value="_inactive" disabled selected>原成员已停用或删除，请重新选择</option>':''}
      ${people.map(a=>`<option value="${a.id}" ${reader===a.id?'selected':''}>只读分析 · ${esc(a.name)}</option>`).join('')}</select></label>
    <div id="lead-opt" hidden><label class="inline"><input type="checkbox" name="allowDevelopment">允许主控在独立工作树开发（仅本次）</label></div>
    <label>${prior?'原任务与验收要求（可修改）':'任务与验收要求'}<textarea name="task" required maxlength="16000" rows="${prior?3:5}" placeholder="描述要解决的问题、允许改动的范围和验证方式…">${esc(draft)}</textarea></label>
    <div id="development-options">
      <div class="pr-target">
        <label>目标 PR 编号${locked?' · 已锁定':'（可选）'}
          <input type="number" name="targetPr" min="1" max="2147483647" step="1" inputmode="numeric"
            placeholder="例如 367" value="${esc(locked?prior.targetPr:targetPr||'')}" ${locked?'readonly':''} aria-describedby="target-hint"></label>
        <small id="target-hint">${locked?'本轮沿用同一 PR。':'修复已有 PR 请填编号。'}仅支持本仓库指向 main 的开放 PR。发布时保留草稿状态，不合并。</small>
      </div>
      ${prior && !locked?`<div id="inherited-conflict" hidden>
        <label class="inline"><input type="checkbox" name="preferInherited" disabled aria-describedby="conflict-risk">合并冲突时沿用上轮已保存的文件</label>
        <small id="conflict-risk" class="invalid">默认冲突即停止。仅在确认上轮已包含原 PR 实现时选择。相同文件的冲突可能覆盖 PR 中其他修改。</small>
      </div>`:''}
      <label class="inline"><input type="checkbox" name="trustChecks">信任本项目，允许在本机运行整合测试</label>
      <small id="trust-scope"></small>
      <label class="inline" id="pr-option"><input type="checkbox" name="autoPublish" ${publish?'checked':''}><span id="publish-action"></span></label>
      <small id="publish-policy-hint" hidden>优先返修。完成双审后仅剩 P2、P3 且测试失败原因已核实时，可推送并在 PR 评论中列出未完成项。</small>
      <small>开发上限 ${state.team.maxRounds??1} 轮${state.team.maxRounds>1?'，含自动返工':''} · ${checkModeLabel(state.team)} · ${state.team.totalBudget?count(state.team.totalBudget)+' tokens':'任务总预算不限'}</small>
    </div>
    <small id="launch-ready" class="invalid"></small><div class="notice" id="routing"></div>`,
    button('cancel','取消')+'<button type="submit" value="draft">保存草稿</button><button id="launch-button" value="run" class="primary" disabled>'+(prior?'启动新一轮':'启动任务')+'</button>', 'launch')
  const result=$('repo-result'), expected=state.project
  if($('task-source')) $('task-source').onchange=async e=>{
    const form=$('launch'), id=e.target.value, published=form.elements.autoPublish.checked
    const note=form.elements.adjustment?.value??form.elements.task.value
    try {
      const r=id?await api('continuation',{id}):null
      if(!form.isConnected || e.target.value!==id) return
      dialog.close()
      newTask(r?.task||note,r&&!r.products?.length?r.reader||'':'',draftId,r,r?note:'','',published)
    } catch(err){e.target.value=prior?.id||'';info(err.message)}
  }
  const launch=$('launch')
  launch.elements.targetPr.oninput=e=>{
    const pr=e.target
    pr.setCustomValidity(pr.value && !/^[1-9]\d*$/.test(pr.value)?'请输入有效的 PR 编号':'')
    refreshLaunch()
  }
  if(launch.elements.inherited) launch.elements.inherited.onchange=refreshLaunch
  launch.elements.trustChecks.onchange=e=>{
    if(!e.target.checked) rememberChecks(trustScope(launch),false)
    refreshLaunch()
  }
  const restore=launch.querySelector('[data-do=restore-original]')
  if(restore) restore.onclick=()=>{
    launch.elements.task.value=prior.originalTask
    launch.elements.task.focus()
  }
  launch.elements.autoPublish.onchange=refreshLaunch
  launch.elements.reader.onchange=refreshLaunch
  $('launch').elements.allowDevelopment.onchange=refreshLaunch
  refreshLaunch()
  api('verify').then(({repo})=>{
    if (!result.isConnected) return
    if(repo!==expected) throw Error('项目已变更，请重新打开任务')
    result.textContent='✓ 目录可用 · 启动时创建独立工作区'
    result.className='ready'
    refreshLaunch()
  }).catch(e=>{result.textContent=e.message;result.className='invalid'})
}
