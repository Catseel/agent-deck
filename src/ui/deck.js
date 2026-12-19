'use strict'
let meterScope='all', boardFilter='all'
const shortDate=t=>new Date(t).toLocaleString('zh-CN',{month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit'})
const projectName=()=>state.project?.split(/[\\/]/).filter(Boolean).at(-1)
function scanItems() {
  const items=state.scan?.items||[]
  if(!state.cacheVerified || state.setup.status!=='ready' || !state.setup.frontend) return items
  return items.map(x=>x.name==='前端依赖' && x.status==='warn'
    ? {...x,status:'info',detail:'隔离环境的 pnpm 缓存已就绪。主目录仍有部分项目未发现 node_modules。',action:'工作树会复用缓存。如需直接在主目录运行，请按项目说明安装依赖。'}
    : x)
}
const issues=()=>scanItems().filter(x=>['warn','missing'].includes(x.status))
function scanSummary() {
  if(!state.project) return '导入后自动检查开发工具和项目依赖'
  if(state.scanning) return '正在检查项目环境…'
  if(state.scanError) return '检查未完成 · '+state.scanError
  if(!state.scan) return '待检查'
  const summary=state.scan.manifests.length?'已识别 '+state.scan.manifests.length+' 份清单':'已检查 '+state.scan.items.length+' 项环境信息'
  return summary+' · '+(issues().length?issues().length+' 项需关注':state.scan.truncated?'部分文件未扫描':state.scan.items.some(x=>x.name==='依赖清单')?'未识别项目清单':'未发现明显缺项')
}
function projectSummary() {
  const added=!!state.project
  return `<section class="panel project-strip"><span class="folder-icon">${icon('folder',21)}</span>
    <div class="grow"><strong class="truncate" title="${esc(state.project)}">${esc(projectName()||'添加第一个项目')}</strong>
    <small class="truncate">${esc(scanSummary())}</small></div>
    ${added?button('nav:environment','环境详情','arrow','quiet'):button('project','选择文件夹','folder','select-folder')}
    </section>`
}
function installReason() {
  const {scan,project,setup}=state
  if(typeof setup.automatic!=='boolean') return '请更新 Agent Producer 后再使用一键安装。'
  if(state.scanning) return '正在扫描项目清单…'
  if(!project || !scan || state.scanError || scan.path!==project) return '请重新扫描当前项目，再安装环境。'
  if(!scan.git) return '请导入 Git 仓库根目录，支持 pnpm 和 .NET 10 项目。'
  if(!scan.manifests.some(f=>/^(frontend\/)?pnpm-lock\.yaml$|\.csproj$|\.slnx?$|^global\.json$/i.test(f)))
    return '未识别到支持的清单。需要根目录或 frontend 下的 pnpm-lock.yaml，或 .NET 10 项目。'
  if(state.busy || setup.status==='running') return '请等待当前任务结束后再安装。'
  return ''
}
function installPanel(compact=false) {
  const s=state.lastInstall||state.setup
  const active=s.automatic && s.status==='running'
  const retry=s.automatic && ['failed','stopped'].includes(s.status)
  const reason=installReason()
  const labels={running:'正在安装',ready:'安装完成',failed:'安装失败',stale:'需要更新',stopped:'安装已停止'}
  const status=s.status==='ready'?'done':active?'running':s.status==='failed'?'failed':'blocked'
  const title=s.automatic && labels[s.status]
  const tools=title?[s.sdk&&'.NET SDK '+s.sdk,s.node&&'Node '+s.node,s.pnpm&&'pnpm '+s.pnpm].filter(Boolean):[]
  return `<section class="install${compact?' panel':''}">
    <div class="row">
      <div class="grow" role="status">
        ${title?`<span class="badge ${status}"><i></i>${title}</span>`:'<strong>项目环境</strong>'}
        ${title && s.detail?`<small>${esc(s.detail)}</small>`:''}
        ${state.lastInstall?'<small>已保留上次就绪的环境，启动任务时会重新校验。</small>':''}
        ${tools.length?`<small>${esc(tools.join(' · '))}</small>`:''}
        ${!active?`<small>${esc(reason||'按项目清单准备 Node.js、pnpm、.NET 10 SDK 和依赖。复用本地缓存，不调用 AI。')}</small>`:''}
      </div>
      ${active?button('stop','停止安装','stop','danger'):button('install-environment',retry?'重试安装':'一键下载安装环境',retry?'refresh':'down',title && s.status==='ready'?'':'primary',!!reason)}
    </div>
    ${title && s.log?.length?`<details id="install-log"><summary>安装记录</summary>${s.log.map(x=>`<small>${esc(x)}</small>`).join('')}</details>`:''}
  </section>`
}
function confirmInstall() {
  const repo=state.project
  const reason=installReason()
  if(reason) return info(reason)
  modal('一键下载安装环境',`<p class="repo-name">${esc(repo)}</p>
    <div class="notice">按清单准备 Node.js、项目指定的 pnpm 与前端依赖、.NET 10 SDK 和 NuGet 包。优先复用缓存，不调用 AI，不修改系统 PATH。</div>
    <small>使用最新 origin/main，无 origin 时使用本地 main 或 HEAD。依赖在隔离目录准备，不改动主目录的 node_modules。</small>
    <small>数据目录</small><p class="repo-name">${esc(state.storage?.root||state.home)}</p>
    ${state.scan.manifests.some(f=>/^(frontend\/)?pnpm-lock\.yaml$/i.test(f))?`
      <label class="disk-check"><input type="checkbox" name="npmMirror">本次使用国内 npm 镜像</label>
      <small>默认沿用本机设置。若官方源连接失败，可选 registry.npmmirror.com。含私有包的项目请保持关闭。</small>`:''}
    <p class="alert">下载和还原会联网，可能执行仓库中的构建代码。请仅对你信任的仓库继续。</p>`,submit('信任并安装'),'install-form')
  const form=$('install-form')
  form.onsubmit=async e=>{
    e.preventDefault()
    if(form.dataset.submitting) return
    if(repo!==state.project) return info('当前项目已切换，请关闭后重新确认。')
    const reason=installReason()
    if(reason) return info(reason)
    form.dataset.submitting='true'
    const submit=form.querySelector('footer .primary')
    submit.disabled=true
    try {
      const data={repo,trusted:true}
      if(form.elements.npmMirror?.checked) data.npmMirror=true
      await api('install-environment',data)
      if(form.isConnected) dialog.close()
      await sync(true)
    } finally {
      delete form.dataset.submitting
      submit.disabled=false
    }
  }
}
function scanPanel() {
  if(!state.project) return ''
  const s=state.scan
  const labels={ok:['done','已找到'],warn:['blocked','需确认'],missing:['failed','缺少'],info:['idle','提示']}
  const order={missing:0,warn:1,ok:2,info:3}
  return `<section class="panel scan">
    <div class="panelhead"><h2>${icon('pulse')}环境检查</h2>${button('verify','重新扫描','refresh','quiet',state.scanning||state.setup.status==='running')}</div>
    <div class="scan-summary"><strong>${esc(scanSummary())}</strong>${s?`<small>${s.git?'Git 仓库':'普通文件夹'} · ${shortDate(s.checkedAt)}</small>`:''}</div>
    ${installPanel()}
    ${s?[...scanItems()].sort((a,b)=>order[a.status]-order[b.status]).map(x=>`<div class="scan-line">
      <span class="badge ${labels[x.status][0]}"><i></i>${labels[x.status][1]}</span>
      <div><strong>${esc(x.name)}</strong> <span>${esc(x.version)}</span><small>${esc(x.detail)}</small></div>
      <small class="suggest">${esc(x.action)}</small></div>`).join(''):''}
    ${s?.manifests.length?`<details id="manifest-list"><summary>查看识别到的清单（${s.manifests.length}）</summary><pre>${esc(s.manifests.join('\n'))}</pre></details>`:''}
    <div class="note">${icon('monitor',15)}重新扫描只读取项目和工具信息，不会自动安装、构建或测试。</div></section>`
}

function tabs(action,active,options) {
  return `<div class="tabs">${Object.entries(options).map(([value,label])=>button(action+':'+value,label,null,value===active?'tab-active':'')).join('')}</div>`
}
function usagePage() {
  const scopes={all:'当前窗口累计',today:'今天'}
  if(state.project) scopes.project='当前项目'
  if(!scopes[meterScope]) meterScope='all'
  const data=state.usage[meterScope], totals=data.total
  const labels={task:'任务执行',setup:'项目初始化',test:'连接测试'}
  const mem=[...state.team.agents,state.team.initializer]
  const metrics=[['token','总 Token',totals.tokens],['down','输入',totals.input],['up','输出',totals.output],['time','缓存输入',totals.cached]]
  const people=data.agents.map(x=>({...x,label:mem.find(a=>a.id===x.id)?.name || x.name}))
  const models=data.models.map(x=>({...x,label:x.model||'默认模型',sub:source(x.provider).name}))
  const table=(title,symbol,rows)=>`<section class="panel token-table">
    <div class="panelhead"><h2>${icon(symbol)}${title}</h2><small>${rows.length} 项</small></div>
    <div class="token-row headings"><span>${symbol==='team'?'成员':'模型'}</span><span>输入</span><span>输出</span><span>缓存输入</span><span>合计</span></div>
    ${rows.sort((a,b)=>b.stats.tokens-a.stats.tokens).map(x=>`<div class="token-row">
      <div class="grow"><strong class="truncate" title="${esc(x.label)}">${esc(x.label)}</strong>
      <small>${x.sub?esc(x.sub)+' · ':''}${x.stats.count} 轮${x.stats.missing?' · 含缺失记录':''}</small></div>
      ${['input','output','cached','tokens'].map(key=>`<span>${count(x.stats[key])}</span>`).join('')}</div>`).join('') ||
      '<div class="empty-line">暂无用量记录</div>'}</section>`
  return `<div class="row filter-row">${tabs('scope',meterScope,scopes)}<small>${meterScope==='project'?esc(projectName())+' · ':''}${data.tasks} 个任务 · ${totals.count} 轮调用</small></div>
    <div class="metrics token-metrics">${metrics.map(([i,k,n])=>`<div><small>${icon(i,16)}${k}</small><b>${count(n)}</b></div>`).join('')}</div>
    ${state.pinned?'':`<div class="panel row profile-total"><div class="grow"><strong>跨工作区汇总</strong><small>合计默认窗口和各项目快捷方式的用量</small></div>${button('profile-usage','查看总量','usage')}</div>`}
    <section class="panel charge-panel"><div class="panelhead"><h2>${icon('usage')}用量来源</h2><small>单位为 Token</small></div>
    <div class="breakdown">${Object.keys(labels).filter(k=>meterScope!=='project'||k!=='test').map(k=>{
      const value=data.categories.find(x=>x.kind===k)?.stats.tokens||0
      return `<div class="row"><span>${labels[k]}</span><progress max="${Math.max(totals.tokens,1)}" value="${value}"></progress><strong>${count(value)}</strong></div>`
    }).join('')}</div>
    <div class="note">${icon('token',16)}仅统计本机 Agent Producer 收到的用量。缓存已计入输入，按首次调用的本地日期归集。${meterScope==='project'?'连接测试不归属项目。':''}</div></section>
    ${totals.missing?`<p class="alert">${totals.missing} 轮调用的用量尚未完整上报。上方只累计已知值，实际用量可能更高。</p>`:''}
    ${table('按成员统计','team',people)}${table('按模型统计','models',models)}`
}

async function openSaved(id,isDraft) {
  const item=await api(isDraft?'read-draft':'history',{id})
  if(item.repo!==state.project) {
    if(state.busy) return info('当前任务结束后可切换项目')
    if(!confirm('这条任务属于另一个项目，切换到以下目录并检查环境？\n'+item.repo)) return
    await api('project',{repo:item.repo})
    await sync(true)
  }
  const prior=isDraft && item.parentId?await api('continuation',{id:item.parentId}):null
  newTask(item.task,item.reader,isDraft?id:'',prior,item.adjustment,item.inherited,item.autoPublish!==false,isDraft?item.targetPr:0)
}
function historyPage() {
  if (selected) return `<div class="row filter-row">${button('back','返回任务管理',null,'quiet')}${button('repeat:'+selected.id,'复用任务','copy','',state.busy)}</div>`+report(selected)+activity(selected)
  const run=state.current?.status==='running'?state.current:null
  let rows=boardFilter==='all'||boardFilter==='draft'?state.drafts.map(d=>`<div class="draft-row">
    <button class="record" data-do="resume:${d.id}"><span class="badge idle"><i></i>草稿</span>
    <span class="grow"><strong class="truncate">${esc(d.adjustment||d.task)}</strong><small class="truncate">${taskType(d)}${d.targetPr?' · PR #'+esc(d.targetPr):''} · ${esc(d.repo)}</small></span>
    <small>${shortDate(d.saved)}</small>${icon('edit',16)}</button>${button('discard:'+d.id,'删除',null,'quiet')}</div>`).join(''):''
  rows+=state.history.filter(r=>{
    const category=r.status==='done' && !r.publishedWithIssues?'done':'attention'
    return boardFilter==='all' || boardFilter===category
  }).map(r=>
    `<button class="record" data-do="record:${r.id}">${runBadge(r)}
    <span class="grow"><strong class="truncate">${esc(r.task)}</strong><small class="truncate">${taskType(r)}${r.targetPr?' · PR #'+esc(r.targetPr):''}${r.round?' · 第 '+esc(r.round)+' 轮':''} · ${esc(r.repo)}</small></span>
    <small>${shortDate(r.started)} · ${r.files?r.files+' 个文件 · ':''}${count(r.Tokens)} tokens</small>${icon('arrow',16)}</button>`).join('')
  return `${run?report(run):latestAnswer()}${sessionEntry()}<div class="row filter-row">
    ${tabs('filter',boardFilter,{all:'全部',draft:'草稿 '+state.drafts.length,done:'已完成',attention:'未完成'})}
    <small>${state.history.length} 条执行记录</small></div><section class="panel">${rows||
      `<div class="empty">${icon('history',34)}<h2>${boardFilter==='all'?'尚无任务':'此分类暂无任务'}</h2>
      <p>可以先保存草稿，或将任务交给整个团队或一位只读成员。</p>${button('task','新建任务','plus','primary',state.busy)}</div>`}</section>`
}

async function profileUsage() {
  modal(icon('usage')+'全部工作区用量','<div id="meter-result">正在汇总本机用量…</div>',
    button('profile-usage','重新汇总','refresh')+button('cancel','完成',null,'primary'),'meter-form')
  const panel=$('meter-result')
  try {
    const {total,profiles,incomplete}=await api('profile-usage')
    if(!panel.isConnected) return
    const labels={tokens:'总 Token',input:'输入',output:'输出',cached:'缓存输入'}
    panel.innerHTML=`<small>${count(profiles)} 个有记录的工作区 · ${count(total.count)} 轮调用</small>
      ${Object.keys(labels).map(k=>`<div class="row"><span>${labels[k]}</span><b>${count(total[k])}</b></div>`).join('')}
      <small>缓存已计入输入。只汇总 Agent Producer 在本机保存的用量。</small>
      ${incomplete||total.missing?'<p class="alert">部分记录未能读取或用量未完整上报，实际用量可能更高。</p>':''}`
  } catch(e) { if(panel.isConnected) panel.textContent=e.message }
}
