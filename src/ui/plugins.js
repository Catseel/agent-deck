'use strict'
const pluginCaps={storage:'本项目独立资料',tasks:'派工与审核结果',board:'本仓库的 Issue 与 PR',checks:'项目检查脚本',attachments:'本插件附件',copy:'复制到剪贴板'}
const pluginScope={load:'storage',save:'storage',task:'tasks',runs:'tasks',board:'board',check:'checks',attach:'attachments',download:'attachments',extract:'attachments',copy:'copy'}
let activePlugin=null
// Update controls run only in the pinned host, outside the plugin document.
const pluginPending=new Map()
function pluginCount(){
  const total=state.plugins.filter(p=>p.available&&!p.updateError).length
  return total?`<span class="update-count" aria-label="${total} 个插件可升级">${total}</span>`:''
}
function pluginVersion(p){
  const label=/^[a-f0-9]{10}$/.test(p.release)?'构建 '+p.release:'v'+p.release
  return `<code title="${esc(p.fingerprint)}">${esc(label)}</code>`
}
function pluginAdded(p,next){
  return next.capabilities.filter(c=>!p.capabilities.includes(c)).map(c=>pluginCaps[c])
}
function pluginDate(value){
  const d=new Date(value)
  if(!value||Number.isNaN(d.getTime())) return '尚未检查'
  return '上次检查 '+d.toLocaleString('zh-CN',{month:'numeric',day:'numeric',hour:'2-digit',minute:'2-digit'})
}
function pluginCard(p){
  const pending=pluginPending.get(p.id), checking=p.checking||pending==='plugin-refresh'
  const disabled=!!pending||checking, locked=disabled||state.busy
  const available=!p.updateError&&p.available
  const added=available?pluginAdded(p,available):[]
  const action=(cmd,label,symbol,cls='',blocked=locked)=>button('plugin-'+cmd+':'+p.id,label,symbol,cls,blocked)
  const source=p.source?`
    <div class="plugin-feed">
      <div class="grow">
        <div class="feed-title">${icon('git',16)}<strong>${esc(p.source)}</strong><code>main</code></div>
        <small aria-live="polite">${checking?'正在检查更新…':pluginDate(p.checkedAt)}${!checking&&p.checkedAt&&!p.updateError&&!available?' · 已是最新版本':''}</small>
      </div>
      <div class="plugin-controls">
        <button type="button" data-do="plugin-auto:${p.id}" class="plugin-auto" role="switch" aria-checked="${!!p.autoCheck}" ${disabled?'disabled':''}>
          <i aria-hidden="true"></i>自动检查</button>
        ${action('refresh',checking?'检查中…':'检查更新','refresh',checking?'checking':'',disabled)}
      </div>
    </div>
    ${p.updateError&&!checking?`<div class="plugin-error" role="status"><span>${esc(p.updateError)}</span>${action('subscribe','重新绑定',null,'quiet',disabled)}</div>`:''}`:`
    <div class="plugin-feed">
      <div class="grow"><strong>本地安装</strong><small>${esc(p.updateError||'绑定项目的 GitHub 仓库后可自动检查更新。')}</small></div>
      ${action('subscribe',pending?'正在连接…':'绑定更新源','git','',disabled)}
    </div>`
  return `<section class="panel plugin-card" id="plugin-card-${p.id}">
    <div class="plugin-head">
      <span class="plugin-icon">${icon('flow',23)}</span>
      <div class="grow">
        <h2>${esc(p.name)}<span class="badge ${p.enabled?'done':'off'}"><i></i>${p.enabled?'已启用':'已停用'}</span></h2>
        <small>${esc(p.id)}</small>
      </div>
      <div class="plugin-controls">
        ${p.enabled?action('open','打开','arrow','',!!pending):''}
        ${action('toggle',p.enabled?'停用':'启用',null,'quiet')}
      </div>
    </div>
    <p>${esc(p.description)}</p>
    <div class="plugin-version">
      <div>当前版本 ${pluginVersion(p)}</div>
      ${p.previous?`<div>上一版 ${pluginVersion(p.previous)}${action('rollback','回退版本',null,'quiet')}</div>`:''}
    </div>
    ${available?`<div class="plugin-offer">
      <div class="grow">
        <strong>可升级至 ${pluginVersion(available)}</strong>
        ${available.name!==p.name?`<small>新版名称　${esc(available.name)}</small>`:''}
        ${available.description!==p.description?`<small>${esc(available.description)}</small>`:''}
        <small>${added.length?'新增权限　'+added.join('、'):'升级保留项目资料、附件和启用状态。'}</small>
      </div>
      ${action('upgrade',pending==='plugin-upgrade'?'升级中…':added.length?'查看权限并升级':'一键升级','up','primary')}
    </div>`:''}
    ${source}
    <details id="plugin-perms-${p.id}"><summary>插件权限 · ${p.capabilities.length} 项</summary>
      <small>${p.capabilities.map(c=>pluginCaps[c]).join('、')||'仅展示页面'}</small>
    </details>
  </section>`
}
function pluginCenter(){
  const list=state.plugins
  return `<header><div><h1>插件中心</h1>
      <small>${esc(projectName())} · 已安装 ${list.length} 个插件</small></div>
    ${button('plugin-import','导入插件','up','primary',state.busy||pluginPending.size)}
    <input type="file" accept=".json" id="plugin-file" hidden></header>
    <div id="plugin-center">
      ${state.busy?'<p class="alert">AP 正在执行任务，结束后可以升级、回退或切换插件。</p>':''}
      ${list.length?list.map(pluginCard).join(''):`<section class="panel empty">${icon('flow',34)}
        <h2>还没有安装项目插件</h2><p>导入可信的 .applugin.json 文件，即可在侧栏打开项目工具。</p></section>`}
      ${list.length?'<small>项目窗口打开时，AP 每 6 小时自动检查一次，停用插件会暂停自动检查。升级由你确认，回退只切换插件版本。</small>':''}
    </div>`
}
function confirmPlugin(title,body,label,onConfirm){
  modal(title,body,submit(label),'plugin-confirm')
  const form=$('plugin-confirm')
  form.onsubmit=async e=>{
    e.preventDefault()
    dialog.close()
    await onConfirm()
  }
}
async function managePlugin(cmd,id){
  const p=state.plugins.find(row=>row.id===id)
  if(!p||!state.pinned||view!=='plugins'||activePlugin||pluginPending.has(id)) return
  const commit=async(data,message)=>{
    if(view!=='plugins'||activePlugin||pluginPending.has(id)) return
    pluginPending.set(id,cmd)
    render()
    try{
      await api(cmd,{id,...data})
      if(cmd==='plugin-subscribe'||(cmd==='plugin-auto'&&data.enabled)){
        pluginPending.set(id,'plugin-refresh')
        await sync(view==='plugins')
        await api('plugin-refresh',{id})
      }
    }finally{
      pluginPending.delete(id)
      await sync(view==='plugins')
    }
    if(message&&view==='plugins'&&!dialog.open) info(message)
  }
  if(cmd==='plugin-refresh') return commit({})
  if(cmd==='plugin-auto') return commit({enabled:!p.autoCheck})
  if(cmd==='plugin-subscribe'){
    pluginPending.set(id,cmd)
    render()
    let source
    try{({source}=await api('plugin-origin',{id}))}
    finally{
      pluginPending.delete(id)
      if(view==='plugins') render()
    }
    if(view!=='plugins'||dialog.open) return
    confirmPlugin('绑定更新源',`<p>将「${esc(p.name)}」绑定到当前项目的 GitHub 仓库，并开启自动检查。</p>
      <div class="plugin-source"><strong>${esc(source)} · main</strong><small>ap-plugin/${esc(id)}.applugin.json</small></div>
      <p>请确认你信任该来源。AP 通过本机 GitHub CLI 检查插件包，升级前会提示新增权限。</p>`,
      '绑定并检查',()=>commit({source}))
    return
  }
  const rollback=cmd==='plugin-rollback'
  const target=rollback?p.previous:p.available
  if(!target||(!rollback&&p.updateError)) throw Error('版本信息已变化，请重新检查更新')
  const added=pluginAdded(p,target)
  const change=()=>commit({current:p.fingerprint,fingerprint:target.fingerprint,approve:!!added.length},
    (rollback?'已回退至 ':'已升级至 ')+target.release)
  if(!rollback&&!added.length) return change()
  confirmPlugin(rollback?'回退插件版本':'确认新增权限',`
    <p><strong>${esc(p.name)}</strong>　${pluginVersion(p)} → ${pluginVersion(target)}</p>
    ${rollback?'<p>这会切换到上一个插件版本。业务资料和附件不会回退，请确认旧版可以读取当前数据。</p>':''}
    ${added.length?`<p class="alert">此版本将获得以下新增权限<br>${added.join('、')}</p>`:''}`,
    rollback?'确认回退':'授权并升级',change)
}

function pluginPanel() {
  if(!state.pinned) return ''
  return `<section class="panel box" id="plugins"><div class="row"><h2>${icon('flow')}项目插件</h2>
  <div class="plugin-controls">${button('nav:plugins','插件中心','plugins')}${button('plugin-import','导入插件','up','',state.busy)}</div>
  <input type="file" accept=".json" id="plugin-file" hidden></div>
  <small>插件提供项目工具和业务流程。仅导入可信的 .applugin.json 文件。停用保留当前项目资料。</small>
  ${state.plugins.map(p=>`<div class="plugin-row"><div><strong>${esc(p.name)}</strong> · ${p.enabled?'已启用':'已停用'}
    <small>${esc(p.description)}</small><small>${p.capabilities.map(c=>pluginCaps[c]).join(' · ')}</small></div>
    <div class="row actions">${p.enabled?button('plugin-open:'+p.id,'打开','arrow'):''}
    ${button('plugin-toggle:'+p.id,p.enabled?'停用':'启用',null,'',state.busy)}</div></div>`).join('')}</section>`
}
function pluginNav(){
  if(!state.pinned) return ''
  const center=button('nav:plugins','插件中心'+pluginCount(),'plugins',view==='plugins'?'chosen':'')
  return center+state.plugins.filter(p=>p.enabled).map(p=>button('plugin-open:'+p.id,esc(p.name),'flow',
    'plugin-tab'+(activePlugin?.id===p.id&&view==='plugin'?' chosen':''))).join('')
}
async function importPlugin(file){
  if(file.size>1048576) throw Error('插件包超过 1 MB')
  const payload={package:await file.text()}
  const p=await api('plugin-preview',payload)
  const prior=state.plugins.find(i=>i.id===p.id)
  modal('导入项目插件',`<p><strong>${esc(p.name)}</strong> · ${esc(p.id)}　${pluginVersion(p)}</p><p>${esc(p.description)}</p>
    <p>将授权的功能</p><ul>${p.capabilities.map(c=>'<li>'+pluginCaps[c]+'</li>').join('')||'<li>仅展示页面</li>'}</ul>
    <small>插件在隔离页面中运行。派工、运行脚本、读取远端看板和复制时将再次确认。请核对来源。</small>
    ${prior?`<p class="alert">会替换「${esc(prior.name)}」并允许新版访问该插件的现有资料和任务。</p>`:''}`,
    submit('确认导入'),'plugin-preview')
  $('plugin-preview').onsubmit=async e=>{
    e.preventDefault()
    await api('plugin-install',payload)
    dialog.close()
    await sync(true)
    await openPlugin(p.id)
  }
}
function releasePlugin(){
  if(!activePlugin) return
  activePlugin.port?.close()
  activePlugin=null
}
function pluginCurrent(p){
  return p===activePlugin && view==='plugin' && state.pinned && state.plugins.some(row=>row.id===p.id&&row.enabled&&row.fingerprint===p.fingerprint)
}
async function openPlugin(id){
  if(pluginPending.has(id)) throw Error('请等待插件操作结束')
  const p=state.plugins.find(a=>a.id===id && a.enabled)
  if(!p) throw Error('请先启用该插件')
  const {session}=await api('plugin-open',{id})
  dialog.close()
  releasePlugin()
  activePlugin={...p,session,revision:'',queue:Promise.resolve()}
  view='plugin'
  window.scrollTo(0,0)
  render()
}
function renderPlugin(p) {
  if($('plugin-frame')?.dataset.session===p.session){
    $('plugin-progress').textContent=state.busy?'AP 正在执行':'工作区就绪'
    return
  }
  $('main').innerHTML=`<section class="plugin-space"><div class="plugin-bar">
    <div><strong>${esc(p.name)}</strong><span id="plugin-progress">${state.busy?'AP 正在执行':'工作区就绪'}</span></div>
    <div class="row">${button('nav:history','任务记录','history','quiet')}${button('nav:plugins','管理插件','settings','quiet')}</div></div>
    <iframe title="${esc(p.name)}" id="plugin-frame" sandbox="allow-scripts" referrerpolicy="no-referrer"></iframe></section>`
  const frame=$('plugin-frame')
  frame.dataset.session=p.session
  frame.onload=()=>{
    if(!pluginCurrent(p)||p.port) return
    const pair=new MessageChannel()
    p.port=pair.port1
    pair.port1.onmessage=({data})=>{
      if(!pluginCurrent(p)||!data||!Number.isInteger(data.id)||typeof data.method!=='string') return
      const reply=result=>{if(pluginCurrent(p)) p.port.postMessage({id:data.id,...result})}
      const handle=()=>pluginCall(p,data.method,data.data).then(value=>reply({value}),e=>reply({error:e.message||'插件请求失败'}))
      if(['load','save'].includes(data.method)) p.queue=p.queue.then(handle,handle)
      else handle()
    }
    frame.contentWindow.postMessage('ap:connect','*',[pair.port2])
  }
  frame.src='/plugin-view/'+p.session
}
async function pluginCall(p,method,data){
  if(!pluginCurrent(p)) throw Error('插件已关闭')
  if(method==='context') return {busy:state.busy,projectName:projectName(),
    agents:state.team.agents.map(({id,name,role,enabled})=>({id,name,role,enabled}))}
  const ask=text=>confirm('AP · '+p.name+'\n\n'+text)
  if(method==='confirm') return ask(String(data.text).slice(0,2048))
  if(!Object.hasOwn(pluginScope,method)||!p.capabilities.includes(pluginScope[method])) throw Error('此插件没有对应权限')
  const call=body=>{
    if(!pluginCurrent(p)) throw Error('插件已关闭')
    return api('plugin-'+method,{id:p.id,session:p.session,data:body||{}})
  }
  if(method==='load'||method==='save'){
    const result=await call(method==='load'?{}:{value:data.value,revision:p.revision})
    p.revision=result.revision
    return result.value??true
  }
  if(method==='attach'){
    const file=data.file
    if(!(file instanceof File) || !file.size || file.size>16777216) throw Error('请选择 16 MB 以内的附件')
    const base64=await new Promise((resolve,reject)=>{
      const r=new FileReader()
      r.onload=()=>resolve(r.result.split(',')[1])
      r.onerror=()=>reject(Error('附件读取失败'))
      r.readAsDataURL(file)
    })
    return call({name:file.name,base64})
  }
  if(method==='extract')return (await call({id:data.id})).text
  if(method==='download'){
    const attachment=await call({id:data.id})
    if(!pluginCurrent(p)) return false
    const link=document.createElement('a')
    const bytes=Uint8Array.from(atob(attachment.base64),c=>c.charCodeAt(0))
    link.href=URL.createObjectURL(new Blob([bytes],{type:'application/octet-stream'}))
    link.download=attachment.name
    link.click()
    setTimeout(()=>URL.revokeObjectURL(link.href),30000)
    return true
  }
  if(method==='copy'){
    const text=String(data.text)
    if(!ask('将以下内容复制到剪贴板？\n'+text.slice(0,480))) throw Error('已取消复制')
    const input=document.createElement('textarea')
    document.body.append(input)
    input.value=text
    input.select()
    try { if(!document.execCommand('copy')) await navigator.clipboard.writeText(text) }
    finally {input.remove()}
    return true
  }
  if(method==='task'){
    if(typeof data.task!=='string'||(data.reader!==undefined&&typeof data.reader!=='string')) throw Error('任务参数无效')
    const action=data.reader?'只读分析':'在独立任务工作树开发并审核'
    if(!ask(action+'。将使用本机模型配置，可能产生用量。不会自动发布。\n任务 '+data.key+'\n'+data.task)) throw Error('已取消派工')
  }
  if(method==='check'){
    if(typeof data.name!=='string'||!/^(?:build|test|[a-z0-9-]{1,40}:(?:check|balance|test))$/.test(data.name)) throw Error('无效检查项')
    if(!ask('在独立工作树运行远端主线的 npm run '+data.name+'？这会执行仓库脚本。构建时会尝试离线恢复锁定依赖，仅对可信仓库继续。')) throw Error('已取消检查')
  }
  if(method==='board'&&!ask('通过本机 GitHub CLI 读取此项目的未关闭 Issue 和 PR 标题、正文及状态？')) throw Error('已取消同步')
  const result=await call(data)
  if(method==='task'||method==='check') await sync(true)
  return result
}
