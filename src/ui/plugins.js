'use strict'
const pluginCaps={storage:'本项目独立资料',tasks:'派工与审核结果',board:'本仓库的 Issue 与 PR',checks:'项目检查脚本',attachments:'本插件附件',copy:'复制到剪贴板'}
const pluginScope={load:'storage',save:'storage',task:'tasks',runs:'tasks',board:'board',check:'checks',attach:'attachments',download:'attachments',extract:'attachments',copy:'copy'}
let activePlugin=null
function pluginPanel() {
  if(!state.pinned) return ''
  return `<section class="panel box" id="plugins"><div class="row"><h2>${icon('flow')}项目插件</h2>
  ${button('plugin-import','导入插件','up','',state.busy)}<input type="file" accept=".json" id="plugin-file" hidden></div>
  <small>插件提供项目工具和业务流程。仅导入可信的 .applugin.json 文件。停用保留当前项目资料。</small>
  ${state.plugins.map(p=>`<div class="plugin-row"><div><strong>${esc(p.name)}</strong> · ${p.enabled?'已启用':'已停用'}
    <small>${esc(p.description)}</small><small>${p.capabilities.map(c=>pluginCaps[c]).join(' · ')}</small></div>
    <div class="row actions">${p.enabled?button('plugin-open:'+p.id,'打开','arrow'):''}
    ${button('plugin-toggle:'+p.id,p.enabled?'停用':'启用',null,'',state.busy)}</div></div>`).join('')}</section>`
}
function pluginNav(){
  if(!state.pinned) return ''
  return state.plugins.filter(p=>p.enabled).map(p=>button('plugin-open:'+p.id,esc(p.name),'flow',
    'plugin-tab'+(activePlugin?.id===p.id&&view==='plugin'?' chosen':''))).join('')
}
async function importPlugin(file){
  if(file.size>1048576) throw Error('插件包超过 1 MB')
  const payload={package:await file.text()}
  const p=await api('plugin-preview',payload)
  const prior=state.plugins.find(i=>i.id===p.id)
  modal('导入项目插件',`<p><strong>${esc(p.name)}</strong> · ${esc(p.id)}</p><p>${esc(p.description)}</p>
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
  return p===activePlugin && view==='plugin' && state.pinned && state.plugins.some(row=>row.id===p.id&&row.enabled)
}
async function openPlugin(id){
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
    <div class="row">${button('nav:history','任务记录','history','quiet')}${button('nav:settings','管理插件','settings','quiet')}</div></div>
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
