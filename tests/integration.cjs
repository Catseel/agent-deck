const {spawn,execFileSync} = require('node:child_process')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const {setTimeout:wait} = require('node:timers/promises')

const root=path.resolve(__dirname,'..')
const tmp=fs.mkdtempSync(path.join(root,'.tmp-deck-'))
const repo=path.join(tmp,'测试 project')
const home=path.join(tmp,'data')
const git=(cwd,...args)=>execFileSync('git',args,{cwd,encoding:'utf8',stdio:['ignore','pipe','pipe']}).trim()
const exe=process.env.AGENT_DECK_TEST_EXE||path.join(root,'src/artifacts/win-x64/AgentDeck.exe')
const fixture=path.join(tmp,'codex.exe')
const env={...process.env}
const key=Object.keys(env).find(k=>k.toLowerCase()==='path')
env[key]=tmp+';'+env[key]
const fail=err=>{console.error(err);process.exitCode=1}
const progress='进度 · 正在核验任务范围'
const synthesis='前端与接口已完成只读核对。建议先补齐空状态提示，再验证异常响应。'
const longAnswer='长回复开头\n'+'文'.repeat(16000)+'\n长回复末尾'

async function replyBody(api,id,step=0) {
  const {messages,notice}=await api('replies',{id,step})
  assert.equal(notice,'')
  assert.deepEqual(messages.map(m=>[m.id,m.phase]),[['progress','commentary'],['final','final_answer']])
  assert.equal(messages[0].text,progress)
  assert.ok(messages.every(m=>Number.isFinite(Date.parse(m.at))))
  return messages[1].text
}

async function until(fn,limit=30000) {
  const end=Date.now()+limit
  do {
    const result=await fn()
    if(result) return result
    await wait(80)
  } while(Date.now()<end)
  throw Error('Timed out: '+fn)
}
async function launch(check) {
  const stop=path.join(home,'stop')
  const address=path.join(home,'endpoint.txt')
  for(const file of [stop,address]) if(fs.existsSync(file)) fs.unlinkSync(file)
  const child=spawn(exe,['--headless',home],{env,cwd:tmp,windowsHide:true})
  try {
    const url=await until(()=>fs.existsSync(address) && fs.readFileSync(address,'utf8').trim())
    const [endpoint,token]=url.split('#')
    const post=(route,data={},headers={})=>fetch(endpoint+route,{method:'POST',
      headers:{'X-Deck':token,'Content-Type':'application/json',...headers},body:JSON.stringify(data)})
    async function api(route,data) {
      const response=await post(route,data)
      const result=await response.json()
      assert.equal(response.status,200,JSON.stringify(result.error))
      return result
    }
    const state=()=>api('state')
    await until(async()=>!(await state()).env.checking)
    const {env:checkEnv}=await state()
    assert.ok(checkEnv.ready,checkEnv.error)
    assert.deepEqual(checkEnv.models,['fixture'])
    await check({api,post,state,url})
  } finally {
    fs.writeFileSync(stop,'')
    await until(()=>child.exitCode!==null,8000)
  }
}

async function main() {
  execFileSync(path.join(process.env.WINDIR,'Microsoft.NET/Framework64/v4.0.30319/csc.exe'),
    ['/nologo','/r:System.Web.Extensions.dll','/codepage:65001','/out:'+fixture,path.join(__dirname,'FakeCodex.cs')],{stdio:'inherit'})
  fs.mkdirSync(repo)
  git(repo,'init','-b','main')
  fs.writeFileSync(path.join(repo,'base.txt'),'base')
  git(repo,'add','.')
  git(repo,'-c','user.name=Fixture','-c','user.email=test@example.invalid','commit','-m','base')
  git(repo,'remote','add','origin',repo)
  fs.writeFileSync(path.join(repo,'base.txt'),'uncommitted')
  let lastId,total,longId,consultId
  await launch(async({api,post,state})=>{
    const {team}=await state()
    const initial=(await state()).performance
    assert.equal(initial.mode,'auto')
    assert.ok(initial.physicalMiB>0)
    assert.equal((await post('performance',{mode:'invalid'})).status,400)
    await api('performance',{mode:'standard'})
    assert.equal((await state()).performance.parallel,team.parallel)
    assert.equal((await post('start',{task:'before configuration'})).status,400)
    assert.equal((await post('project',{repo:path.join(tmp,'nonexistent')})).status,400)
    assert.equal((await api('project',{repo})).repo,repo)
    assert.equal((await api('verify')).repo,repo)
    assert.equal((await post('start',{task:'stale',repo:tmp})).status,400)
    assert.equal((await post('state',{}, {'X-Deck':'wrong'})).status,403)
    assert.equal((await post('state',{}, {Origin:'https://example.org'})).status,403)
    assert.equal((await post('config',{...team,agents:[]})).status,400)
    assert.equal((await post('config',{...team,agents:[...team.agents,team.agents[0]]})).status,400)
    assert.equal((await post('config',{...team,parallel:0})).status,400)
    console.log('PASS local authentication, origin check, team validation')
    team.spacing=0
    const oldTeam=JSON.parse(JSON.stringify(team))
    for(const item of oldTeam.agents) delete item.provider
    await api('config',oldTeam)
    assert.ok((await state()).team.agents.every(a=>a.provider==='codex'))
    oldTeam.agents[0].provider='unknown'
    assert.equal((await post('config',oldTeam)).status,400)
    git(repo,'remote','rename','origin','unavailable')
    assert.equal((await api('verify')).repo,repo)
    await api('draft',{repo, task:'检查改动', reader:'web'})
    const draft=(await state()).drafts[0]
    assert.equal((await api('read-draft',{id:draft.id})).reader,'web')
    assert.equal((await state()).usage.all.total.tokens,0)
    await api('start',{...draft})
    await until(async()=>!(await state()).busy)
    const read=await state()
    assert.equal(read.current.status,'done',read.current.outcome)
    assert.equal(read.current.stage,'inspect')
    assert.equal(read.current.steps.length,1)
    assert.equal(read.current.outcome,'测试项目结构清晰，建议补充构建与异常处理测试。')
    assert.equal(await replyBody(api,read.current.id),read.current.outcome)
    assert.equal(read.drafts.length,0)
    assert.equal(read.usage.all.total.tokens,50)
    assert.equal(read.usage.project.total.cached,4)
    assert.equal(read.usage.today.total.input,40)
    assert.equal(read.usage.today.total.output,10)
    assert.ok(read.scan.git)
    assert.equal((await post('start',{task:'unknown',reader:'missing'})).status,400)
    console.log('PASS first scan, draft, local Git read-only task, usage breakdown')
    git(repo,'remote','rename','unavailable','origin')
    console.log('PASS existing team migration and default project revalidation')
    team.agents[0].model='custom-model'
    await api('config',team)
    async function run(task,status,verify,options={}) {
      await api('start',{task,...options})
      if(verify) await verify()
      const r=await until(async()=>{const s=await state(); return !s.busy && s.current})
      assert.equal(r.status,status,JSON.stringify(r))
      assert.equal(fs.readFileSync(path.join(repo,'base.txt'),'utf8'),'uncommitted')
      assert.equal(git(repo,'status','--porcelain'),'M base.txt')
      console.log('PASS',task,r.status,r.steps.length,'steps',r.Tokens,'tokens')
      lastId=r.id
      return r
    }
    const r=await run('PARALLEL','done',async()=>{
      await until(async()=>(await state()).current.steps.filter(s=>s.status==='running').length===2,10000)
      assert.equal((await post('start',{repo,task:'other'})).status,400)
      assert.equal((await post('config',team)).status,400)
      assert.equal((await post('performance',{mode:'low'})).status,400)
    })
    assert.equal(r.Tokens,300)
    assert.equal((await state()).usage.all.total.tokens,350)
    assert.equal((await state()).usage.all.total.count,7)
    assert.equal(r.steps[1].model,'custom-model')
    assert.equal(git(r.path,'diff','--cached','--name-only'),'dev-1.txt\ndev-2.txt')
    const lead=(task,status='done',allowDevelopment=false)=>run(task,status,null,{reader:'@lead',allowDevelopment})
    await api('performance',{mode:'low'})
    assert.equal((await state()).performance.parallel,1)
    assert.equal((await state()).team.parallel,team.parallel)
    assert.equal((await state()).team.mode,undefined)
    const serial=await run('LOW_MEMORY','done')
    assert.equal(serial.lowMemory,true)
    function serialSteps(job,phase) {
      const phases=job.steps.filter(step=>step.phase===phase).sort((a,b)=>a.started.localeCompare(b.started))
      assert.equal(phases.length,2)
      assert.ok(Date.parse(phases[0].ended)<=Date.parse(phases[1].started),'overlapping '+phase+' steps')
    }
    serialSteps(serial,'develop')
    assert.equal(serial.Tokens,300)
    const direct=await lead('LEAD_DIRECT TEST_TURN_ITEMS_ONLY')
    assert.deepEqual(direct.steps.map(s=>s.phase),['route'])
    assert.equal(direct.Tokens,50)
    assert.equal(direct.outcome,'已核对项目，当前问题无需分工。')
    assert.equal(await replyBody(api,direct.id),direct.outcome)
    const consult=await lead('LEAD_CONSULT')
    serialSteps(consult,'consult')
    consultId=consult.id
    assert.equal(consult.Tokens,200)
    assert.deepEqual(consult.steps.map(s=>[s.phase,s.id]),[
      ['route','lead'],['consult','web'],['consult','api'],['synthesis','lead']
    ])
    assert.equal(git(consult.path,'status','--porcelain'),'')
    const plan=await replyBody(api,consultId)
    assert.match(plan,/请前端和接口成员分别核对/)
    assert.doesNotMatch(plan,/assignments|"route"|"summary"/)
    for(const step of [1,2]) {
      const member=consult.steps[step]
      assert.match(member.assignment,step===1?/页面提示/:/异常响应/)
      assert.ok(plan.includes(member.assignment))
      assert.equal(await replyBody(api,consultId,step),member.result)
    }
    assert.equal(consult.outcome,synthesis)
    assert.equal(await replyBody(api,consultId,3),synthesis)
    assert.equal((await post('replies',{id:consultId,step:4})).status,400)
    assert.equal((await post('replies',{id:'unknown',step:0})).status,400)
    const denied=await lead('LEAD_WRITE','failed')
    assert.match(denied.outcome,/超出授权/)
    assert.deepEqual(denied.steps.map(s=>s.phase),['route'])
    assert.equal(git(denied.path,'status','--porcelain'),'')
    const allowed=await lead('LEAD_WRITE','done',true)
    assert.deepEqual(allowed.steps.map(s=>s.phase),['route','environment','plan','develop','develop','verify','review','finish'])
    assert.equal(allowed.Tokens,350)
    assert.equal(git(allowed.path,'diff','--cached','--name-only'),'dev-1.txt\ndev-2.txt')
    const long=await run('TEST_LONG TEST_DELTA_ONLY','done',null,{reader:'web'})
    longId=long.id
    assert.ok(long.steps[0].result.length<longAnswer.length)
    assert.equal(long.steps[0].replies,undefined)
    assert.equal(await replyBody(api,longId),longAnswer)
    const compact=await api('state',{compact:true})
    assert.equal(compact.current.steps[0].result,'')
    assert.equal((await api('history',{id:longId})).steps[0].result,long.steps[0].result)
    assert.equal(await replyBody(api,longId),longAnswer)
    console.log('PASS low-memory serial execution, unchanged team, compact polling and full reply')
    const missing=await run('TEST_COMMENTARY_ONLY','failed',null,{reader:'web'})
    assert.match(missing.outcome,/未返回最终消息/)
    assert.deepEqual((await api('replies',{id:missing.id,step:0})).messages.map(m=>m.phase),['commentary'])
    console.log('PASS lead routing, read-only consultation, explicit development consent and public replies')
    const blocked=await run('BLOCK','blocked')
    assert.equal(blocked.steps.length,1)
    assert.equal(blocked.products.length,0)
    await run('Retry after environment check','done',null,{parentId:blocked.id,adjustment:'Recheck',inherited:'none'})
    const rejected=await run('REJECT','blocked')
    assert.equal(rejected.steps.length,7)
    assert.equal(rejected.checkStatus,'skipped')
    assert.equal(rejected.checkedTree,rejected.reviewedTree)
    assert.equal(git(rejected.path,'write-tree'),rejected.checkedTree)
    assert.equal((await post('retry-publish',{id:rejected.id})).status,400)
    const prior=await api('continuation',{id:rejected.id})
    assert.deepEqual(prior.products[0]?.files,['dev-1.txt','dev-2.txt'],prior.recoveryNotice)
    assert.equal((await post('start',{task:'针对上一条没有通过的任务，修复审核时发现的问题。'})).status,400)
    const preview=await api('patch',{id:prior.id,key:'result'})
    assert.match(preview.text,/dev-1.txt/)
    assert.equal(preview.truncated,false)
    assert.equal((await post('patch',{id:prior.id,key:'../outside'})).status,400)
    const fix={parentId:rejected.id,task:'REJECT',adjustment:'FIX_REVIEW',inherited:'result',repo}
    for(const override of [{adjustment:' '},{parentId:r.id},{inherited:'../outside'},{reader:'web'}])
      assert.equal((await post('start',{...fix,...override})).status,400)
    await api('draft',fix)
    const saved=await api('read-draft',{id:(await state()).drafts[0].id})
    for(const k in fix) assert.equal(saved[k],fix[k])
    const patch=path.join(home,'recovery',prior.id,prior.products[0].hash+'.patch')
    const bytes=fs.readFileSync(patch)
    fs.appendFileSync(patch,'changed')
    assert.equal((await post('start',saved)).status,400)
    assert.equal((await state()).drafts.length,1)
    fs.writeFileSync(patch,bytes)
    const interrupted=await run('BLOCK','blocked',null,{parentId:prior.id,adjustment:'临时环境阻断'})
    assert.equal(interrupted.rootId,prior.id)
    assert.equal(interrupted.products[0].hash,prior.products[0].hash)
    const restored=await api('continuation',{id:interrupted.id})
    assert.match(restored.reviewContext,/fixture rejected/)
    const repaired=await run(saved.task,'done',null,{...saved,parentId:interrupted.id})
    assert.equal(repaired.parentId,interrupted.id)
    assert.equal(repaired.rootId,rejected.id)
    assert.equal(repaired.originalTask,'REJECT')
    assert.equal(repaired.Tokens,300)
    assert.notEqual(repaired.path,rejected.path)
    assert.equal((await state()).drafts.length,0)
    assert.equal(git(repaired.path,'diff','--cached','--name-only'),'dev-1.revised.txt\ndev-1.txt\ndev-2.revised.txt\ndev-2.txt')
    assert.equal(git(rejected.path,'diff','--cached','--name-only'),'dev-1.txt\ndev-2.txt')
    assert.equal((await api('history',{id:rejected.id})).status,'blocked')
    const partial=await run('PARTIAL_FAIL','failed')
    assert.equal(partial.stage,'develop')
    assert.deepEqual(partial.products[0]?.files,['dev-1.txt'],partial.recoveryNotice)
    assert.equal(git(partial.steps.find(s=>s.phase==='develop').path,'diff','--cached','--name-only'),'')
    console.log('PASS resume with feedback, draft, hash check, accumulated diff and interrupted worker snapshot')
    assert.equal((await run('INVALID','failed')).steps.length,2)
    const conflict=await run('CONFLICT','failed')
    assert.equal(conflict.stage,'integrate')
    assert.match(conflict.outcome,/无法应用/)
    assert.deepEqual(conflict.products.map(p=>p.key),['result','dev-2'])
    const guarded=await run('Retry conflicting patches','failed',null,{parentId:conflict.id,adjustment:'try',inherited:'all'})
    assert.match(guarded.outcome,/补丁.*冲突/)
    assert.equal(guarded.Tokens,0)
    const stopped=await run('WAIT','stopped',async()=>{
      const live=await until(async()=>{
        const {busy,current}=await state()
        return busy && current.Tokens===50 && current.steps[0].replyVersion>0 && current
      })
      const {messages}=await api('replies',{id:live.id,step:0})
      assert.deepEqual(messages.map(m=>[m.phase,m.text]),[['commentary',progress]])
      await api('stop')
    })
    assert.equal(stopped.Tokens,50)
    for (const opts of [{maxRounds:0},{maxRounds:6},{totalBudget:-1},{checkMode:'x'}])
      assert.equal((await post('config',{...team,...opts})).status,400)
    assert.equal((await post('start',{task:'修改当前 PR'})).status,400)
    assert.equal((await post('start',{task:'target',targetPr:-1})).status,400)
    await api('config',{...team,checkMode:'critical'})
    const missingGate=await run('NO_GATE','blocked')
    assert.equal(missingGate.stage,'verify')
    assert.equal(missingGate.Tokens,0)
    assert.equal(missingGate.checkStatus,'unavailable')
    assert.equal(missingGate.steps.some(s=>s.phase==='develop'),false)
    await api('config',{...team,totalBudget:75})
    assert.match((await run('TOTAL_LIMIT','failed')).outcome,/总预算/)
    await api('config',{...team,maxRounds:2})
    const repairedAuto=await run('AUTO_FIX','done')
    assert.equal(repairedAuto.round,2)
    assert.deepEqual(repairedAuto.steps.filter(s=>s.phase==='develop').map(s=>s.id),['web','api','api'])
    assert.equal(repairedAuto.steps.filter(s=>s.phase==='verify').length,2)
    assert.equal(repairedAuto.findings[0].firstRound,1)
    assert.equal(repairedAuto.findings[0].status,'resolved')
    assert.equal(repairedAuto.checkedTree,git(repairedAuto.path,'write-tree'))
    assert.equal(repairedAuto.checkedTree,repairedAuto.reviewedTree)
    assert.equal(git(repairedAuto.path,'diff','--cached','--name-only'),'dev-1.txt\ndev-2.txt\ndev-3.txt')
    const changed=await run('MUTATE_AFTER_CHECK','blocked')
    assert.equal(changed.checkStatus,'changed')
    assert.equal(changed.commit,'')
    console.log('PASS integration gate, tree drift, automatic repair, inherited evidence, total budget')
    team.agents[0].budget=75
    team.parallel=1
    await api('config',team)
    const limit=await run('BUDGET','failed',async()=>{
      await until(async()=>(await state()).current.steps.some(s=>s.role==='developer' && s.status==='running'))
      assert.equal((await state()).current.steps.filter(s=>s.status==='running').length,1)
    })
    assert.match(limit.outcome,/预算/)
    assert.equal(limit.stage,'finish')
    team.agents[0].budget=0
    team.agents[1].budget=25
    team.parallel=3
    await api('config',team)
    const early=await run('DEVLIMIT','failed')
    assert.match(early.outcome,/预算/)
    assert.equal(early.stage,'develop')
    total=(await state()).usage.all.total.tokens
  })
  await launch(async({state,api})=>{
    assert.equal((await state()).performance.mode,'low')
    assert.equal((await state()).performance.parallel,1)
    await api('performance',{mode:'standard'})
    assert.equal((await state()).performance.parallel,3)
    assert.equal((await state()).project,repo)
    assert.equal((await state()).usage.all.total.tokens,total)
    assert.equal((await state()).team.agents[1].budget,25)
    assert.equal((await api('history',{id:lastId})).stage,'develop')
    for(let i=0;i<2;i++) {
      assert.equal(await replyBody(api,longId),longAnswer)
      assert.equal(await replyBody(api,consultId,3),synthesis)
    }
    assert.equal((await state()).usage.all.total.tokens,total)
    console.log('PASS long replies and synthesis restored without additional token charges')
    console.log('PASS local history and configuration persisted')
    const team=(await state()).team
    team.agents[1].budget=0
    team.initializer.model='setup-only'
    await api('config',team)
    await api('project',{repo,initialize:true})
    await until(async()=>!(await state()).busy)
    const setup=(await state()).setup
    assert.equal(setup.status,'ready',JSON.stringify(setup))
    assert.equal(setup.tokens,50)
    assert.equal((await state()).usage.all.total.tokens,total+50)
    assert.equal(setup.model,'setup-only')
    assert.equal((await state()).current.id,lastId)
    assert.equal(git(repo,'status','--porcelain'),'M base.txt')
    console.log('PASS isolated initialization, dedicated agent, project and history protection')
  })
  await launch(async({state,api,post})=>{
    const first=(await state()).setup
    await api('project',{repo,initialize:true})
    assert.equal((await state()).setup.finished,first.finished)
    const run=async task=>{
      await api('start',{task})
      await until(async()=>!(await state()).busy)
      return (await state()).current
    }
    const result=await run('warm')
    assert.equal(result.status,'done',result.outcome)
    assert.equal(result.steps[0].tokens,0)
    assert.equal(result.Tokens,250)
    assert.equal(git(result.path,'diff','--cached','--name-only'),'dev-1.txt\ndev-2.txt')
    const team=(await state()).team
    team.initializer.budget=10
    await api('config',team)
    const beforeRepair=(await state()).usage.all.total.tokens
    await api('initialize',{repo,reuse:true})
    await until(async()=>!(await state()).busy)
    assert.equal((await state()).setup.status,'ready')
    assert.equal((await state()).usage.all.total.tokens,beforeRepair)
    await api('initialize',{repo})
    await until(async()=>!(await state()).busy)
    assert.match((await state()).setup.detail,/预算/)
    team.initializer.budget=0
    await api('config',team)
    await api('initialize',{repo})
    await until(async()=>!(await state()).busy)
    assert.equal((await state()).setup.status,'ready')
    fs.writeFileSync(path.join(repo,'fake-escape.csproj'),'<Project/>')
    git(repo,'add','fake-escape.csproj')
    git(repo,'-c','user.name=Fixture','-c','user.email=test@example.invalid','commit','-m','change manifest')
    const stale=await run('stale')
    assert.equal(stale.status,'done')
    assert.equal(stale.Tokens,300)
    assert.equal((await state()).setup.status,'stale')
    assert.equal((await run('stale again')).status,'done')
    await api('initialize',{repo})
    await until(async()=>!(await state()).busy)
    assert.match((await state()).setup.detail,/未知/)
    assert.equal(git(repo,'status','--porcelain'),'M base.txt')
    console.log('PASS restart, reuse, local repair, budget, manifest invalidation and unsafe plan rejection')
    total=(await state()).usage.all.total.tokens
  })
  const usageDir=path.join(home,'usage')
  const receipt={project:repo, date:'2000-01-01',kind:'task',
    meters:[{agent:'web',name:'old alias',provider:'codex',model:'earlier',metered:true,input:8,cached:2,output:2,tokens:10}]}
  for(let i=0;i<35;i++) {
    fs.writeFileSync(path.join(usageDir,'archive-'+i+'.json'), JSON.stringify(receipt))
    fs.writeFileSync(path.join(home,'history','2000-'+i+'.json'),JSON.stringify({id:'archive-'+i,repo,task:'archive',status:'done',steps:[]}))
  }
  await launch(async({state})=>{
    const s=await state()
    assert.equal(s.history.length,30)
    assert.equal(s.usage.all.total.tokens,total+350)
    assert.equal(s.usage.today.total.tokens,total)
    assert.equal(s.usage.project.total.tokens,total+350)
    console.log('PASS restart with over 30 tasks, full ledger, today and project filters')
  })
}
main().catch(fail)
