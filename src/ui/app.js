'use strict'
const $ = id => document.getElementById(id)
const dialog = $('dialog')
const esc = x => String(x ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;', '<':'&lt;', '>':'&gt;', '"':'&quot;', "'":'&#39;'}[c]))
const count = n => Number(n).toLocaleString('en-US')
const key = location.hash.slice(1) || sessionStorage.deck
sessionStorage.deck = key
history.replaceState(null, '', '/')
let state, selected = null, view = 'dashboard', timer, flashTimer, offline = false
const roles = {manager:'总管', developer:'开发', reviewer:'审核', environment:'环境',initializer:'初始化',verification:'整合验收'}
const stages = {waiting:'等待其他窗口',prepare:'准备仓库',target:'导入 PR',route:'主控判断',consult:'只读分工',synthesis:'汇总答复',inspect:'只读分析', environment:'环境检查', plan:'任务分配', develop:'并行开发', integrate:'集成改动', verify:'整合验收', review:'代码审核', finish:'总管复核',publish:'提交 PR'}
const statuses = {running:'执行中', done:'已完成', failed:'失败', blocked:'未通过', stopped:'已停止', queued:'等待中', idle:'待命', off:'已停用'}
const pages = {dashboard:'总览', team:'Agent 管理', models:'模型中心', history:'任务管理', settings:'配置与迁移', usage:'Token 用量'}
const paths = {
  chat:'M4 4h16v13H9l-5 4zM8 9h8M8 13h5',
  models:'M12 2l9 5v10l-9 5-9-5V7zM3 7l9 5 9-5M12 12v10M8 5l9 5',
  logo:'M12 3 2 8l10 5 10-5z M2 12l10 5 10-5 M2 16l10 5 10-5',
  dashboard:'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z',
  team:'M16 21v-2a4 4 0 0 0-4-4H7a4 4 0 0 0-4 4v2 M13.5 7.5a4 4 0 1 1-8 0 4 4 0 1 1 8 0M17 4q6 3 0 7M18 15q4 1 4 6',
  history:'M7 3h14v18H3V3h4M8 3V1h8v5H8zM7 11l1.5 1.5L11 10m3 2h3M7 17h10',
  usage:'M3 3v18h18M7 16v-5m5 5V5m5 11V8', initializer:'M4 11h16v9H4zM8 11V7a4 4 0 1 1 8 0v4',
  settings:'M3 6h4m4 0h10M3 18h4m4 0h10M3 12h10m4 0h4M7 4h4v4H7zM13 10h4v4h-4zM7 16h4v4H7z',
  manager:'M12 3l4 6 6-3-3 11H5L2 6l6 3zM6 21h12',
  developer:'M7 7l-5 5 5 5M17 7l5 5-5 5M14 4l-4 16',
  web:'M3 4h18v16H3zM3 9h18M8 9v11',
  api:'M3 4h18v6H3zM3 14h18v6H3zM7 7h1M7 17h1',
  qa:'M8 3h8M10 3v6L4 19q-1 2 2 2h12q3 0 2-2L14 9V3M8 14h8',
  reviewer:'M12 2l8 4v6q0 6-8 10-8-4-8-10V6zM8 12l3 3 5-6',
  environment:'M3 4h18v16H3zM7 9l3 3-3 3M13 15h4',
  plus:'M5 12h14M12 5v14', close:'M6 6l12 12M18 6 6 18', stop:'M5 5h14v14H5z',
  pulse:'M2 12h5l3-9 4 18 3-9h5', down:'M12 3v12M7 10l5 5 5-5M4 16v5h16v-5',
  up:'M12 16V3M7 8l5-5 5 5M4 16v5h16v-5', check:'M5 12l4 5L19 6',
  arrow:'M9 6l6 6-6 6', refresh:'M20 9a9 9 0 1 0 0 7M20 3v6h-6',
  token:'M20 12a8 8 0 1 1-16 0 8 8 0 1 1 16 0M12 8l3 4-3 4-3-4z',
  git:'M6 2v14M6 16a3 3 0 1 0 .01 0M18 8a3 3 0 1 0-.01 0M18 8q0 7-11 8',
  edit:'M16 4l4 4-12 12H4v-4zM13 7l4 4', copy:'M9 9h12v12H9zM15 5V3H3v12h2',
  folder:'M3 6q0-2 2-2h5l3 3h8v13H3z', bell:'M5 18h14l-2-5V9a5 5 0 0 0-10 0v4zM11 21h2',
  flow:'M3 9h6v6H3zM15 3h6v6h-6zM15 15h6v6h-6zM9 12h3M15 6h-3v12h3',
  plugins:'M4 4h5a3 3 0 1 1 6 0h5v5a3 3 0 1 1 0 6v5h-5a3 3 0 1 0-6 0H4v-5a3 3 0 1 0 0-6z',
  time:'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0M12 6v6l4 2',
  monitor:'M2 4h20v13H2zM8 21h8M12 17v4'
}
function icon(name, size = 18) {
  return `<svg aria-hidden="true" width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-linecap="round" stroke-linejoin="round" stroke-width="1.8"><path d="${paths[name]}"/></svg>`
}
const badge = s => `<span class="badge ${s}"><i></i>${statuses[s]}</span>`
const testDesigner = a => a.role==='developer' && (a.id==='qa' || a.testDesigner===true)
const avatar = a => {
  const symbol = testDesigner(a) ? 'qa' : a.role==='verification' ? 'check' : ['api','web'].includes(a.id) ? a.id : a.role
  return `<span class="avatar ${a.role} ${symbol==='qa' ? 'test' : symbol==='api' ? 'service' : ''}">${icon(symbol,20)}</span>`
}
const button = (action, text, symbol, cls = '', disabled = false) => `<button type="button" class="${cls}" data-do="${action}" ${disabled?'disabled':''}>${symbol?icon(symbol,16):''}${text}</button>`
function info(message) {
  if (dialog.open) {
    let note=dialog.querySelector('[role=alert]')
    if (!note) {
      note=document.createElement('p')
      note.setAttribute('role','alert')
      note.className='alert'
      dialog.querySelector('footer').before(note)
    }
    note.textContent=message
    return
  }
  clearTimeout(flashTimer)
  $('toast').textContent = message
  $('toast').hidden = false
  flashTimer = setTimeout(() => $('toast').hidden = true, 3800)
}
async function api(path, data = {}) {
  const res = await fetch('/' + path, {method:'POST', headers:{'X-Deck':key, 'Content-Type':'application/json'}, body:JSON.stringify(data)})
  if (res.status === 403) throw Error('会话已失效，请重新打开应用')
  const value = await res.json()
  if (!res.ok) throw Error(value.error)
  return value
}
function usage(steps) {
  const total = steps.reduce((n,s) => n+s.tokens, 0)
  const missing = steps.some(s => s.partial || (s.attempted && !s.metered && !['queued','running'].includes(s.status)))
  return {total, text:missing && !total?'未上报':count(total) + (missing?' + ?':'')}
}
function elapsed(run) {
  const seconds = Math.floor(((run.ended ? Date.parse(run.ended) : Date.now()) - Date.parse(run.started))/1000)
  return [Math.floor(seconds/3600), Math.floor(seconds/60)%60, seconds%60].map(x => String(x).padStart(2,'0')).join(':')
}
function duration(run) {
  return run.status==='running' ? `<time data-running>${elapsed(run)}</time>` : elapsed(run)
}
function recent(a) {
  return state.current?.repo===state.project ? state.current.steps.filter(s => s.id === a.id) : []
}
function status(a) {
  if (!a.enabled) return 'off'
  if (a.role==='initializer') return state.setup.status==='running' && !state.setup.automatic?'running':'idle'
  return state.current?.status==='running' ? (recent(a).at(-1)?.status || 'idle') : 'idle'
}
function sidebar() {
  const {team, env} = state
  const roster=[...team.agents,team.initializer]
  return `<div class="brand"><span>${icon('logo',25)}</span>Agent Producer</div>
    <nav>${Object.entries(pages).map(([id,title])=>button('nav:'+id,title,id,view===id?'chosen':'')).join('')}${pluginNav()}</nav>
    <div class="roster"><div class="label">我的团队 <small>${roster.length}</small>${button('new','＋',null,'quiet',state.busy)}</div>
    <div class="people">${roster.map(a=>`<button title="编辑或重命名 · ${esc(a.name)}" data-do="agent:${a.id}">${avatar(a)}<span class="truncate">${esc(a.name)}</span><i class="dot ${status(a)}"></i></button>`).join('')}</div></div>
    <button class="connection" title="${esc(state.project||'选择项目文件夹')}" data-do="nav:settings">${icon('monitor',20)}<span class="grow">本地工作区<small class="truncate">${esc(projectName() || '未选择项目')}</small><small><i class="dot ${env.ready?'done':'queued'}"></i>${env.checking?'正在连接 Codex':env.ready?'Codex 已连接':env.sandbox?'Codex 未登录':'Codex 未连接'}</small></span>${icon('arrow',15)}</button>`
}
function memberCard(a) {
  const steps = recent(a), step = steps.at(-1)
  return `<button data-do="agent:${a.id}" class="node ${status(a)}">
    <div class="row">${avatar(a)}<div class="grow"><strong class="truncate">${esc(a.name)}</strong><small class="truncate">${esc((state.busy && step?.model) || serviceLabel(a))}</small></div></div>
    <div class="row meta">${badge(status(a))}<span>${usage(steps).text} tokens</span></div></button>`
}
function verificationCard() {
  const run=state.current?.repo===state.project?state.current:null
  const step=run?.steps.filter(s=>s.phase==='verify' && (!run.round || s.round===run.round)).at(-1)
  const check=run && verificationState(run)
  const mode=checkModeLabel(state.team)
  return `<div class="node local-check ${step?.status==='running'?'running':''}">
    <div class="row">${avatar({role:'verification'})}<div class="grow"><strong class="truncate">本机测试</strong><small class="truncate">${mode}</small></div></div>
    <div class="row meta">${check?checkBadge(check):badge(step?.status||'idle')}<span>0 tokens</span></div></div>`
}
function graph() {
  const enabled = state.team.agents.filter(a=>a.enabled)
  return `<section class="panel"><div class="panelhead"><h2>${icon('flow')}协作流程</h2>${button('nav:team','管理成员','settings','quiet')}</div>
    <div class="graph">${['environment','manager','developer','verification','reviewer'].map((role,i)=>{
      const members = enabled.filter(a=>a.role===role)
      return `<div class="column"><div class="colname"><span>0${i+1}</span>${['环境检查','任务分配',state.team.sharedWorkspace?'接力开发':state.performance.low?'顺序开发':'并行开发','整合验收','独立审核'][i]}</div>
        <div class="nodes">${role==='verification'?`<div class="link">${verificationCard()}</div>`:members.map(a=>`<div class="link">${memberCard(a)}</div>`).join('')}</div></div>`
    }).join('')}</div>
    <div class="note">${icon('git',16)}开发和测试设计可独立进行。集成后先验收，再由审核员和总管复核同一版代码。</div></section>`
}
function metrics(run) {
  const steps = run?.steps || []
  const members = [...state.team.agents,state.team.initializer].filter(a=>a.enabled).length
  const items = [
    ['team','可用成员',members,'人'],
    ['pulse','正在执行',state.setup.status==='running' && !state.setup.automatic?1:steps.filter(s=>s.status==='running' && s.role!=='verification').length,'个 Agent'],
    ['token','累计用量',count(state.usage.all.total.tokens),'Tokens'],
    ['time','运行时长',run ? duration(run) : '00:00:00','']
  ]
  return `<div class="metrics">${items.map(([symbol,label,value,unit])=>`<div><small>${icon(symbol,16)}${label}</small><b>${value}</b> <em>${unit}</em></div>`).join('')}</div>`
}
function activity(run) {
  const events = run?.log || [
    {actor:'本地环境', text:state.env.checking?'正在检查 Git 和 Codex':state.env.ready?'Git 与 Codex 连接正常':state.env.error},
    {actor:'协作台', text:'已载入团队配置，等待新任务'}
  ]
  const steps = run?.steps || []
  const ids = [...new Set(steps.map(s=>s.id))]
  const rows = steps.length ? ids.map(id=>steps.find(s=>s.id===id)) : state.team.agents.filter(a=>a.enabled)
  return `<div class="split"><section class="panel"><div class="panelhead"><h2>${icon('pulse')}运行动态</h2><small>最近 ${events.length} 条</small></div>
    <div class="feed">${events.map(e=>`<div><time>${e.time||'就绪'}</time><span><b>${esc(e.actor)}</b>${esc(e.text)}</span></div>`).join('')}</div></section>
    <section class="panel"><div class="panelhead"><h2>${icon('token')}Token 用量</h2><small>本次任务</small></div>
    <div class="usage">${rows.map(a=>{
      const u = usage(steps.filter(s=>s.id===a.id))
      return `<div class="row">${avatar(a)}<span class="truncate">${esc(a.name)}</span><progress max="${a.budget || Math.max(1,run?.Tokens||0)}" value="${u.total}"></progress><span>${u.text}${a.budget?' / '+count(a.budget):''}</span></div>`
    }).join('')}</div></section></div>`
}

function teamPage() {
  return `<div class="cards">${[...state.team.agents,state.team.initializer].map(a=>`<section class="panel person">
    <div class="row">${avatar(a)}<div class="grow"><h2 class="truncate">${esc(a.name)}</h2><small>${testDesigner(a)?'开发 · 测试设计':roles[a.role]}</small></div>${badge(status(a))}</div>
    <p>${esc(a.rules)}</p><div class="tags"><span class="truncate">${source(a.provider).name} · ${esc(serviceLabel(a))}</span><span>${a.budget?count(a.budget)+' tokens':'不限用量'}</span></div>
    <footer>${button('agent:'+a.id,'编辑规则','edit','quiet')}${a.role==='developer'?button('clone:'+a.id,'复制','copy','quiet',state.busy):''}</footer></section>`).join('')}</div>`
}
function memoryPanel() {
  const {mode,low,physicalMiB,parallel}=state.performance
  const total=physicalMiB?`系统识别 ${Number((physicalMiB/1024).toFixed(1))} GB 内存`:'未能读取内存容量，可手动选择'
  const options={auto:'自动',low:'节省内存',standard:'标准'}
  return `<section class="panel box memory-box" id="memory-panel">
    <div class="row"><h2>${icon('monitor')}内存模式</h2><span class="memory-status">${low?'节省内存 · 逐个执行':'标准 · 最多并行 '+parallel+' 人'}</span></div>
    <p>${total}。自动模式在 8 GB 及以下启用节省内存。</p>
    <div class="tabs" role="group" aria-label="内存模式">${Object.entries(options).map(([id,label])=>
      `<button type="button" class="${id===mode?'tab-active':''}" data-do="memory:${id}" aria-pressed="${id===mode}" ${state.busy?'disabled':''}>${label}</button>`).join('')}</div>
    <small>${low?'开发和只读分工每次执行 1 人。开启节省内存的窗口共用一个任务队列。':'按团队设置执行。节省内存模式会减少并发和页面刷新。'}设置仅保存在此工作区。${state.busy?'任务结束后可切换。':''}</small>
  </section>`
}
function diskSize(bytes) {
  if(bytes<1048576) return bytes ? Math.ceil(bytes/1024)+' KiB' : '0 B'
  return bytes >= 1073741824 ? (bytes/1073741824).toFixed(2)+' GiB' : (bytes/1048576).toFixed(1)+' MiB'
}
function storagePanel() {
  const {storage:s,busy}=state
  return `<section class="panel box storage-box">
    <div class="row"><h2>${icon('folder')}存储与清理</h2>
    <div class="row actions">${button('storage-scan','扫描工作树','git','',busy||!state.project)}
    ${s?button('storage-edit','更改设置','settings','',busy):''}</div></div>
    <div class="storage-place"><div><small>数据目录</small><strong>${esc(s?.root||state.home)}</strong></div>
    <span>${s?.options.automatic?'任务后自动清理':'手动清理'}</span></div>
    <small>项目共用 SDK 和包缓存。各工作树独立安装依赖，任务记录、回复和补丁单独保存。</small>
    ${s?.options.pending?`<p>重启后迁移至 ${esc(s.options.pending)}。请退出所有桌面窗口和浏览器版托盘程序，再重新启动。</p>`:''}
    ${s?.options.error?`<p class="alert">${esc(s.options.error)}</p>`:''}</section>`
}
function storageEditor() {
  const s=state.storage
  modal('存储设置',`<label>本机数据目录<div class="repo-input"><input name="path" required value="${esc(s.options.pending||s.root)}">${button('storage-browse','选择文件夹','folder')}</div></label>
    <small>请选择本机专用空文件夹。关闭全部窗口和托盘程序后，下次启动会复制配置、任务记录、回复、补丁及共享缓存。旧工作树留在原位置，可单独清理。Codex 自身的会话目录不受影响。</small>
    <label class="disk-check"><input type="checkbox" name="automatic" ${s.options.automatic?'checked':''}>任务结束后自动清理</label>
    <small>保存记录后清理可重建的 pnpm 依赖和 .NET 编译产物，并移除干净的开发工作树。始终保留结果工作树及未提交代码。</small>`,submit('保存设置'),'storage-form')
}
async function storageScan(data) {
  const repo=state.project
  modal('工作树清理',`<p>${data?'正在重新核对并清理所选目录…':'正在核对本项目的任务记录、Git 状态和占用空间…'}</p>`,button('cancel','收起'),'storage-loading')
  const active=$('storage-loading')
  const result=await api(data?'storage-clean':'storage-scan',{repo,...data})
  if(!dialog.open || $('storage-loading')!==active || state.project!==repo) return
  const rows=result.entries
  const sum=rows.reduce((n,x)=>n+x.bytes,0)
  modal('工作树清理',`
    <div class="storage-place"><strong>${rows.length} 个工作树 · ${diskSize(sum)}</strong><span id="disk-total"></span></div>
    ${data?`<p>复查完成，已移除 ${result.removed} 个工作树。其余目录按最新 Git 状态保留。</p>`:''}
    ${result.issues.length?`<p class="alert">${esc(result.issues.join(' · '))}</p>`:''}
    <small>只扫描当前项目中已结束的任务，包含旧版本。保留历史、补丁和有改动的代码。勾选后只清理可重建依赖与编译产物。</small>
    ${rows.length?`<label class="disk-check"><input type="checkbox" id="disk-trees">同时移除干净工作树（保留分支）</label>
    <div class="disk-list">${rows.map(x=>`<label class="disk-item"><input type="checkbox" name="key" value="${x.key}" data-cache="${x.generated}" data-tree="${x.removable?x.bytes:x.generated}">
      <span><b>${esc(x.id.slice(0,8))} · ${esc(x.id.slice(9,11))}:${esc(x.id.slice(11,13))} · ${esc(x.name)}</b>
      <small>${esc(x.note)} · 缓存 ${diskSize(x.generated)}</small><small title="${esc(x.path)}">${esc(x.path.length>62?x.path.slice(0,25)+'…'+x.path.slice(-36):x.path)}</small></span><strong>${diskSize(x.bytes)}</strong></label>`).join('')}</div>`:'<p>没有找到本项目的已结束工作树。</p>'}`,
    button('cancel','关闭')+(rows.length?button('disk-all','全选可清理项')+'<button class="primary" id="disk-submit">清理所选</button>':''),'disk-form')
  $('disk-form').onchange=diskTotal
  diskTotal()
}
function diskTotal() {
  let total=0
  for (const input of $('disk-form').querySelectorAll('[name=key]')) {
    const bytes=Number($('disk-trees').checked?input.dataset.tree:input.dataset.cache)
    input.disabled=!bytes
    if(!bytes) input.checked=false
    if(input.checked) total+=bytes
  }
  $('disk-total').textContent='预计释放 '+diskSize(total)
  if($('disk-submit')) $('disk-submit').disabled=!total
}
function checkModeLabel(team) {
  return team.checkMode==='critical'?(team.allowNonBlocking?'必须运行 critical':'必须通过 critical'):'自动识别 critical'
}
function skillPanel() {
  const {pinned,busy,skill}=state
  const status = skill ? esc(skill.name)+(skill.enabled?' · 已启用':' · 已停用') : '当前使用原团队'
  return `<section class="panel box"><h2>${icon('team')}项目技能包</h2>
    <p>${pinned?status:'从项目快捷方式打开 AP，即可为该项目导入技能包。'}</p>
    <small>技能包定义角色与规则。模型、密钥和验收策略由本机管理。停用后恢复原团队。</small>
    ${pinned?`<div class="row actions">${button('skill-import','导入技能包','up','',busy)}
      ${skill?button('skill-toggle',skill.enabled?'停用技能包':'启用技能包',null,'',busy):''}
      <input type="file" id="skill-file" accept=".json" hidden></div>`:''}</section>`
}
async function previewSkill(pack) {
  const {name,team}=await api('skill-preview',pack)
  modal('导入项目技能包',`<p><strong>${esc(name)}</strong> · ${team.agents.length} 名成员 · 共享工作树</p>
    <small>请核对所有规则，只导入可信来源。此次仅配置当前项目，保留原团队和本地连接。导入后可在「Agent 管理」调整模型与规则。</small>
    ${state.skill?'<p>将替换已安装的技能包及其成员设置。需要保留时，请先启用旧包并导出配置。</p>':''}
    <div class="skill-members">${team.agents.map(a=>`<section><strong>${esc(a.name)}</strong> · ${roles[a.role]}${a.enabled?'':' · 已停用'}<small>${esc(a.rules)}</small></section>`).join('')}</div>`,
    submit('确认导入'),'skill-preview')
  $('skill-preview').onsubmit=async e=>{
    e.preventDefault()
    await api('skill-install',pack)
    dialog.close()
    await sync(true)
    info('项目技能包已启用')
  }
}
function settings() {
  const {env,team,busy}=state
  return `${projectPanel()}${storagePanel()}${memoryPanel()}${scanPanel()}${setupPanel()}<section class="panel box"><div class="row"><h2>${icon('monitor')}本机环境</h2>${button('probe','重新检查','refresh','',env.checking)}</div>
    <p>${esc(env.git||'正在检查 Git')}　·　${env.ready?'Codex 已连接　·　'+env.models.length+' 个可选模型　·　只读与工作区可写沙箱可用':env.checking?'正在检查 Codex':esc(env.error)}</p>
    <small>安装 Git for Windows 和 Codex CLI，运行 codex login 完成登录。仅对可信仓库启动任务。</small>
    <small>数据目录　${esc(state.home)}</small></section>
    ${skillPanel()}${pluginPanel()}
    <section class="panel box"><h2>${icon('settings')}协作流程与用量限制</h2>
    <form id="limits"><fieldset ${busy?'disabled':''}><div class="fields">${[['parallel',state.performance.low?'标准模式并行数':'开发并行数',1,12],['spacing','最小启动间隔（秒）',0,600],['timeout','单轮超时（分钟）',1,240]].map(([k,label,min,max])=>`<label>${label}<input name="${k}" required type="number" min="${min}" max="${max}" value="${team[k]}"></label>`).join('')}</div>
    <div class="fields">
      <label>整合验收<select name="checkMode"><option value="auto">自动识别</option><option value="critical" ${team.checkMode==='critical'?'selected':''}>必须运行 critical</option></select></label>
      <label>最多开发轮数（含首轮）<input name="maxRounds" required type="number" min="1" max="5" value="${team.maxRounds??1}"></label>
      <label>单次任务 Token 总预算<input name="totalBudget" required type="number" min="0" max="100000000" value="${team.totalBudget??0}"></label>
    </div>
    <label class="inline"><input type="checkbox" name="sharedWorkspace" ${team.sharedWorkspace?'checked':''}>共享任务工作树，依次接力开发</label>
    <small>每个任务仍与原项目隔离。开启后，成员按团队顺序接手前一人的改动，测试设计成员最后执行。并行数仍适用于只读分工。</small>
    <small>仅对可信项目启用开发。已初始化且支持 critical 的项目获授权后，将在本机运行整合测试。自动模式未识别测试时，由审核员只读验收并标明缺少自动测试。强制模式下缺少测试会阻止发布。</small>
    <label class="inline" for="publish-policy"><input id="publish-policy" name="allowNonBlocking" type="checkbox" aria-describedby="publish-help" ${team.allowNonBlocking?'checked':''}>无 P1 时允许推送并评论</label>
    <small id="publish-help">仅对开启自动发布的任务生效。优先返修，双审完成后如仅剩 P2、P3，可推送并在 PR 评论中列出未完成项。P0、P1、未分级问题、环境阻断或原因不明的测试失败仍会阻止发布。</small>
    <small>默认只开发 1 轮。设置 2 至 5 轮后，审核未通过且责任人明确时可自动返工，可能增加用量。达到轮数后仍可手动继续。</small>
    <small>总预算为 0 表示不限，成员预算可在「Agent 管理」设置。用量按上报统计，并行调用可能超额。启动间隔不限制模型内部请求。</small>
    <button class="primary">保存限制</button></fieldset></form></section>
    <section class="panel box"><h2>${icon('copy')}换机迁移</h2><p>将 EXE 和导出的团队配置复制到新电脑，登录后在此导入。</p>
    <small>导出包含成员、服务商选择、指定模型、规则和限制。API 密钥、服务地址、服务商默认模型、项目目录和记录留在本机。请勿将密钥写入规则。</small>
    <div class="row actions">${button('export','导出配置','down')}${button('import','导入配置','up','',busy)}<input type="file" accept=".json" id="file" hidden></div></section>`
}
function render() {
  const {env, busy, warning} = state
  if(activePlugin && !pluginCurrent(activePlugin)) releasePlugin()
  if(view==='plugin' && !activePlugin) view='settings'
  $('main').classList.toggle('showing-plugin',view==='plugin')
  const current=state.current?.repo===state.project ? state.current : null
  if ($('launch')) refreshLaunch()
  if ($('reply-form')) updateLiveReply()
  const opened = [...document.querySelectorAll('main details[open]')].map(el=>el.id)
  const scroll = document.querySelector('.feed')?.scrollTop
  const sideScroll = document.querySelector('.people')?.scrollTop
  const navScroll = document.querySelector('#sidebar nav')?.scrollTop
  const btn = view==='usage' ? button('nav:settings','用量限制','settings') : view==='team' ? button('new','新建子 Agent','plus','primary',busy) :
    state.managing ? button('wait','正在整理工作树','refresh','',true) : busy ? button('stop',state.setup.status==='running'?(state.setup.automatic?'停止安装':'停止初始化'):'停止任务','stop','danger') : button('task','新建任务','plus','primary')
  const focused=document.activeElement?.dataset?.do
  $('sidebar').innerHTML=sidebar()
  if(navScroll) document.querySelector('#sidebar nav').scrollTop=navScroll
  if(view==='plugin') return renderPlugin(activePlugin)
  $('main').innerHTML=view==='plugins'?pluginCenter():`<header><div><h1>${pages[view]}</h1><small>${{
    dashboard:(state.project?'查看团队分工、实时进度和用量':'选择本地项目，开始团队协作')+(state.performance.low?' · 节省内存':''),team:'编辑每位成员的模型、规则和预算',
    models:'管理服务连接、API 密钥和默认模型',history:'管理草稿、跟踪执行进度，查看最近 30 次任务的交付结果',usage:state.pinned?'该项目窗口的任务、初始化和模型连接测试':'统计当前窗口用量，也可汇总各项目窗口',settings:'管理本机连接、并发限制和团队配置'
  }[view]}</small></div><div class="row actions">
    ${view==='dashboard'?`<span class="live"><i class="dot ${offline?'failed':'done'}"></i>${offline?'连接断开':'实时同步'}</span>`:''}${!busy&&['dashboard','history'].includes(view)?button('lead','交给主控','chat','lead-open'):''}${btn}</div></header>
    ${warning?`<p class="alert">${esc(warning)}</p>`:''}
    ${!env.checking && !env.sandbox && view==='dashboard'?`<div class="alert">${esc(env.error)}${button('nav:settings','检查环境','arrow','quiet')}</div>`:''}
    ${view==='dashboard'?projectSummary()+setupPanel(true)+metrics(current)+(current?report(current):'')+graph()+activity(current):
      view==='team'?teamPage():view==='models'?modelCenter():view==='history'?historyPage():view==='usage'?usagePage():settings()}`
  if (focused && !dialog.open) document.querySelector('[data-do="'+CSS.escape(focused)+'"]')?.focus({preventScroll:true})
  opened.forEach(id=>{if($(id)) $(id).open=true})
  if (scroll && document.querySelector('.feed')) document.querySelector('.feed').scrollTop=scroll
  if (sideScroll && document.querySelector('.people')) document.querySelector('.people').scrollTop=sideScroll
}
function modal(title,content,footer,form) {
  $('toast').hidden=true
  dialog.onclose=()=>{if(!dialog.open) dialog.replaceChildren()}
  dialog.innerHTML=`<form id="${form}"><div class="row"><h2>${title}</h2>${button('cancel','关闭','close','quiet')}</div>
    ${content}<footer>${footer}</footer></form>`
  dialog.showModal()
}
const submit = label => button('cancel','取消')+`<button class="primary">${label}</button>`
function edit(agent, clone=false) {
  const a = agent ? {...agent} : {name:'', role:'developer', rules:'', enabled:true, budget:0, model:''}
  if (!agent || clone) {
    a.id = 'dev-' + crypto.randomUUID().slice(0,8)
    if (clone) {
      a.name = a.name.slice(0,35) + ' 副本'
      a.testDesigner = testDesigner(agent)
    }
  }
  const dev = a.role==='developer'
  const remove = dev && agent && !clone ? button('remove:'+a.id,'删除成员',null,'remove',state.busy) : ''
  modal(!agent || clone?'新建子 Agent':'编辑成员', `<fieldset ${state.busy?'disabled':''}>
    <div class="fields"><label>成员名称<input required maxlength="40" name="name" placeholder="例如 · 接口测试" value="${esc(a.name)}"></label>
    <label>角色<input disabled value="${roles[a.role]} · ${dev?'工作区可写':'只读'}"></label></div>
    ${memberModel(a)}
    <label>每次任务 Token 预算<input type="number" required name="budget" min="0" max="100000000" value="${a.budget}"></label>
    <small>0 表示不限。用量按回报累计，达到预算时停止任务，最后一批可能超额。</small>
    <label>独立规则<textarea required name="rules" maxlength="6000" rows="5" placeholder="描述职责、文件范围和验收要求…">${esc(a.rules)}</textarea></label>
    ${dev?`<label class="inline"><input type="checkbox" name="testDesigner" ${testDesigner(a)?'checked':''} ${a.id==='qa'?'disabled':''}>负责测试设计</label>
    <small>${a.id==='qa'?'内置测试成员固定负责此项。':''}开发时编写回归用例，集成后统一验收。</small>
    <label class="inline"><input type="checkbox" name="enabled" ${a.enabled?'checked':''}>启用此成员</label>`:''}
    </fieldset>${state.busy?'<small>任务执行期间只读</small>':''}`, remove+(state.busy?'':submit('保存成员')), 'member')
  $('member').elements.provider.onchange=e=>{
    const p=source(e.target.value)
    const model=$('member').elements.model
    model.placeholder=p.model
    model.value=''
    $('models').innerHTML=optionsFor(p)
    $('member-model-hint').textContent=modelHint(p)
  }
  $('member').onsubmit = async e=>{
    e.preventDefault()
    const data = new FormData(e.target)
    const updated = {...a,name:data.get('name').trim(),rules:data.get('rules').trim(),provider:data.get('provider'),model:data.get('model').trim(),
      budget:Number(data.get('budget')),enabled:!dev||data.has('enabled')}
    if(dev) updated.testDesigner = a.id==='qa' || data.has('testDesigner')
    if(a.role==='initializer') return save({...state.team,initializer:updated})
    const agents = [...state.team.agents]
    if (!agent || clone) agents.push(updated)
    else agents[agents.findIndex(m=>m.id===a.id)]=updated
    await save({...state.team,agents})
  }
}
async function save(team) {
  await api('config',team)
  dialog.close()
  await sync(true)
  info('配置已保存')
}
document.addEventListener('click', async e=>{
  const action=e.target.closest('[data-do]')?.dataset.do
  if(!action) return
  const [cmd,id]=action.split(':')
  const a=[...state.team.agents,state.team.initializer].find(x=>x.id===id)
  switch(cmd) {
    case 'nav':
      dialog.close()
      selected=null
      view=id==='environment'?'settings':id
      render()
      if(id==='environment' && state.project) document.querySelector('.scan').scrollIntoView()
      else window.scrollTo(0,0)
      break
    case 'new': edit(); break
    case 'provider': providerEditor(id); break
    case 'test': await connectionTest(id); break
    case 'forget':
      if(confirm('清除 '+source(id).name+' 的密钥并重置本机连接？使用它的成员需重新配置。')){
        await api('forget-provider',{id})
        dialog.close()
        await sync(true)
        info('连接配置已清除')
      }
      break
    case 'storage-edit': storageEditor(); break
    case 'storage-browse': {
      const input=$('storage-form').elements.path
      const {path}=await api('storage-browse')
      if(path) input.value=path
      break
    }
    case 'storage-scan': await storageScan(); break
    case 'disk-all':
      for(const el of $('disk-form').querySelectorAll('[name=key]:enabled')) el.checked=true
      diskTotal()
      break
    case 'browse': {
      const input=$('project-form').elements.repo
      const {repo}=await api('browse')
      if(repo) input.value=repo
      break
    }
    case 'verify': await api('scan'); await sync(true); break
    case 'project': projectEditor(); break
    case 'setup-agent': edit(state.team.initializer); break
    case 'install-environment': confirmInstall(); break
    case 'setup': confirmSetup(); break
    case 'repair': confirmSetup(true); break
    case 'switch': {
      const {task,reader,repo,id,autoPublish,targetPr}=$('launch').elements
      dialog.close()
      projectEditor(true,task.value,reader.value,{repo:repo.value,id:id.value,publish:autoPublish.checked,targetPr:targetPr.value})
      break
    }
    case 'agent': edit(a); break
    case 'clone': edit(a,true); break
    case 'remove':
      if(confirm('确定删除「'+a.name+'」？')) await save({...state.team,agents:state.team.agents.filter(m=>m.id!==id)})
      break
    case 'cancel': dialog.close(); break
    case 'task': newTask(); break
    case 'retry-publish':
      await api('retry-publish',{id})
      selected=null
      view='dashboard'
      await sync(true)
      break
    case 'copy-pr': await navigator.clipboard.writeText((selected||state.current).pullRequest); info('PR 地址已复制'); break
    case 'copy-comment': {
      const url=commentLink(selected||state.current)
      if(url) { await navigator.clipboard.writeText(url); info('评论链接已复制') }
      break
    }
    case 'patch': await openPatch(id); break
    case 'refine': {
      const r=await api('continuation',{id})
      newTask(r.task,r.products?.length?'':r.reader||'','',r,'','',r.autoPublish!==false)
      break
    }
    case 'lead': newTask('','@lead'); break
    case 'reply': openStep(Number(id)); break
    case 'conversations': await projectSessions(); break
    case 'conversation': openConversation(id); break
    case 'profile-usage': await profileUsage(); break
    case 'memory':
      if(state.performance.mode===id || state.busy) break
      await api('performance',{mode:id})
      await sync(true)
      info('内存模式已更新')
      break
    case 'scope': meterScope=id; render(); break
    case 'filter': boardFilter=id; render(); break
    case 'resume': await openSaved(id,true); break
    case 'repeat': await openSaved(id,false); break
    case 'discard': if(confirm('删除这条任务草稿？')) { await api('discard',{id}); await sync(true) }; break
    case 'stop':
      if(state.setup.automatic && state.setup.status==='running') {
        if(confirm('停止安装环境？已下载的工具会保留。')) {await api('stop',{repo:state.project,automatic:true}); await sync(true)}
      } else if(confirm(state.setup.status==='running'?'停止本次初始化？已下载的工具会保留。':'停止当前任务？已有工作区将保留。')) {await api('stop'); await sync(true)}
      break
    case 'path': {
      const r=selected||state.current
      await navigator.clipboard.writeText(r.path||r.repo)
      info('工作区路径已复制')
      break
    }
    case 'record': selected=await api('history',{id}); view='history'; render(); window.scrollTo(0,0); break
    case 'back': selected=null; render(); break
    case 'probe': await api('check'); await sync(true); break
    case 'export': {
      const link=document.createElement('a')
      link.href=URL.createObjectURL(new Blob([JSON.stringify(state.team,null,2)],{type:'application/json'}))
      link.download='agent-producer.json'
      link.click()
      setTimeout(()=>URL.revokeObjectURL(link.href),1000)
      break
    }
    case 'import': $('file').click(); break
    case 'skill-import': $('skill-file').click(); break
    case 'plugin-import':
      if(pluginPending.size) return info('请等待插件操作结束')
      $('plugin-file').click(); break
    case 'plugin-open': await openPlugin(id); break
    case 'plugin-toggle':
      if(pluginPending.has(id)) return info('请等待插件操作结束')
      await api('plugin-toggle',{id}); await sync(true); break
    case 'plugin-subscribe': case 'plugin-auto': case 'plugin-refresh':
    case 'plugin-upgrade': case 'plugin-rollback': await managePlugin(cmd,id); break
    case 'skill-toggle': await api('skill-toggle'); await sync(true); break
  }
})
document.addEventListener('change', async e=>{
  if(e.target.id==='plugin-file'){
    const file=e.target.files[0]
    e.target.value=''
    if(file) await importPlugin(file)
    return
  }
  if(!['file','skill-file'].includes(e.target.id)) return
  const file=e.target.files[0]
  if(!file) return
  e.target.value=''
  if(e.target.id==='skill-file') {
    if(file.size>262144) throw Error('技能包超过 256 KB')
    return previewSkill(JSON.parse(await file.text()))
  }
  if(file.size>1048576) throw Error('配置文件超过 1 MB')
  const config=JSON.parse(await file.text())
  if(config?.version!==1 || !Array.isArray(config.agents)) throw Error('请选择 Agent Producer 或旧版 Agent Deck 导出的配置文件')
  if(confirm('将替换当前配置，共 '+config.agents.length+' 名成员。请只导入可信规则。')) await save(config)
})
document.addEventListener('submit',async e=>{
  e.preventDefault()
  const data=Object.fromEntries(new FormData(e.target))
  if(e.target.id==='storage-form') {
    await api('storage-save',{path:data.path,automatic:data.automatic==='on'})
    dialog.close()
    await sync(true)
    info(state.storage.options.pending?'已保存，请退出所有 Agent Producer 和旧版 Agent Deck 窗口后重启迁移':'存储设置已保存')
  } else if(e.target.id==='disk-form') {
    const keys=new FormData(e.target).getAll('key')
    const trees=$('disk-trees')?.checked
    if(keys.length && confirm('清理所选 '+keys.length+' 个工作树的可重建文件'+(trees?'，同时移除其中的干净工作树':'')+'？此操作无法撤销。')) await storageScan({keys,trees})
  } else if(e.target.id==='limits') {
    const {checkMode,allowNonBlocking,sharedWorkspace,...limits}=data
    await save({...state.team,checkMode,allowNonBlocking:allowNonBlocking==='on',sharedWorkspace:sharedWorkspace==='on',...Object.fromEntries(Object.entries(limits).map(([k,v])=>[k,Number(v)]))})
  } else if(e.target===$('launch')) {
    const draft=e.submitter?.value==='draft'
    data.reader=data.reader||''
    data.targetPr=Number(data.targetPr||0)
    const conflict=inheritedConflictScope(e.target)
    if(!draft && conflict && data.preferInherited==='on' && e.target.elements.preferInherited.dataset.selection===conflict)
      data.preferInherited=true
    else delete data.preferInherited
    if(!draft) data.trustChecks=data.trustChecks==='on'
    else delete data.trustChecks
    data.autoPublish=data.autoPublish==='on'
    data.allowDevelopment=data.reader==='@lead' && data.allowDevelopment==='on' && !draft
    if(!draft && $('launch-button').disabled) return
    if (e.target.dataset.submitting) return
    e.target.dataset.submitting='true'
    const scope=trustScope(e.target)
    try {
      await api(draft?'draft':'start',data)
      if(!draft) rememberChecks(scope,data.trustChecks)
    }
    finally { delete e.target.dataset.submitting }
    savedDraft=''
    selected=null
    boardFilter='all'
    dialog.close()
    view='history'
    window.scrollTo(0,0)
    await sync(true)
  }
})
window.addEventListener('unhandledrejection',e=>info(e.reason.message))
let sequence=0
async function sync(force=false) {
  const serial=++sequence
  clearTimeout(timer)
  try {
    const fresh=await api('state',{compact:true})
    if(serial!==sequence) return
    const prior=JSON.stringify(state)
    const changed=JSON.stringify(fresh)!==prior
    const restored=offline
    offline=false
    // A background check must not recreate unsaved settings or interrupt a plugin.
    const updatesOnly=changed&&!force&&!restored&&state?.pinned&&view!=='plugins'&&
      JSON.stringify(fresh.plugins)!==JSON.stringify(state.plugins)&&
      fresh.plugins?.length===state.plugins?.length&&fresh.plugins?.every((p,i)=>
        p.id===state.plugins[i].id&&p.enabled===state.plugins[i].enabled&&p.fingerprint===state.plugins[i].fingerprint)&&
      JSON.stringify({...fresh,plugins:state.plugins})===prior
    state=fresh
    if(updatesOnly){
      const center=document.querySelector('#sidebar [data-do="nav:plugins"]')
      if(center) center.innerHTML=icon('plugins',16)+'插件中心'+pluginCount()
    }else if(force || changed || restored) render()
    else if(fresh.current?.status==='running') {
      const value=elapsed(fresh.current)
      document.querySelectorAll('main time[data-running]').forEach(el=>{ if(el.textContent!==value) el.textContent=value })
    }
  } catch (e) {
    offline=true
    if(state) render()
    else $('main').textContent=e.message
    info('暂时无法同步 · '+e.message)
  } finally {
    if(serial===sequence) {
      const active=state?.busy||state?.env.checking||state?.scanning||state?.plugins?.some(p=>p.checking)
      const low=state?.performance.low
      if(!(low && document.hidden)) timer=setTimeout(sync,low?(active?1800:8000):(active?900:3500))
    }
  }
}
document.addEventListener('visibilitychange',()=>{
  if(!state?.performance.low) return
  if(document.hidden) clearTimeout(timer)
  else sync(true)
})
sync()
