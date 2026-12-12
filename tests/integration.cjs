const {spawn,execFileSync} = require('node:child_process')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const {setTimeout:wait} = require('node:timers/promises')

const root=path.resolve(__dirname,'../..')
const tmp=fs.mkdtempSync(path.join(root,'.tmp-deck-'))
const repo=path.join(tmp,'测试 project')
const home=path.join(tmp,'data')
const git=(cwd,...args)=>execFileSync('git',args,{cwd,encoding:'utf8',stdio:['ignore','pipe','pipe']}).trim()
const exe=process.env.AGENT_DECK_TEST_EXE||path.join(root,'tools/agent-console/artifacts/win-x64/AgentDeck.exe')
const fixture=path.join(tmp,'codex.exe')
const env={...process.env}
const key=Object.keys(env).find(k=>k.toLowerCase()==='path')
env[key]=tmp+';'+env[key]
const fail=err=>{console.error(err);process.exitCode=1}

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
  let lastId
  await launch(async({api,post,state})=>{
    const {team}=await state()
    assert.equal((await post('start',{task:'before configuration'})).status,400)
    assert.equal((await post('project',{repo:tmp})).status,400)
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
    assert.equal((await post('verify')).status,400)
    assert.equal((await post('start',{task:'missing remote'})).status,400)
    git(repo,'remote','rename','unavailable','origin')
    console.log('PASS existing team migration and default project revalidation')
    team.agents[0].model='custom-model'
    await api('config',team)
    async function run(task,status,verify) {
      await api('start',{task})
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
    })
    assert.equal(r.Tokens,300)
    assert.equal(r.steps[1].model,'custom-model')
    assert.equal(git(r.path,'diff','--cached','--name-only'),'dev-1.txt\ndev-2.txt')
    assert.equal((await run('BLOCK','blocked')).steps.length,1)
    assert.equal((await run('REJECT','blocked')).steps.length,6)
    assert.equal((await run('INVALID','failed')).steps.length,2)
    const conflict=await run('CONFLICT','failed')
    assert.equal(conflict.stage,'integrate')
    assert.match(conflict.outcome,/无法应用/)
    const stopped=await run('WAIT','stopped',async()=>{
      await until(async()=>(await state()).current.Tokens>0)
      await api('stop')
    })
    assert.equal(stopped.Tokens,50)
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
  })
  await launch(async({state,api})=>{
    assert.equal((await state()).project,repo)
    assert.equal((await state()).team.agents[1].budget,25)
    assert.equal((await api('history',{id:lastId})).stage,'develop')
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
    await api('initialize',{repo,reuse:true})
    await until(async()=>!(await state()).busy)
    assert.equal((await state()).setup.status,'ready')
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
    assert.equal(stale.status,'failed')
    assert.equal(stale.Tokens,0)
    assert.equal((await state()).setup.status,'stale')
    assert.equal((await post('start',{task:'stale again'})).status,400)
    await api('initialize',{repo})
    await until(async()=>!(await state()).busy)
    assert.match((await state()).setup.detail,/未知/)
    assert.equal(git(repo,'status','--porcelain'),'M base.txt')
    console.log('PASS restart, reuse, local repair, budget, manifest invalidation and unsafe plan rejection')
  })
}
main().catch(fail)
