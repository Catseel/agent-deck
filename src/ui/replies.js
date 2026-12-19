'use strict'

function taskType(run) {
  return run.reader==='@lead'?'主控协作':run.reader?'只读分析':'团队开发'
}
function runBadge(r) {
  return r.status==='done' && r.publishedWithIssues ? checkBadge(['blocked','已发布 · 待修复']) : badge(r.status)
}
function canRefine(r) {
  return !!r.ended && (['blocked','failed','stopped'].includes(r.status) || r.status==='done' && r.publishedWithIssues===true)
}
function latestAnswer() {
  const r=state.current
  if (!r || r.repo!==state.project || boardFilter!=='all' || !r.outcome) return ''
  return `<section class="panel latest-reply"><div class="panelhead"><h2>${icon('chat')}${r.status==='done'?'最近答复':'最近任务'}${runBadge(r)}</h2>
    ${button('record:'+r.id,'任务详情','arrow','quiet')}</div>${recoveryPanel(r)}
    <small class="truncate">${esc(r.task)}</small><p>${esc(r.outcome)}</p></section>`
}
function sessionEntry() {
  return `<section class="panel session-entry row"><div class="grow"><h2>${icon('chat')}项目会话</h2>
    <small>${state.project?'查看当前项目及其 Git 工作树的 Codex 记录':'选择本地项目后可查看 Codex 记录'}</small></div>
    ${button('conversations','查看会话','arrow','',!state.project)}</section>`
}
function stageName(run,key) { return key==='develop' && run.sharedWorkspace?'接力开发':key==='develop' && run.lowMemory?'顺序开发':stages[key]||'处理中' }
function verificationState(run) {
  const changed=run.checkedTree && run.reviewedTree && run.checkedTree!==run.reviewedTree
  if(changed || run.checkStatus==='changed') return ['failed','版本已变更']
  if(run.checkStatus==='passed' && run.checkedTree) return ['done','测试通过']
  if(run.checkStatus==='failed') return ['failed','验收失败']
  if(run.checkStatus==='skipped') return ['blocked','未自动测试']
  if(run.checkStatus==='unavailable' || run.checkStatus==='passed') return ['blocked','缺少验证']
  return null
}
function checkBadge([tone,label]) {
  return `<span class="badge ${tone}"><i></i>${label}</span>`
}
function checkReport(r) {
  const state=verificationState(r)
  const pr=r.targetPr>0?`<small>目标 PR #${esc(r.targetPr)}${r.targetHead?` · ${esc(r.targetBranch)} · ${esc(r.targetHead.slice(0,8))}${r.targetDraft?' · 草稿':''}`:''}</small>`:''
  if(!state) {
    const legacy=r.ended && !r.round && r.steps.some(s=>s.phase==='review')
    return pr+(legacy?'<small>历史任务未记录整合后的自动测试结果</small>':'')
  }
  const version=(label,hash)=>hash?`<small>${label} <code title="${esc(hash)}">${esc(hash.slice(0,10))}</code></small>`:''
  return `<div class="check-summary">
    <div class="row"><strong>整合验收</strong>${checkBadge(state)}
      ${version('验收版本',r.checkedTree)}${version('审核版本',r.reviewedTree)}${r.reusedReviewRound?`<small>代码未变化，沿用第 ${esc(r.reusedReviewRound)} 轮验收与双审</small>`:''}</div>
    ${pr}${r.autoPublish && r.allowNonBlocking?'<small>发布规则 · 完成双审且无阻塞项时，可带 P2、P3 推送并评论</small>':''}${r.checkSummary?`<p>${esc(r.checkSummary)}</p>`:''}</div>`
}
function findingsList(r,prefix='findings') {
  if(!r.findings?.length) return ''
  const types={regression:'新增回归',existing:'已有问题',missing:'修复遗漏',environment:'环境阻断',unknown:'待分类'}
  const open=r.findings.filter(f=>f.status!=='resolved')
  const done=r.findings.filter(f=>f.status==='resolved')
  return `<details class="findings" id="${prefix}-${esc(r.id)}">
    <summary>跨轮问题清单 · ${open.length} 项待处理 · ${done.length} 项已解决</summary>
    ${[...open,...done].map(f=>{
      const owner=state.team.agents.find(a=>a.id===f.owner)?.name||f.owner
      return `<div class="finding">
        <div class="row">${checkBadge(f.status==='resolved'?['done','已解决']:['blocked','待处理'])}
          ${['P0','P1','P2','P3'].includes(f.priority)?`<strong>${f.priority}</strong>`:''}
          <span>${esc(types[f.kind]||types.unknown)}</span>
          ${f.status==='open' && f.failedTests>0?`<small>关联 ${count(f.failedTests)} 项测试失败</small>`:''}
          ${f.firstRound?`<small>第 ${esc(f.firstRound)} 轮发现</small>`:''}${owner?`<small>负责 · ${esc(owner)}</small>`:''}
        </div><b>${esc(f.id)}　${esc(f.title)}</b>${f.proof?`<p>${esc(f.proof)}</p>`:''}</div>`
    }).join('')}</details>`
}
function stageList(run) {
  if(run.stage==='waiting') return run.status==='running'?'<small>其他节省内存窗口完成后会自动开始。停止任务即可退出排队。</small>':''
  const names=['prepare']
  if(run.targetPr>0 || run.stage==='target') names.push('target')
  if(run.reader==='@lead') names.push('route')
  if(!run.reader || run.steps.some(s=>s.phase==='environment') || run.stage==='environment') {
    names.push('environment','plan','develop','integrate')
    if(run.status==='running' || run.round || run.checkStatus || run.steps.some(s=>s.phase==='verify')) names.push('verify')
    names.push('review','finish')
  }
  else if(run.reader!=='@lead') names.push('inspect')
  else if(run.steps.some(s=>s.phase==='consult') || run.stage==='consult') names.push('consult','synthesis')
  if(run.stage==='publish') names.push('publish')
  const active=names.indexOf(run.stage)
  return names.map((k,i)=>{
    const check=k==='verify' && verificationState(run)
    const evidenceRound=['verify','review','finish'].includes(k) && run.reusedReviewRound || run.round
    const needsWork=check && check[0]!=='done' || run.steps.some(s=>s.phase===k && (!s.round || s.round===evidenceRound) && ['blocked','failed','stopped'].includes(s.status))
    const cls=needsWork?'attention':i<active||run.status==='done'?'complete':i===active?'active':''
    return `<span class="${cls}">${stageName(run,k)}</span>`
  }).join('')
}
function stepMeta(s) {
  if(s.phase==='verify') return `<small>${esc(s.path)}</small><small>本机整合测试 · 不消耗模型用量</small>`
  const tokens=s.metered?`输入 ${count(s.input)}（含缓存 ${count(s.cached)}） · 输出 ${count(s.output)} · 合计 ${usage([s]).text}`:'暂未上报用量'
  return `<small>${esc(s.path)}</small><small>${esc(source(s.provider).name)} · ${esc(s.model)} · ${tokens}</small>`
}
function commentLink(r) {
  const url=r.commentUrl
  if(typeof url!=='string' || !/^https:\/\/github\.com\/[a-z0-9-]+\/(?!\.{1,2}\/)[\w.-]+\/pull\/[1-9]\d*#issuecomment-[1-9]\d*$/i.test(url)) return ''
  return url.split('#')[0].toLowerCase()===String(r.pullRequest).toLowerCase()?url:''
}
function publicationPanel(r) {
  const link=commentLink(r)
  if(!r.publication && !r.pullRequest) return ''
  return `<div class="notice publication ${r.publishedWithIssues?'pending':''}">
    <strong>${esc(r.publication||r.pullRequest)}</strong>
    ${r.commit?`<small>提交 ${esc(r.commit.slice(0,12))}</small>`:''}
    ${r.pullRequest?`<div class="row">${button('copy-pr','复制 PR 链接','copy','quiet')}
      ${link?`<a href="${esc(link)}" target="_blank" rel="noopener noreferrer">查看 PR 评论</a>
      ${button('copy-comment','复制评论链接','copy','quiet')}`:''}</div>`:''}
  </div>`
}
function recoveryPanel(r) {
  if(!canRefine(r)) return ''
  const products=r.products||[], here=r.repo===state.project
  const pendingComment=r.publishedWithIssues && r.pullRequest && !r.commentUrl
  const retry=r.stage==='publish' && r.autoPublish && r.status!=='done' && (!r.pullRequest || pendingComment)
  return `<div class="recovery">
    <div class="row"><div class="grow"><strong>${pendingComment?'PR 已更新，未完成项评论待确认':products.length?'已保留本轮改动和阶段报告':'已保留本轮记录'}</strong>
    <small>${here?'补充要求后另开一轮，原记录和工作区保持不变。':'请先切换到来源项目。'}</small></div>
    ${retry?button('retry-publish:'+r.id,'仅重试发布','git','',state.busy||!here):''}
    ${button('refine:'+r.id,'继续修复','edit','primary',state.busy||!here)}</div>
    ${products.map(p=>`<div class="product"><details><summary>${esc(p.label)} · ${count(p.count)} 个文件</summary>
    <pre>${esc(p.files.join('\n'))}${p.files.length<p.count?'\n… 仅展示前 80 个文件':''}</pre></details>
    ${button('patch:'+esc(p.key),'查看差异','arrow','quiet',!here)}</div>`).join('')}
    ${r.recoveryNotice?`<small class="invalid">${esc(r.recoveryNotice)}</small>`:''}</div>`
}
async function openPatch(key) {
  const r=selected||state.current
  const {text,truncated}=await api('patch',{id:r.id,key})
  const lines=text.split('\n').map(line=>{
    const cls=line.startsWith('+')?'add':line.startsWith('-')?'remove':line.startsWith('@@')?'chunk':''
    return cls?`<span class="${cls}">${esc(line)}</span>`:esc(line)
  })
  modal('本轮代码差异',`<small>${esc(r.products.find(p=>p.key===key)?.label)} · 对比原基线 ${esc(r.revision?.slice(0,8))}</small>
    <pre class="transcript diff">${lines.join('\n')}</pre>
    ${truncated?'<small>预览已截断，沿用时会应用完整补丁。</small>':''}`,button('cancel','返回任务',null,'primary'),'patch-form')
}
function report(r) {
  return `<section class="panel report">
    <div class="panelhead">${runBadge(r)}<strong>${taskType(r)}${r.round?' · 第 '+esc(r.round)+' 轮':''} · ${stageName(r,r.stage)}</strong><small>${shortDate(r.started)} · ${duration(r)} · ${usage(r.steps).text} tokens</small></div>
    <p class="task">${esc(r.task)}</p>
    ${r.parentId?`<div class="row"><div class="grow"><small>本轮补充 · ${r.inherited==='none'?'仅需求和反馈':'沿用改动'}</small><p class="task">${esc(r.adjustment)}</p></div>
    ${button('record:'+r.parentId,'查看上一轮','arrow','quiet')}</div>`:''}
    <div class="phases">${stageList(r)}</div>
    ${checkReport(r)}${findingsList(r)}
    ${publicationPanel(r)}
    ${recoveryPanel(r)}
    ${r.worktreeMissing?'<small>工作树已清理或不可用 · 任务记录仍保留</small>':`<div class="path"><small>${icon('folder',15)} ${esc(r.path || r.repo)}</small>${button('path','复制路径','copy','quiet')}</div>`}${r.branch?`<small>${icon('git',15)} ${esc(r.branch)} · ${esc(r.revision?.slice(0,8))}</small>`:''}
    ${r.outcome?`<pre>${esc(r.outcome)}</pre>`:''}
    ${r.steps.map((s,i)=>`<div class="step-row"><details id="step-${i}"><summary>${s.round?'第 '+esc(s.round)+' 轮 · ':''}${esc(s.name)} · ${stageName(r,s.phase)}　${badge(s.status)} <small>${esc(s.detail)} · ${usage([s]).text} tokens</small></summary>
      ${stepMeta(s)}${s.assignment?`<p>分工　${esc(s.assignment)}</p>`:''}</details>
      ${button('reply:'+i,s.phase==='verify'||s.model==='本地校验'?'查看报告':'查看回复','chat','step-link')}</div>`).join('')}
  </section>`
}

function bubble(title,text,at,kind='') {
  return `<article class="message ${kind}"><div>${esc(title)}${at?`<small>${shortDate(at)}</small>`:''}</div><p>${esc(text)}</p></article>`
}
function transcript(messages,name,live=false) {
  let result='', progress=[]
  function flush() {
    if(!progress.length) return
    result+=`<details class="progress" ${live?'open':''}><summary>进度消息 · ${progress.length}</summary>${progress.map(m=>`<p>${esc(m.text)}</p>`).join('')}</details>`
    progress=[]
  }
  for(const m of messages) {
    if(m.phase==='commentary') { progress.push(m); continue }
    flush()
    const label=m.phase==='partial_answer'?'部分回复':m.phase==='final_answer'?'最终回复':'回复'
    result+=m.role==='user'?bubble('我的问题',m.text,m.at,'question'):bubble(name+' · '+label,m.text,m.at,'answer')
  }
  flush()
  return result
}
function readingPane(id,title,footer) {
  modal(title,`<div class="transcript" tabindex="0"><small>正在读取对话…</small></div>`,footer,id)
  return $(id)
}
function visiblePane(form) { return dialog.open && form.isConnected && form.dataset.repo===state.project }
function paintTranscript(form,html,follow=false) {
  const pane=form.querySelector('.transcript')
  const scroll=pane.scrollTop
  const bottom=pane.scrollHeight-scroll-pane.clientHeight<38
  const expanded=[...pane.querySelectorAll('details')].map(d=>d.open)
  pane.innerHTML=html
  pane.querySelectorAll('details').forEach((d,i)=>{ if(i<expanded.length) d.open=expanded[i] })
  pane.scrollTop=follow && bottom?pane.scrollHeight:scroll
}
function openStep(index) {
  const run=selected||state.current, step=run?.steps[index]
  if(!step) return
  const form=readingPane('reply-form',avatar(step)+`<span class="truncate">${esc(step.name)} · ${stageName(run,step.phase)}</span>`,
    button('reply-sync','同步最新','refresh','quiet')+button('copy-reply','复制回复','copy','',true)+button('cancel','返回任务',null,'primary'))
  form.dataset.repo=state.project
  form.run=run
  form.index=index
  form.querySelector('[data-do=reply-sync]').onclick=()=>updateLiveReply(true)
  const copy=form.querySelector('[data-do=copy-reply]')
  copy.onclick=async()=>{
    await navigator.clipboard.writeText(form.answer)
    copy.textContent='已复制'
    setTimeout(()=>copy.innerHTML=icon('copy',16)+'复制回复',1600)
  }
  updateLiveReply(true)
}
async function updateLiveReply(force=false) {
  const form=$('reply-form')
  if(!form || !visiblePane(form)) return
  if(form.loading) { form.pending=true; return }
  const r=state.current?.id===form.run.id?state.current:form.run
  const s=r.steps[form.index], key=[s.replyVersion,s.status,s.tokens,r.status].join('/')
  if(!force && form.version===key) return
  form.loading=true
  try {
    const {messages,notice}=await api('replies',{id:r.id,step:form.index})
    if(!visiblePane(form)) return
    const live=['queued','running'].includes(s.status)
    const heading=`<div class="row reply-heading">${badge(s.status)}<small>${esc(s.model)} · ${usage([s]).text} tokens</small></div>`
    const question=bubble('我的问题',r.task,r.started,'question')+
      (r.adjustment?bubble('本轮补充',r.adjustment,r.started,'question'):'')
    const assignment=s.assignment?bubble('本次分工',s.assignment,s.started,'assignment'):''
    const body=transcript(messages,s.name,live)
    const note=notice || (live?'正在接收公开回复…':'')
    paintTranscript(form,heading+question+assignment+body+(note?`<small class="reply-note">${esc(note)}</small>`:'')+
      `<details class="reply-meta"><summary>工作区与用量明细</summary>${stepMeta(s)}</details>`,!!form.version)
    form.answer=messages.filter(m=>m.phase==='final_answer').map(m=>m.text).join('\n\n')
    form.querySelector('[data-do=copy-reply]').disabled=!form.answer
    form.version=key
    form.querySelector('[role=alert]')?.remove()
  } catch(e) { if(visiblePane(form)) info(e.message) }
  finally {
    form.loading=false
    if(form.pending && visiblePane(form)) { form.pending=false; updateLiveReply() }
  }
}

async function projectSessions() {
  const form=readingPane('thread-form',icon('chat',22)+'项目会话',
    button('conversations','刷新列表','refresh')+button('cancel','返回任务',null,'primary'))
  form.dataset.repo=state.project
  try {
    const {threads}=await api('conversations',{repo:form.dataset.repo})
    if(!visiblePane(form)) return
    form.threads=threads
    const entries=threads.map(t=>`<button type="button" class="record" data-do="conversation:${esc(t.id)}">
      ${icon(t.source==='subAgent'?'team':'chat')}<span class="grow"><strong class="truncate">${esc(t.title)}</strong>
      <small>${t.source==='subAgent'?'子 Agent':'Codex'}${t.active?' · 进行中':''}${t.at?' · '+shortDate(t.at):''}</small></span>${icon('arrow',16)}</button>`).join('')
    paintTranscript(form,`<small class="reply-note">${esc(state.project)} · 仅读取本机可用的会话</small>`+(entries||'<p class="notice">没有找到当前项目的 Codex 会话。</p>'))
  } catch(e) { if(visiblePane(form)) paintTranscript(form,`<p class="alert">${esc(e.message)}</p>`) }
}
function openConversation(id) {
  const thread=$('thread-form')?.threads?.find(t=>t.id===id)
  if(!thread) return
  const form=readingPane('conversation-form',icon('chat',22)+`<span class="truncate">${esc(thread.title)}</span>`,
    button('conversations','会话列表',null,'quiet')+button('newer','较新记录',null,'',true)+button('older','更早记录',null,'',true)+button('latest','同步最新','refresh','primary'))
  form.dataset.repo=state.project
  const newer=form.querySelector('[data-do=newer]'), older=form.querySelector('[data-do=older]')
  const latest=form.querySelector('[data-do=latest]')
  let cursors=[], next=null, timer, previous
  newer.onclick=()=>loadPage(cursors.slice(0,-1))
  older.onclick=()=>loadPage([...cursors,next])
  latest.onclick=()=>loadPage([])
  async function loadPage(stack,auto=false) {
    clearTimeout(timer)
    if(latest.disabled || !visiblePane(form)) return
    if(auto && document.hidden && state.performance.low) {
      timer=setTimeout(()=>loadPage([],true),10000)
      return
    }
    newer.disabled=older.disabled=latest.disabled=true
    try {
      const page=await api('conversation',{repo:form.dataset.repo,id,cursor:stack.at(-1)||''})
      if(!visiblePane(form)) return
      const groups=new Map()
      for(const m of page.messages) {
        if(!groups.has(m.turn)) groups.set(m.turn,[])
        groups.get(m.turn).push(m)
      }
      const name=thread.source==='subAgent'?'子 Agent':'Codex'
      const turns=[...groups.values()].map(rows=>`<section class="turn">${transcript(rows,name,page.active && rows[0].turn===1 && !stack.length)}</section>`).join('')
      const html=`<small class="reply-note">第 ${stack.length+1} 页 · 每页最多 ${Number(page.pageSize)||12} 轮 · 最新对话在前${page.active&&!stack.length?' · 自动同步中':''}</small>`+
        (page.notice?`<p class="notice">${esc(page.notice)}</p>`:'')+(turns||'<p class="notice">这页没有可显示的公开正文。</p>')
      if(!auto || html!==previous) {
        if(auto) paintTranscript(form,html)
        else {
          const pane=form.querySelector('.transcript')
          pane.innerHTML=html
          pane.scrollTop=0
        }
        previous=html
      }
      if(page.active && !stack.length) timer=setTimeout(()=>loadPage([],true),state.performance.low?10000:4000)
      cursors=stack
      next=page.nextCursor
      form.querySelector('[role=alert]')?.remove()
    } catch(e) {
      if(visiblePane(form)) {
        if(!form.querySelector('.turn')) paintTranscript(form,'<small>请刷新会话列表后重试。</small>')
        info(e.message)
      }
    } finally {
      newer.disabled=!cursors.length
      older.disabled=!next
      latest.disabled=false
    }
  }
  loadPage([])
}
