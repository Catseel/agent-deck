'use strict'
function sources() {
  return [{id:'codex',name:'Codex',model:'Codex 默认',suggestions:state.env.models,configured:state.env.ready}, ...state.providers]
}
function source(id) {
  return sources().find(p=>p.id===id) || sources()[0]
}
function serviceLabel(member) {
  const p=source(member.provider)
  return member.model || p.model
}
function providerMark(p) {
  const marks={codex:'C',claude:'Cl',deepseek:'D',glm:'GL',kimi:'K',gemini:'G'}
  return `<span class="provider-mark ${p.id}">${marks[p.id]}</span>`
}
function modelCenter() {
  const {busy,env,team}=state
  const list=sources()
  return `<div class="panel source-summary"><div>${icon('models',21)}
    <strong>${list.filter(p=>p.configured).length} / ${list.length}</strong> 已配置</div>
    <span>${icon('reviewer',16)}密钥由当前 Windows 账户加密保存，不随团队导出</span></div>
    <div class="cards sources">${list.map(p=>{
      const native=p.id==='codex'
      const users=team.agents.filter(a=>a.provider===p.id && a.enabled)
      const status=native?(env.checking?'检查中':env.ready?'已连接':'需检查'):(p.configured?'已配置':'待配置')
      const subtitle=native?'本地 CLI':p.id==='claude'?'Anthropic Messages':'Chat Completions'
      return `<section class="panel source">
        <div class="row">${providerMark(p)}<div class="grow"><h2>${p.name}</h2><small>${subtitle}</small></div>
        <span class="service-state ${p.configured?'on':''}"><i class="dot ${p.configured?'done':''}"></i>${status}</span></div>
        <div class="endpoint"><small>${native?'模型目录':'默认模型'}</small><strong class="truncate">${native?env.models.length+' 个可选模型':esc(p.model)}</strong>
        <small class="truncate">${native?'沿用本机 Codex 配置':esc(p.address)}</small></div>
        <footer><span title="${esc(users.map(a=>a.name).join('、'))}">${icon('team',15)}${users.length} 位成员</span>
        ${native?button('probe','重新检查','refresh','',env.checking):button('provider:'+p.id,p.configured?'管理连接':'配置连接','settings','',busy)}</footer>
      </section>`
    }).join('')}</div>
    <div class="panel next-step"><div class="grow"><h2>为团队分配模型</h2><small>先配置连接，再为每位成员选择服务商和模型。测试连接会发出一次简短请求。</small></div>${button('nav:team','Agent 管理','arrow')}</div>`
}
function optionsFor(p) {
  return [...new Set([...(p.id==='codex'?[]:[p.model]),...p.suggestions])].map(m=>`<option value="${esc(m)}">`).join('')
}
function providerEditor(id) {
  const p=source(id)
  const hint = p.id==='kimi'?'国内站和国际站使用各自的地址与密钥。国际站可填 https://api.moonshot.ai/v1。':
    '可使用同一协议的可信服务地址。变更地址时必须重新输入密钥。'
  modal('配置 '+p.name, `<label>API 基础地址<input type="url" required name="address" maxlength="512" value="${esc(p.address)}" autocomplete="off" spellcheck="false"></label>
    <small>请求路径自动追加 ${p.route}。${hint}</small>
    <label>API Key<input type="password" name="key" maxlength="4096" autocomplete="new-password" spellcheck="false"
      placeholder="${p.configured?'已保存，留空保留原密钥':'输入服务商签发的 API Key'}" ${p.configured?'':'required'}></label>
    <label>默认模型 ID<input name="model" list="provider-list" value="${esc(p.model)}" maxlength="128" required autocomplete="off"></label>
    <datalist id="provider-list">${optionsFor(p)}</datalist>
    <small>下拉建议可手动替换，以你的账户实际可用模型为准。</small>
    <div class="notice" id="connection-result" role="status">测试只发送一条简短问候，可能产生少量 API 费用。保存不会自动调用服务。</div>`,
    (p.configured?button('forget:'+id,'清除配置',null,'remove'):'') + button('test:'+id,'测试连接','pulse') +
      '<button class="primary">保存连接</button>','connection-form')
  const form=$('connection-form')
  form.oninput=()=>{
    $('connection-result').textContent='配置已修改，可重新测试。测试请求可能产生少量 API 费用。'
    form.querySelector('[role=alert]')?.remove()
  }
  form.onsubmit=async e=>{
    e.preventDefault()
    const payload={...Object.fromEntries(new FormData(form)),id}
    if (!confirmAddress(p,payload)) return
    await api('provider',payload)
    form.reset()
    dialog.close()
    await sync(true)
    info(p.name+' 连接已保存')
  }
}
function confirmAddress(p,data) {
  const address=data.address.trim().replace(/\/+$/,'')
  return address===p.url || (p.configured && address===p.address) ||
    confirm('这是自定义地址。密钥和模型请求将发送至 '+address+'，确认信任此地址？')
}
async function connectionTest(id) {
  const form=$('connection-form')
  if(!form.reportValidity()) return
  const payload={...Object.fromEntries(new FormData(form)),id}
  if(!confirmAddress(source(id),payload)) return
  const result=$('connection-result')
  form.querySelector('[role=alert]')?.remove()
  const actions=[...form.querySelectorAll('input,footer button')]
  actions.forEach(el=>el.disabled=true)
  result.textContent='正在测试模型连接…'
  try {
    const response=await api('test-provider',payload)
    result.textContent='连接成功 · '+response.model+' 已返回文本。'
  } catch(e) {
    result.textContent='测试未通过 · '+e.message
  } finally { actions.forEach(el=>el.disabled=false) }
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
const setupBlocked=()=>!['idle','ready'].includes(state.setup.status)
function setupNotice() {
  const agent=state.team.initializer
  return `仅对可信仓库启用。由「${esc(agent.name)}」使用 ${esc(source(agent.provider).name)} 分析清单，消耗一轮模型额度。程序将在独立目录准备 SDK 和依赖。还原会读取项目构建配置，可能运行项目代码并联网下载。`
}
function setupPanel(compact=false) {
  const {setup:s,team,project,busy}=state
  const agent=team.initializer
  if(compact && (!project || s.status==='ready'||s.status==='idle')) return ''
  if(!project) return `<section class="panel box setup"><div class="row"><h2>${icon('environment')}项目初始化</h2>${button('setup-agent','配置 AI','settings','',busy)}</div><small>导入项目时可使用 ${esc(serviceLabel(agent))} 分析依赖。可以提前设置模型、预算和规则。</small></section>`
  const active=s.status==='running'
  const status=s.status==='ready'?'done':active?'running':s.status==='idle'?'queued':'failed'
  const tools=[s.sdk&&'.NET SDK '+s.sdk,s.node&&'Node '+s.node,s.pnpm&&'pnpm '+s.pnpm,
    s.projects.length&&s.projects.length+' 个还原入口',...(s.commands||[])].filter(Boolean)
  return `<section class="panel box setup">
    <div class="row"><h2>${icon('environment')}项目环境</h2><span class="badge ${status}"><i></i>${setupNames[s.status]}</span></div>
    <p role="status">${esc(s.detail||'首次准备一次 SDK 和依赖。新任务自动验证版本，清单未变时复用已有环境。')}</p>
    ${tools.length?`<div class="tags">${tools.map(x=>`<span>${esc(x)}</span>`).join('')}</div>`:''}
    <div class="row setup-member"><span class="avatar environment">${icon('environment')}</span>
    <div class="grow"><strong>${esc(agent.name)}</strong><small>${esc(s.model||serviceLabel(agent))} · 上次分析 ${count(s.tokens)} tokens${s.revision?' · '+esc(s.revision.slice(0,8)):''}${s.finished?' · '+new Date(s.finished).toLocaleString():''}</small></div>
    ${button('setup-agent','配置 AI','settings','quiet',busy)}</div>
    ${s.log.length?`<details id="setup-log" ${active?'open':''}><summary>初始化记录</summary>
      <p>${esc(s.summary)}</p>${s.log.map(x=>`<small>${esc(x)}</small>`).join('')}</details>`:''}
    ${active?button('stop','停止初始化','stop','danger'):button('setup',s.status==='idle'?'初始化项目环境':s.status==='ready'||s.planned?'重新分析':'重试初始化','refresh',s.status==='ready'?'':'primary',busy||!state.env.ready)}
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
  return `<section class="panel box"><div class="row"><h2>${icon('folder')}默认项目</h2>
    ${button('project',project?'更换目录':'导入目录','folder','',busy)}</div>
    <p class="repo-name">${esc(project || '尚未导入项目')}</p>
    <small>仅保存在本机。创建任务会自动验证目录和 Git 远端，从 origin/main 新建独立工作树。</small>
    ${project?button('verify','验证目录','check','quiet'):''}</section>`
}
function projectEditor(returnToLaunch=false, draft="") {
  modal('导入默认项目', `<label>本地 Git 仓库根目录<div class="row repo-input">
    <input name="repo" required value="${esc(state.project)}" placeholder="D:\\Projects\\my-repo">
    ${button('browse','选择文件夹','folder')}</div></label>
    <div class="notice">${setupNotice()}</div>
    <small>已有环境会自动复用。只想保存路径时，可选「验证并保存」，之后在配置页初始化。</small>`,
    '<button type="submit">验证并保存</button><button type="submit" name="prepare" class="primary" '+(!state.env.ready?'disabled':'')+'>保存并初始化</button>','project-form')
  $('project-form').onsubmit=async e=>{
    e.preventDefault()
    const repo=e.target.elements.repo.value
    const initialize=e.submitter?.name==='prepare'
    await api('project',{repo,initialize})
    dialog.close()
    await sync(true)
    if(initialize && state.setup.status!=='ready') {
      if(returnToLaunch) savedDraft=draft
      view='settings'
      render()
    } else if(returnToLaunch) newTask(draft)
    else info('目录验证通过，已设为默认项目')
  }
}
let savedDraft=''
function newTask(draft=savedDraft) {
  if(!state.project) return projectEditor(true)
  const providers=sources().filter(p=>p.id!=='codex' && state.team.agents.some(a=>a.enabled && a.provider===p.id))
  const missing=providers.filter(p=>!p.configured)
  const routing=providers.length? '启用的外部服务有 '+providers.map(p=>p.name).join('、')+'。任务、代码上下文和工具结果可能发送给这些服务。':'使用本机 Codex 服务。'
  modal('新建任务', `<div class="current-repo"><div class="row"><strong>${icon('folder',16)} 默认项目</strong>${button('switch','更换目录',null,'quiet')}</div>
    <p class="repo-name">${esc(state.project)}</p><small id="repo-result">自动验证中…</small></div>
    ${state.setup.status==='ready'?`<small class="ready">项目环境已准备 · 启动时核对依赖清单</small>`:`<div class="${setupBlocked()?'alert':'notice'}">项目环境${setupNames[state.setup.status]} ${button('nav:settings','前往配置','arrow','quiet')}</div>`}
    <input type="hidden" name="repo" value="${esc(state.project)}">
    <label>任务与验收要求<textarea name="task" required maxlength="16000" rows="7" placeholder="描述要解决的问题、允许改动的范围和验证方式…">${esc(draft)}</textarea></label>
    <small id="launch-ready" class="invalid">${state.env.ready?'':esc(state.env.error||'正在检查本机环境…')}</small>
    <div class="notice">${routing}最多 ${state.team.parallel} 名开发成员并行，结果保留在独立工作树。</div>
    ${missing.length?`<div class="alert">尚未配置 ${missing.map(p=>p.name).join('、')}。${button('nav:models','前往模型中心','arrow','quiet')}</div>`:''}`,
    button('cancel','取消')+'<button id="launch-button" class="primary" disabled>启动任务</button>', 'launch')
  const result=$('repo-result'), launch=$('launch-button')
  const expected=state.project
  api('verify').then(({repo})=>{
    if(repo!==expected) throw Error('默认项目已变更，请重新打开任务')
    result.textContent='✓ 目录、Git 和 origin 已验证，启动时将拉取 main'
    result.className='ready'
    if(!setupBlocked() && missing.length===0) launch.disabled=!state.env.ready || state.busy
  }).catch(e=>{result.textContent=e.message;result.className='invalid'})
}
